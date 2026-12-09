using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

[assembly: TargetFramework(".NETFramework,Version=v4.8")]

namespace Translate
{
    internal static class App
    {
        [STAThread]
        private static void Main()
        {
            try
            {
                var application = new Application();
                Window window;
                using (var layout = Assembly.GetExecutingAssembly().GetManifestResourceStream("Translate.MainWindow.xaml"))
                    window = (Window)XamlReader.Load(layout);

                using (var api = new ServerClient())
                {
                    new TranslationWindow(window, api);
                    application.Run(window);
                }
            }
            catch (Exception error)
            {
                MessageBox.Show("无法启动 Translate。\n" + error.Message, "Translate", MessageBoxButton.OK, MessageBoxImage.Error);
                Environment.ExitCode = 1;
            }
        }
    }

    internal sealed class TranslationWindow
    {
        private const string ReadyMessage = "Ctrl + Enter 翻译";
        private static readonly Language[] Languages =
        {
            new Language("简体中文", "zh-CN"), new Language("繁体中文", "zh-TW"),
            new Language("英语", "en"), new Language("日语", "ja"), new Language("韩语", "ko"),
            new Language("法语", "fr"), new Language("德语", "de"), new Language("西班牙语", "es"),
            new Language("意大利语", "it"), new Language("葡萄牙语", "pt"), new Language("俄语", "ru"),
            new Language("阿拉伯语", "ar"), new Language("印地语", "hi"), new Language("泰语", "th"),
            new Language("越南语", "vi"), new Language("印度尼西亚语", "id"), new Language("土耳其语", "tr")
        };
        private static readonly string SettingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Translate");
        private static readonly string AddressFile = Path.Combine(SettingsDirectory, "server.txt");
        private static readonly string PreferencesFile = Path.Combine(SettingsDirectory, "preferences.txt");

        private readonly Window window;
        private readonly ServerClient api;
        private readonly TextBox address;
        private readonly TextBox source;
        private readonly TextBox result;
        private readonly ComboBox sourceLanguage;
        private readonly ComboBox targetLanguage;
        private readonly TextBlock connection;
        private readonly TextBlock message;
        private readonly Button translate;
        private readonly Button copy;
        private readonly Button clear;
        private readonly CheckBox clipboardToggle;
        private readonly ClipboardMonitor clipboard;
        private readonly DispatcherTimer checkTimer;
        private readonly DispatcherTimer translationTimer;
        private DispatcherOperation pendingPaste;
        private CancellationTokenSource checkRequest;
        private CancellationTokenSource translationRequest;
        private string savedAddress;
        private bool translationComplete;
        private bool queuedFromClipboard;
        private bool closing;

