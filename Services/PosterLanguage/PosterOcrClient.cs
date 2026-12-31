using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaInfoKeeper.Options;

namespace MediaInfoKeeper.Services.PosterLanguage {
    /// <summary>
    ///     本地 RapidOCR sidecar 客户端：POST /v1/classify?mode=local。
    ///     协议见 Docs/poster-language-guard.md。
    /// </summary>
    internal static class PosterOcrClient {
        private const int MaxAttempts = 3;

        /// <summary>
        ///     请求本地 OCR 服务。传输失败或响应无效时返回 null（调用方决定是否回退大模型）。
        /// </summary>
        public static async Task<PosterClassification> ClassifyAsync(byte[] imageBytes, string hint,
            PosterLanguageOptions options, CancellationToken cancellationToken) {
            if (imageBytes == null || imageBytes.Length == 0) return null;

            var baseUrl = (options.SidecarBaseUrl ?? string.Empty).Trim();
            if (baseUrl.Length == 0) return null;

            var url = BuildUrl(baseUrl, hint, options);
            if (url == null) return null;

            var timeoutMs = Math.Max(3, options.OcrTimeoutSeconds) * 1000;
            for (var attempt = 1; attempt <= MaxAttempts; attempt++) {
                cancellationToken.ThrowIfCancellationRequested();
                try {
                    var (status, bodyBytes) = await PosterLocalHttp.SendAsync(HttpMethod.Post, url, imageBytes,
                        "application/octet-stream", "application/json", cancellationToken, timeoutMs)
                        .ConfigureAwait(false);

                    if (status == 503 || status == 429) {
                        if (attempt < MaxAttempts) {
                            await Task.Delay(300 * attempt, cancellationToken).ConfigureAwait(false);
                            continue;
                        }

                        PosterLog.WarnThrottled(Plugin.SharedLogger, "ocr-busy",
                            "海报简繁检测：本地 OCR 服务忙碌（HTTP {0}），稍后重试仍失败。url={1}", status, baseUrl);
                        return null;
                    }

                    if (status < 200 || status >= 300) {
                        PosterLog.WarnThrottled(Plugin.SharedLogger, "ocr-status",
                            "海报简繁检测：本地 OCR 返回异常状态 HTTP {0}。url={1}", status, baseUrl);
                        return null;
                    }

                    var body = Encoding.UTF8.GetString(bodyBytes ?? Array.Empty<byte>());
                    var parsed = ParseResponse(body);
                    if (parsed == null) {
                        PosterLog.WarnThrottled(Plugin.SharedLogger, "ocr-body",
                            "海报简繁检测：本地 OCR 响应无法解析。url={0}", baseUrl);
                        return null;
                    }

                    return parsed;
                }
                catch (OperationCanceledException) {
                    if (cancellationToken.IsCancellationRequested) throw;

                    if (attempt >= MaxAttempts) {
                        PosterLog.WarnThrottled(Plugin.SharedLogger, "ocr-timeout",
                            "海报简繁检测：本地 OCR 请求超时（{0} ms）。url={1}", timeoutMs, baseUrl);
                        return null;
                    }
                }
                catch (Exception ex) {
                    if (attempt >= MaxAttempts) {
                        PosterLog.WarnThrottled(Plugin.SharedLogger, "ocr-error",
                            "海报简繁检测：本地 OCR 请求失败：{0}。url={1}", ex.Message, baseUrl);
                        return null;
                    }
                }

                await Task.Delay(300 * attempt, cancellationToken).ConfigureAwait(false);
            }

            return null;
        }

        private static string BuildUrl(string baseUrl, string hint, PosterLanguageOptions options) {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return null;

            var textConfidence = Math.Clamp(options.TextConfidence, 10, 99) / 100.0;
            var decisionConfidence = Math.Clamp(options.DecisionConfidence, 10, 99) / 100.0;
            var builder = new StringBuilder(baseUrl.TrimEnd('/'));
            builder.Append("/v1/classify?mode=local");
            builder.Append("&text_confidence=").Append(textConfidence.ToString("0.###", CultureInfo.InvariantCulture));
            builder.Append("&decision_confidence=")
                .Append(decisionConfidence.ToString("0.###", CultureInfo.InvariantCulture));
            var normalizedHint = NormalizeHint(hint);
            if (normalizedHint.Length > 0) builder.Append("&hint=").Append(Uri.EscapeDataString(normalizedHint));
            return builder.ToString();
        }

