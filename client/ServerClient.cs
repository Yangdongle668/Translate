using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Translate
{
    internal sealed class ServerClient : IDisposable
    {
        // Leave room for URL parameters on servers that send one Google request per API call.
        private const int InitialBatchBudget = 5500;
        private const int MinimumBatchBudget = 12;
        private const int MaxBatchLength = 1400;

        private readonly HttpClient http = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        })
        {
            Timeout = TimeSpan.FromSeconds(14),
            MaxResponseContentBufferSize = 256 * 1024
        };

        internal static bool TryParseAddress(string value, out Uri origin)
        {
            origin = null;
            var address = value.Trim();
            if (address.Length == 0 || address.IndexOfAny(new[] { '\\', '?', '#', '@' }) >= 0)
                return false;

            var hasScheme = address.Contains("://");
            IPAddress ip;
            if (!hasScheme && IPAddress.TryParse(address, out ip) && ip.AddressFamily == AddressFamily.InterNetworkV6)
                address = "[" + ip + "]";

            Uri parsed;
            if (!Uri.TryCreate(hasScheme ? address : "http://" + address, UriKind.Absolute, out parsed) ||
                (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) ||
                parsed.Host.Length == 0 || parsed.AbsolutePath != "/" || parsed.Port <= 0)
                return false;

            var hasPort = address[0] == '[' ? address.Contains("]:") : address.Contains(":");
            origin = hasScheme || hasPort ? parsed : new UriBuilder(parsed) { Port = 3000 }.Uri;
            return true;
        }

        internal async Task<bool> IsOnlineAsync(Uri origin, CancellationToken cancellation)
        {
            using (var response = await http.GetAsync(new Uri(origin, "health"), cancellation).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode) return false;
                var health = ReadJson<HealthPayload>(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
                return health != null && health.Status == "ok";
            }
        }

        internal async Task<TranslationResult> TranslateAsync(
            Uri origin, string text, string source, string target, CancellationToken cancellation,
            IProgress<TranslationProgress> progress = null)
        {
            var output = new StringBuilder();
            string detectedSource = null;
            var budget = InitialBatchBudget;
            var offset = 0;
            while (offset < text.Length)
            {
                cancellation.ThrowIfCancellationRequested();
                var end = FindBatchEnd(text, offset, budget);
                var original = text.Substring(offset, end - offset);
                var batchText = original.Trim();
                var translated = original;

                if (batchText.Length > 0)
                {
                    var payload = new TranslationPayload { Text = batchText, Source = source, Target = target };
                    try
                    {
                        var response = await SendBatchAsync(origin, payload, offset, progress, cancellation)
                            .ConfigureAwait(false);
                        var leading = original.Length - original.TrimStart().Length;
                        translated = original.Substring(0, leading) + response.Text +
                            original.Substring(leading + batchText.Length);
                        if (string.IsNullOrWhiteSpace(detectedSource)) detectedSource = response.Source;
                    }
                    catch (TranslationException error)
                    {
                        if (error.StatusCode != 413 || budget == MinimumBatchBudget) throw;
                        budget = Math.Max(MinimumBatchBudget, budget / 2);
                        continue;
                    }
                }

                output.Append(translated);
                offset = end;
                if (progress != null) progress.Report(new TranslationProgress(offset, translated, TimeSpan.Zero));
            }
            return new TranslationResult { Text = output.ToString(), Source = source == "auto" ? detectedSource : source };
        }

        private static int FindBatchEnd(string text, int start, int budget)
        {
            var end = start;
            var lastLine = 0;
            var lastSentence = 0;
            var lastSpace = 0;
            var stop = start + Math.Min(MaxBatchLength, text.Length - start);
            while (end < stop)
            {
                var value = text[end];
                var pair = char.IsSurrogatePair(text, end);
                var cost = pair ? 12 : EncodedLength(value);
                var length = pair ? 2 : 1;
                if (cost > budget || end + length > stop) break;
                budget -= cost;
                end += length;

                if (value == '\n' || value == '\r') lastLine = end;
                else if (".!?。！？；;…".IndexOf(value) >= 0) lastSentence = end;
                else if (char.IsWhiteSpace(value)) lastSpace = end;
            }
            if (end == text.Length) return end;

            var earliest = start + Math.Max(1, (end - start) * 2 / 3);
            if (lastLine >= earliest) return lastLine;
            if (lastSentence >= earliest) return lastSentence;
            return lastSpace >= earliest ? lastSpace : end;
        }

        private static int EncodedLength(char value)
        {
            if ((value >= 'A' && value <= 'Z') || (value >= 'a' && value <= 'z') ||
                (value >= '0' && value <= '9') || " -._*".IndexOf(value) >= 0) return 1;
            if (value < 0x80) return 3;
            return value < 0x800 ? 6 : 9;
        }

        private async Task<TranslationResult> SendBatchAsync(Uri origin, TranslationPayload payload, int offset,
            IProgress<TranslationProgress> progress, CancellationToken cancellation)
        {
            var bytes = WriteJson(payload);
            for (var retry = 0; ; retry++)
            {
                TimeSpan wait;
                using (var content = new ByteArrayContent(bytes))
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
                    using (var response = await http.PostAsync(new Uri(origin, "v1/translate"), content, cancellation)
                        .ConfigureAwait(false))
                    {
                        var body = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                        if (response.IsSuccessStatusCode)
                        {
                            var result = ReadJson<TranslationResult>(body);
                            if (result == null || string.IsNullOrWhiteSpace(result.Text))
                                throw new TranslationException("服务器返回的译文为空。");
                            return result;
                        }

                        var status = (int)response.StatusCode;
                        var retryAfter = response.Headers.RetryAfter;
                        wait = RetryDelay(retryAfter, retry);
                        if (status != 429 || retry >= 3 || wait.TotalMilliseconds > int.MaxValue)
                        {
                            throw new TranslationException(DescribeError(status, ReadErrorCode(body), retryAfter), status);
                        }
                    }
                }

                if (progress != null) progress.Report(new TranslationProgress(offset, "", wait));
                await Task.Delay(wait, cancellation).ConfigureAwait(false);
            }
        }

        private static TimeSpan RetryDelay(RetryConditionHeaderValue retryAfter, int retry)
        {
            if (retryAfter == null) return TimeSpan.FromSeconds(5 * Math.Pow(2, retry));
            if (retryAfter.Delta.HasValue)
                return TimeSpan.FromSeconds(Math.Max(1, retryAfter.Delta.Value.TotalSeconds));
            return TimeSpan.FromSeconds(Math.Max(1, (retryAfter.Date.Value - DateTimeOffset.UtcNow).TotalSeconds));
        }

        private static byte[] WriteJson<T>(T value)
        {
            using (var stream = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
                return stream.ToArray();
            }
        }

        private static T ReadJson<T>(byte[] data)
        {
            using (var stream = new MemoryStream(data, false))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
        }

        private static string ReadErrorCode(byte[] data)
        {
            try
            {
                var envelope = ReadJson<ErrorEnvelope>(data);
                return envelope != null && envelope.Error != null ? envelope.Error.Code : null;
            }
            catch (SerializationException)
            {
                return null;
            }
        }

        private static string DescribeError(int status, string code, RetryConditionHeaderValue retryAfter)
        {
            switch (status)
            {
                case 400:
                    return "服务器无法翻译这段文字。请检查内容和语言选项。";
                case 401:
                    return "此服务器需要访问令牌。请使用支持 IP 直连的部署地址。";
                case 404:
                    return "此地址没有翻译接口。请检查服务器地址和端口。";
                case 413:
                    return "服务器拒绝了分段请求，请检查服务或反向代理配置。";
                case 429:
                    var service = code == "UPSTREAM_RATE_LIMITED" ? "Google" : "服务器";
                    if (retryAfter != null && retryAfter.Delta.HasValue)
                    {
                        var seconds = Math.Max(1, Math.Ceiling(retryAfter.Delta.Value.TotalSeconds));
                        return service + "正在限流，请等待 " + seconds + " 秒。";
                    }
                    return service + "正在限流，请稍后再试。";
                case 502:
                    return "服务器暂时无法从 Google 获取译文。";
                case 504:
                    return "服务器连接 Google 超时，请稍后再试。";
                default:
                    return "翻译失败（HTTP " + status + "），请稍后再试。";
            }
        }

        public void Dispose()
        {
            http.Dispose();
        }

        [DataContract]
        private sealed class HealthPayload
        {
            [DataMember(Name = "status")]
            public string Status { get; set; }
        }

        [DataContract]
        private sealed class TranslationPayload
        {
            [DataMember(Name = "text")]
            public string Text { get; set; }
            [DataMember(Name = "source")]
            public string Source { get; set; }
            [DataMember(Name = "target")]
            public string Target { get; set; }
        }

        [DataContract]
        private sealed class ErrorEnvelope
        {
            [DataMember(Name = "error")]
            public ApiFailure Error { get; set; }
        }

        [DataContract]
        private sealed class ApiFailure
        {
            [DataMember(Name = "code")]
            public string Code { get; set; }
        }
    }

    [DataContract]
    internal sealed class TranslationResult
    {
        [DataMember(Name = "translatedText")]
        public string Text { get; set; }
        [DataMember(Name = "source")]
        public string Source { get; set; }
    }

    internal sealed class TranslationException : Exception
    {
        internal TranslationException(string message, int statusCode = 0) : base(message)
        {
            StatusCode = statusCode;
        }

        internal int StatusCode { get; private set; }
    }

    internal sealed class TranslationProgress
    {
        internal TranslationProgress(int processed, string text, TimeSpan retryAfter)
        {
            Processed = processed;
            Text = text;
            RetryAfter = retryAfter;
        }

        internal int Processed { get; private set; }
        internal string Text { get; private set; }
        internal TimeSpan RetryAfter { get; private set; }
    }
}
