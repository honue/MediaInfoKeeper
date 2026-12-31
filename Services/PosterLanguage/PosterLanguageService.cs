using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaInfoKeeper.Options;

namespace MediaInfoKeeper.Services.PosterLanguage {
    internal enum PosterGuardAction {
        Keep,
        Replace
    }

    internal sealed class PosterClassifyResult {
        public PosterClassification Classification { get; set; }
        public bool FromCache { get; set; }
    }

    /// <summary>
    ///     识别编排：本地 OCR sidecar 为主，无法确定时回退大模型；结果按图片内容哈希缓存。
    /// </summary>
    internal static class PosterLanguageService {
        private const int MaxCacheEntries = 4096;
        private static readonly ConcurrentDictionary<string, PosterClassification> Cache = new(StringComparer.Ordinal);
        private static readonly object GateLock = new();
        private static SemaphoreSlim gate = new(1, 1);
        private static int gateLimit = 1;

        public static async Task<PosterClassifyResult> ClassifyAsync(byte[] imageBytes, string hint,
            PosterLanguageOptions options, CancellationToken cancellationToken,
            string referenceTitle = null, string originalTitle = null) {
            var output = new PosterClassifyResult { Classification = PosterClassification.Unknown() };
            if (options == null || imageBytes == null || imageBytes.Length == 0) return output;

            referenceTitle = (referenceTitle ?? string.Empty).Trim();
            originalTitle = (originalTitle ?? string.Empty).Trim();
            var mode = ParseMode(options.RecognitionMode);
            var textConfidence = Math.Clamp(options.TextConfidence, 10, 99);
            var decisionThreshold = Math.Clamp(options.DecisionConfidence, 10, 99) / 100.0;
            var normalizedHint = PosterOcrClient.NormalizeHint(hint);
            var cacheKey = BuildCacheKey(imageBytes, normalizedHint, mode, textConfidence, decisionThreshold, options,
                referenceTitle, originalTitle);

            if (Cache.TryGetValue(cacheKey, out var cached)) {
                output.Classification = PosterTitleMatcher.Apply(cached, referenceTitle, decisionThreshold);
                output.FromCache = true;
                return output;
            }

            var semaphore = GetGate(Math.Clamp(options.MaxConcurrentRequests, 1, 4));
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try {
                PosterClassification local = null;
                PosterClassification vlm = null;

                if (mode != PosterLanguageOptions.RecognitionModeOption.VlmOnly &&
                    !string.IsNullOrWhiteSpace(options.SidecarBaseUrl))
                    local = await PosterOcrClient.ClassifyAsync(imageBytes, normalizedHint, options, cancellationToken)
                        .ConfigureAwait(false);

                var localDecisive = local != null && local.IsDecisive(decisionThreshold);
                var shouldTryVlm = !localDecisive &&
                                   mode != PosterLanguageOptions.RecognitionModeOption.LocalOnly &&
                                   PosterVlmClient.IsEnabled(options);
                if (shouldTryVlm)
                    vlm = await PosterVlmClient.ClassifyAsync(imageBytes, normalizedHint, options, cancellationToken,
                            referenceTitle, originalTitle)
                        .ConfigureAwait(false);

                PosterClassification final;
                if (localDecisive) {
                    final = local;
                }
                else if (vlm != null && vlm.Script != PosterScript.Unknown) {
                    final = vlm;
                }
                else if (local != null) {
                    final = local;
                }
                else {
                    final = vlm ?? PosterClassification.Unknown();
                }

                // 只有至少一个引擎明确返回了结果才缓存；传输失败（null）不缓存以便下次重试。
                // 缓存原始识别结果，片名比对结果在读取时按当前 NFO 标题应用，避免标题变化后沿用旧结论。
                if (local != null || (vlm != null && vlm.Script != PosterScript.Unknown)) PutCache(cacheKey, final);

                output.Classification = PosterTitleMatcher.Apply(final, referenceTitle, decisionThreshold);
                return output;
            }
            finally {
                semaphore.Release();
            }
        }