        /// <summary>
        ///     识别用 hint 策略：sidecar 对 hint=ja/ko 的韩日媒体会直接否决汉字判定（返回 unknown），
        ///     但 TMDB 等来源经常给韩剧/日剧配中文（简/繁）海报，因此只对中文语言标记传 "zh"，
        ///     其余语言一律不带 hint，让 OCR 完全按图中文字字形判定简繁。
        /// </summary>
        internal static string ResolveHint(string language) {
            var first = PosterCandidateSelector.FirstSubtag(language);
            if (first.Length == 0) return string.Empty;
            switch (first) {
                case "zh":
                case "cn":
                case "tw":
                case "hk":
                case "mo":
                case "sg":
                case "chs":
                case "cht":
                case "hans":
                case "hant":
                case "zhcn":
                case "zhtw":
                case "zhhk":
                case "zho":
                case "chi":
                case "yue":
                case "cmn":
                    return "zh";
                default:
                    return string.Empty;
            }
        }

        /// <summary>
        ///     候选海报的 hint：候选语言标注的是海报本身的文字语言，可直接用于消歧。
        ///     中文标记统一映射为 "zh"；其它语言（如 ko/ja/en/xx）原样传递，sidecar 会据此对
        ///     无法读出文字的外文花字海报返回 unknown（而不是误判成 textless 当成好候选选上）。
        /// </summary>
        internal static string ResolveCandidateHint(string language) {
            var first = PosterCandidateSelector.FirstSubtag(language);
            if (first.Length == 0) return string.Empty;
            var zh = ResolveHint(first);
            return zh.Length > 0 ? zh : NormalizeHint(first);
        }

        /// <summary>sidecar 要求 hint 满足 ^[A-Za-z0-9_-]{0,32}$，这里只保留语言代码首段。</summary>
        internal static string NormalizeHint(string hint) {
            if (string.IsNullOrWhiteSpace(hint)) return string.Empty;

            var value = hint.Trim().ToLowerInvariant().Replace('_', '-');
            var dash = value.IndexOf('-');
            if (dash > 0) value = value.Substring(0, dash);

            var length = 0;
            while (length < value.Length && length < 32) {
                var ch = value[length];
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')) {
                    length++;
                    continue;
                }

                break;
            }

            return value.Substring(0, length);
        }

        private static PosterClassification ParseResponse(string body) {
            if (string.IsNullOrWhiteSpace(body)) return null;

            JsonDocument doc;
            try {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException) {
                return null;
            }

            using (doc) {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                var script = root.TryGetProperty("script", out var scriptElement) &&
                             scriptElement.ValueKind == JsonValueKind.String
                    ? scriptElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(script)) return null;

                var confidence = 0.0;
                if (root.TryGetProperty("confidence", out var confidenceElement) &&
                    confidenceElement.ValueKind == JsonValueKind.Number)
                    confidence = confidenceElement.GetDouble();

                var source = "local";
                if (root.TryGetProperty("source", out var sourceElement) &&
                    sourceElement.ValueKind == JsonValueKind.String) {
                    var rawSource = sourceElement.GetString();
                    if (!string.IsNullOrWhiteSpace(rawSource)) source = "local:" + rawSource.Trim();
                }

                var title = string.Empty;
                if (root.TryGetProperty("title", out var titleElement) &&
                    titleElement.ValueKind == JsonValueKind.String)
                    title = (titleElement.GetString() ?? string.Empty).Trim();

                return new PosterClassification {
                    Script = PosterClassification.ParseScript(script),
                    Confidence = PosterClassification.ClampConfidence(confidence),
                    Source = source,
                    Title = title
                };
            }
        }
    }
}