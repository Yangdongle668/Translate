import { ApiError } from "./api-error.js";

const GOOGLE_ENDPOINT = "https://translate.googleapis.com/translate_a/t";
const MAX_GOOGLE_URL_LENGTH = 6_000;
const MAX_SEGMENT_LENGTH = 1_400;
const MAX_QUERIES_PER_CALL = 64;
const GOOGLE_TIMEOUT_MS = 8_000;

function chunkEnd(text, start, budget) {
  let end = start;
  let lastSentence = 0;
  let lastSpace = 0;
  const stop = Math.min(text.length, start + MAX_SEGMENT_LENGTH);

  while (end < stop) {
    const character = String.fromCodePoint(text.codePointAt(end));
    const cost = /^[a-zA-Z0-9 ._*-]$/.test(character) ? 1 : Buffer.byteLength(character, "utf8") * 3;
    if (cost > budget || end + character.length > stop) break;
    budget -= cost;
    end += character.length;

    if (".!?。！？；;…".includes(character)) lastSentence = end;
    else if (!character.trim()) lastSpace = end;
  }
  if (end === text.length) return end;

  const earliest = start + Math.max(1, Math.floor((end - start) * 2 / 3));
  if (lastSentence >= earliest) return lastSentence;
  return lastSpace >= earliest ? lastSpace : end;
}

function* segments(text, budget) {
  // Send each line separately so Google cannot remove line breaks.
  for (const line of text.split(/([\r\n]+)/)) {
    let offset = 0;
    while (offset < line.length) {
      const end = chunkEnd(line, offset, budget);
      yield line.slice(offset, end);
      offset = end;
    }
  }
}

async function requestGoogle(url, count, clientSignal) {
  const timeout = AbortSignal.timeout(GOOGLE_TIMEOUT_MS);
  const signal = clientSignal ? AbortSignal.any([clientSignal, timeout]) : timeout;
  let payload;
  try {
    const response = await fetch(url, {
      headers: { Accept: "application/json" },
      redirect: "manual",
      signal,
    });

    if (!response.ok) {
      await response.body?.cancel();
      if (response.status === 429) {
        const retryAfter = response.headers.get("retry-after");
        throw new ApiError(
          429,
          "UPSTREAM_RATE_LIMITED",
          "Google Translate is rate limiting requests.",
          retryAfter ? { "Retry-After": retryAfter } : {},
        );
      }
      if (response.status === 400) {
        throw new ApiError(400, "UPSTREAM_REJECTED_REQUEST", "Google Translate rejected the text or language codes.");
      }
      if (response.status === 414) {
        throw new ApiError(413, "TEXT_TOO_LONG", "Google Translate rejected the request length.");
      }
      throw new Error(`Google Translate returned HTTP ${response.status}.`);
    }

    payload = await response.json();
  } catch (error) {
    clientSignal?.throwIfAborted();
    if (error instanceof ApiError) throw error;
    if (timeout.aborted) {
      throw new ApiError(504, "UPSTREAM_TIMEOUT", "Google Translate timed out.");
    }
    throw new ApiError(502, "UPSTREAM_ERROR", "Could not get a response from Google Translate.");
  }

  // Google returns one string or [translation, language] pair for each q.
  if (!Array.isArray(payload) || payload.length !== count) {
    throw new ApiError(502, "UPSTREAM_ERROR", "Google Translate returned an incomplete batch.");
  }
  return payload.map((entry) => {
    const [translatedText, language] = Array.isArray(entry) ? entry : [entry, null];
    if (typeof translatedText !== "string" || !translatedText.trim()) {
      throw new ApiError(502, "UPSTREAM_ERROR", "Google Translate returned an invalid translation.");
    }
    const detectedSource = typeof language === "string" && language ? language : null;
    return { translatedText, detectedSource };
  });
}

async function requestBatch(baseUrl, queries, clientSignal) {
  if (queries.length === 0) return [];
  const url = new URL(baseUrl);
  for (const query of queries) url.searchParams.append("q", query);
  try {
    return await requestGoogle(url, queries.length, clientSignal);
  } catch (error) {
    if (!(error instanceof ApiError) || error.code !== "TEXT_TOO_LONG" || queries.length === 1) throw error;
    const half = Math.floor(queries.length / 2);
    const first = await requestBatch(baseUrl, queries.slice(0, half), clientSignal);
    const second = await requestBatch(baseUrl, queries.slice(half), clientSignal);
    return first.concat(second);
  }
}

export async function translateWithGoogle({ text, source, target }, clientSignal) {
  const baseUrl = new URL(GOOGLE_ENDPOINT);
  baseUrl.search = new URLSearchParams({ client: "dict-chrome-ex", sl: source, tl: target });
  const budget = MAX_GOOGLE_URL_LENGTH - baseUrl.href.length - "&q=".length;
  let detectedSource = source === "auto" ? null : source;
  const output = [];

  let pending = [];
  let queries = [];
  let urlLength = baseUrl.href.length;

  async function flush() {
    const results = await requestBatch(baseUrl, queries, clientSignal);
    let index = 0;
    for (const { chunk, content } of pending) {
      if (!content) {
        output.push(chunk);
        continue;
      }
      const result = results[index++];
      const leading = chunk.indexOf(content);
      output.push(chunk.slice(0, leading), result.translatedText, chunk.slice(leading + content.length));
      detectedSource ??= result.detectedSource;
    }
    pending = [];
    queries = [];
    urlLength = baseUrl.href.length;
  }

  for (const chunk of segments(text, budget)) {
    clientSignal?.throwIfAborted();
    const content = chunk.trim();
    if (content) {
      const length = new URLSearchParams({ q: content }).toString().length + 1;
      if (urlLength + length > MAX_GOOGLE_URL_LENGTH || queries.length >= MAX_QUERIES_PER_CALL) await flush();
      queries.push(content);
      urlLength += length;
    }
    pending.push({ chunk, content });
  }
  await flush();
  return { translatedText: output.join(""), source: detectedSource, target };
}