        /// <summary>
        ///     根据识别结果与置信度阈值决定是否尝试按语言优先级换图。
        ///     真正是否替换还要由调用方比较当前图片与候选图片的语言桶名次。
        /// </summary>
        public static PosterGuardAction Decide(PosterClassification classification, PosterLanguageOptions options) {
            if (classification == null || options == null) return PosterGuardAction.Keep;

            var decisionThreshold = Math.Clamp(options.DecisionConfidence, 10, 99) / 100.0;
            var artFontThreshold = Math.Clamp(options.ArtFontConfidence, 10, 99) / 100.0;
            if (artFontThreshold < decisionThreshold) artFontThreshold = decisionThreshold;

            var lowConfidenceReplace =
                ParseLowConfidenceAction(options.LowConfidenceAction) ==
                PosterLanguageOptions.LowConfidenceActionOption.ReplaceAsSuspectedTraditional;

            if (classification.Script == PosterScript.Unknown)
                return lowConfidenceReplace ? PosterGuardAction.Replace : PosterGuardAction.Keep;

            // 无文字海报（textless）不是艺术花字识别，置信度达到判定阈值即可按优先级比较；
            // 否则本地 OCR 返回的 0.83 会低于默认自动替换阈值 85%，导致无字图永远不参与优先级替换。
            if (classification.Script == PosterScript.Textless &&
                classification.Confidence >= decisionThreshold)
                return PosterGuardAction.Replace;

            // 普通清晰图片达到“自动替换置信度”才尝试换图；艺术花字等低置信度结果按低置信度策略执行。
            if (classification.Confidence >= artFontThreshold) return PosterGuardAction.Replace;
            return lowConfidenceReplace ? PosterGuardAction.Replace : PosterGuardAction.Keep;
        }

        public static PosterLanguageOptions.RecognitionModeOption ParseMode(string raw) {
            if (!string.IsNullOrWhiteSpace(raw) &&
                Enum.TryParse<PosterLanguageOptions.RecognitionModeOption>(raw.Trim(), true, out var value))
                return value;
            return PosterLanguageOptions.RecognitionModeOption.LocalWithVlmFallback;
        }

        public static PosterLanguageOptions.LowConfidenceActionOption ParseLowConfidenceAction(string raw) {
            if (!string.IsNullOrWhiteSpace(raw) &&
                Enum.TryParse<PosterLanguageOptions.LowConfidenceActionOption>(raw.Trim(), true, out var value))
                return value;
            return PosterLanguageOptions.LowConfidenceActionOption.KeepOriginal;
        }

        private static SemaphoreSlim GetGate(int limit) {
            lock (GateLock) {
                if (limit != gateLimit) {
                    gate = new SemaphoreSlim(limit, limit);
                    gateLimit = limit;
                }

                return gate;
            }
        }

        private static void PutCache(string key, PosterClassification classification) {
            if (string.IsNullOrEmpty(key) || classification == null) return;
            if (Cache.Count >= MaxCacheEntries) Cache.Clear();
            Cache[key] = classification;
        }

        private static string BuildCacheKey(byte[] imageBytes, string hint,
            PosterLanguageOptions.RecognitionModeOption mode, int textConfidence, double decisionThreshold,
            PosterLanguageOptions options, string referenceTitle, string originalTitle) {
            var promptText = string.IsNullOrWhiteSpace(options.VlmPrompt) ? string.Empty : options.VlmPrompt.Trim();
            var builder = new StringBuilder(256);
            builder.Append(HashHex(imageBytes));
            builder.Append('|').Append(hint ?? string.Empty);
            builder.Append('|').Append((options.SidecarBaseUrl ?? string.Empty).Trim());
            builder.Append('|').Append(mode.ToString());
            builder.Append('|').Append(textConfidence.ToString(CultureInfo.InvariantCulture));
            builder.Append('|').Append(decisionThreshold.ToString("0.###", CultureInfo.InvariantCulture));
            builder.Append('|').Append((options.VlmProvider ?? string.Empty).Trim().ToLowerInvariant());
            builder.Append('|').Append((options.OllamaBaseUrl ?? string.Empty).Trim());
            builder.Append('|').Append((options.OllamaModel ?? string.Empty).Trim());
            builder.Append('|').Append((options.OpenAiBaseUrl ?? string.Empty).Trim());
            builder.Append('|').Append((options.OpenAiModel ?? string.Empty).Trim());
            builder.Append('|').Append(string.IsNullOrEmpty(promptText) ? "-" : HashHex(Encoding.UTF8.GetBytes(promptText)));
            builder.Append('|')
                .Append(string.IsNullOrEmpty(referenceTitle) ? "-" : HashHex(Encoding.UTF8.GetBytes(referenceTitle)));
            builder.Append('|')
                .Append(string.IsNullOrEmpty(originalTitle) ? "-" : HashHex(Encoding.UTF8.GetBytes(originalTitle)));
            return builder.ToString();
        }

        internal static string HashHex(byte[] data) {
            if (data == null) return string.Empty;
            using var sha = SHA256.Create();
            var hash = sha.ComputeHash(data);
            var builder = new StringBuilder(hash.Length * 2);
            foreach (var b in hash) builder.Append(b.ToString("x2"));
            return builder.ToString();
        }
    }
}