        internal TranslationWindow(Window window, ServerClient api)
        {
            this.window = window;
            this.api = api;
            address = (TextBox)window.FindName("ServerAddress");
            source = (TextBox)window.FindName("SourceText");
            result = (TextBox)window.FindName("ResultText");
            sourceLanguage = (ComboBox)window.FindName("SourceLanguage");
            targetLanguage = (ComboBox)window.FindName("TargetLanguage");
            connection = (TextBlock)window.FindName("ConnectionStatus");
            message = (TextBlock)window.FindName("Message");
            translate = (Button)window.FindName("TranslateButton");
            copy = (Button)window.FindName("CopyButton");
            clear = (Button)window.FindName("ClearButton");
            clipboardToggle = (CheckBox)window.FindName("ClipboardToggle");

            sourceLanguage.Items.Add(new Language("自动识别", "auto"));
            foreach (var language in Languages) sourceLanguage.Items.Add(language);
            targetLanguage.ItemsSource = Languages;
            sourceLanguage.SelectedIndex = 0;
            var preferences = ReadPreferences();
            targetLanguage.SelectedItem = Array.Find(Languages, language => language.Code == preferences[0]) ?? Languages[0];
            clipboardToggle.IsChecked = preferences[1] == "true";

            savedAddress = ReadAddress();
            address.Text = savedAddress;
            clipboard = new ClipboardMonitor(window, ReceiveClipboardText);
            checkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
            checkTimer.Tick += CheckServer;
            translationTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            translationTimer.Tick += async (sender, args) => await TranslateAsync(true);

            address.TextChanged += (sender, args) =>
            {
                CancelPendingPaste();
                ResetTranslation();
                ScheduleServerCheck();
            };
            source.TextChanged += (sender, args) => ResetTranslation();
            sourceLanguage.SelectionChanged += (sender, args) => TranslateWithNewLanguage();
            targetLanguage.SelectionChanged += (sender, args) =>
            {
                SavePreferences();
                TranslateWithNewLanguage();
            };
            clipboardToggle.Checked += ClipboardOptionChanged;
            clipboardToggle.Unchecked += ClipboardOptionChanged;
            DataObject.AddPastingHandler(source, SourcePasting);
            DataObject.AddCopyingHandler(window, (sender, args) =>
            {
                if (!args.IsDragDrop) ClipboardMonitor.MarkOwnCopy(args.DataObject);
            });
            translate.Click += async (sender, args) =>
            {
                if (translationRequest == null)
                {
                    await TranslateAsync();
                    return;
                }
                SetStatus(message, "正在取消…", "Muted");
                translate.IsEnabled = false;
                translationRequest.Cancel();
            };
            copy.Click += CopyResult;
            clear.Click += ClearSource;
            window.PreviewKeyDown += async (sender, args) =>
            {
                if (args.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
                args.Handled = true;
                await TranslateAsync();
            };
            window.Loaded += (sender, args) =>
            {
                ScheduleServerCheck();
                UpdateClipboardMonitor();
                if (string.IsNullOrWhiteSpace(address.Text)) address.Focus();
                else source.Focus();
            };
            window.Closing += (sender, args) =>
            {
                closing = true;
                StopServerCheck();
                clipboard.Stop();
                translationTimer.Stop();
                CancelPendingPaste();
                if (translationRequest != null) translationRequest.Cancel();
            };
        }

        private void ClipboardOptionChanged(object sender, RoutedEventArgs args)
        {
            if (window.IsLoaded) UpdateClipboardMonitor();
            SavePreferences();
        }

        private void UpdateClipboardMonitor()
        {
            var enabled = clipboardToggle.IsChecked == true;
            if (!clipboard.SetEnabled(enabled))
            {
                clipboardToggle.IsChecked = false;
                SetStatus(message, "无法开启复制即翻译。", "Danger");
            }
            if (!enabled && queuedFromClipboard && translationTimer.IsEnabled)
            {
                translationTimer.Stop();
                SetStatus(message, ReadyMessage, "Muted");
            }
        }

        private void ReceiveClipboardText(string text)
        {
            if (closing || clipboardToggle.IsChecked != true) return;

            CancelPendingPaste();
            if (source.Text != text) source.Text = text;
            QueueTranslation(true);
        }

        private void SourcePasting(object sender, DataObjectPastingEventArgs args)
        {
            CancelPendingPaste();
            // WPF raises Pasting before it updates the text box.
            pendingPaste = window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                pendingPaste = null;
                if (!args.CommandCancelled) QueueTranslation();
            }));
        }

        private void CancelPendingPaste()
        {
            if (pendingPaste == null) return;
            pendingPaste.Abort();
            pendingPaste = null;
        }

        private void TranslateWithNewLanguage()
        {
            ResetTranslation();
            QueueTranslation();
        }

        private void QueueTranslation(bool fromClipboard = false)
        {
            if (closing || translationComplete || translationRequest != null || string.IsNullOrWhiteSpace(source.Text))
                return;

            queuedFromClipboard = fromClipboard;
            translationTimer.Stop();
            SetStatus(message, "准备翻译…", "Muted");
            translationTimer.Start();
        }

        private void ClearSource(object sender, RoutedEventArgs args)
        {
            clipboard.IgnoreCurrent();
            CancelPendingPaste();
            if (source.Text.Length == 0) ResetTranslation();
            else source.Clear();
            source.Focus();
        }

        private void ResetTranslation()
        {
            translationTimer.Stop();
            var previous = translationRequest;
            translationRequest = null;
            translationComplete = false;
            if (previous != null) previous.Cancel();

            result.Clear();
            SetStatus(message, ReadyMessage, "Muted");
            UpdateButtons();
        }

        private void SetStatus(TextBlock label, string text, string color)
        {
            label.Text = text;
            label.Foreground = (Brush)window.FindResource(color);
        }

        private void UpdateButtons()
        {
            Uri origin;
            var idle = translationRequest == null;
            translate.Content = idle ? "翻译" : "取消";
            translate.IsEnabled = idle
                ? !string.IsNullOrWhiteSpace(source.Text) && ServerClient.TryParseAddress(address.Text, out origin)
                : !translationRequest.IsCancellationRequested;
            copy.IsEnabled = idle && result.Text.Length > 0;
            clear.IsEnabled = source.Text.Length > 0;
        }

        private void StopServerCheck()
        {
            checkTimer.Stop();
            if (checkRequest == null) return;
            var previous = checkRequest;
            checkRequest = null;
            previous.Cancel();
        }

        private void ScheduleServerCheck()
        {
            StopServerCheck();
            UpdateButtons();
            if (string.IsNullOrWhiteSpace(address.Text))
            {
                SetStatus(connection, "等待服务器地址", "Muted");
                return;
            }

            SetStatus(connection, "正在检查", "Muted");
            checkTimer.Start();
        }

        private async void CheckServer(object sender, EventArgs args)
        {
            checkTimer.Stop();
            Uri origin;
            if (!ServerClient.TryParseAddress(address.Text, out origin))
            {
                SetStatus(connection, "地址格式无效", "Danger");
                return;
            }

            using (var request = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
            {
                checkRequest = request;
                var online = false;
                try { online = await api.IsOnlineAsync(origin, request.Token); }
                catch (TaskCanceledException) { }
                catch (HttpRequestException) { }
                catch (SerializationException) { }

                if (checkRequest != request) return;
                checkRequest = null;
                SetStatus(connection, online ? "服务已连接" : "连接失败", online ? "Success" : "Danger");
                if (online) SaveAddress();
            }
        }

        private async Task TranslateAsync(bool automatic = false)
        {
            translationTimer.Stop();
            if (closing || translationRequest != null || (automatic && translationComplete)) return;
            Uri origin;
            if (!ServerClient.TryParseAddress(address.Text, out origin))
            {
                SetStatus(message, "请输入服务器的 IP 地址。", "Danger");
                if (!automatic) address.Focus();
                return;
            }
            if (string.IsNullOrWhiteSpace(source.Text))
            {
                SetStatus(message, "请输入要翻译的文本。", "Danger");
                if (!automatic) source.Focus();
                return;
            }

            var input = source.Text;
            var sourceCode = ((Language)sourceLanguage.SelectedItem).Code;
            var targetCode = ((Language)targetLanguage.SelectedItem).Code;
            using (var request = new CancellationTokenSource())
            {
                translationRequest = request;
                translationComplete = false;
                result.Clear();
                SetStatus(message, "正在翻译 0%…", "Muted");
                UpdateButtons();
                var progress = new Progress<TranslationProgress>(update =>
                {
                    if (!IsCurrent(request) || request.IsCancellationRequested) return;
                    if (update.Text.Length > 0) result.AppendText(update.Text);

                    var percent = (int)(100.0 * update.Processed / input.Length);
                    if (update.RetryAfter > TimeSpan.Zero)
                    {
                        var seconds = Math.Ceiling(update.RetryAfter.TotalSeconds);
                        SetStatus(message, "正在限流等待，" + seconds + " 秒后继续（" + percent + "%）。", "Muted");
                    }
                    else
                    {
                        SetStatus(message, "正在翻译 " + percent + "%…", "Muted");
                    }
                });
                try
                {
                    var response = await api.TranslateAsync(origin, input, sourceCode, targetCode, request.Token, progress);
                    if (!IsCurrent(request)) return;
                    request.Token.ThrowIfCancellationRequested();
                    result.Text = response.Text;
                    translationComplete = true;
                    SetStatus(connection, "服务已连接", "Success");
                    SaveAddress();
                    var language = Array.Find(Languages,
                        item => string.Equals(item.Code, response.Source, StringComparison.OrdinalIgnoreCase));
                    var name = language == null ? response.Source : language.Name;
                    SetStatus(message, string.IsNullOrEmpty(name) ? "翻译完成" : "源语言 · " + name, "Success");
                }
                catch (TranslationException error)
                {
                    if (IsCurrent(request)) SetStatus(message, error.Message, "Danger");
                }
                catch (HttpRequestException)
                {
                    if (IsCurrent(request))
                    {
                        SetStatus(connection, "连接失败", "Danger");
                        SetStatus(message, "无法连接服务器。请检查 IP、端口和防火墙。", "Danger");
                    }
                }
                catch (OperationCanceledException)
                {
                    if (IsCurrent(request))
                    {
                        if (request.IsCancellationRequested)
                            SetStatus(message, "已取消翻译。", "Muted");
                        else
                            SetStatus(message, "等待服务器响应超时，请重试。", "Danger");
                    }
                }
                catch (SerializationException)
                {
                    if (IsCurrent(request)) SetStatus(message, "服务器响应无法识别，请检查部署地址。", "Danger");
                }
                finally
                {
                    if (IsCurrent(request))
                    {
                        translationRequest = null;
                        UpdateButtons();
                    }
                }
            }
        }

        private bool IsCurrent(CancellationTokenSource request)
        {
            return !closing && translationRequest == request;
        }

        private void CopyResult(object sender, RoutedEventArgs args)
        {
            try
            {
                ClipboardMonitor.CopyText(result.Text);
                SetStatus(message, "译文已复制", "Success");
            }
            catch (ExternalException)
            {
                SetStatus(message, "剪贴板正在使用，请重试或手动复制。", "Danger");
            }
        }

        private static string ReadAddress()
        {
            try { return File.ReadAllText(AddressFile); }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        private static string[] ReadPreferences()
        {
            try
            {
                var values = File.ReadAllLines(PreferencesFile);
                if (values.Length == 2) return values;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return new[] { "", "false" };
        }

        private void SavePreferences()
        {
            var language = targetLanguage.SelectedItem as Language;
            if (language == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(PreferencesFile));
                File.WriteAllLines(PreferencesFile, new[] { language.Code, clipboardToggle.IsChecked == true ? "true" : "false" });
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private void SaveAddress()
        {
            var value = address.Text.Trim();
            if (value == savedAddress) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AddressFile));
                File.WriteAllText(AddressFile, value);
                savedAddress = value;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private sealed class Language
        {
            internal Language(string name, string code)
            {
                Name = name;
                Code = code;
            }

            public string Name { get; private set; }
            public string Code { get; private set; }
        }
    }
}
