using System;

namespace MediaInfoKeeper.Services.PosterLanguage {
    /// <summary>
    ///     海报主标题的文字脚本分类（与 sidecar /v1/classify 的 script 字段一一对应）。
    /// </summary>
    internal enum PosterScript {
        Unknown,
        Textless,
        ZhHans,
        ZhHant,
        English,
        Latin,
        Japanese,
        Korean,
        Cyrillic,
        Arabic,
        Devanagari,
        Thai,
        Hebrew,
        Greek,
        Other
    }

    internal sealed class PosterClassification {
        public PosterScript Script { get; set; } = PosterScript.Unknown;

        public double Confidence { get; set; }

        /// <summary>识别来源：local / ollama / openai / none。</summary>
        public string Source { get; set; } = "none";

        public string Title { get; set; } = string.Empty;

        public bool IsTraditional => Script == PosterScript.ZhHant;

        public bool IsSimplified => Script == PosterScript.ZhHans;

        /// <summary>结果是否足以直接采信（非 unknown 且置信度达标）。</summary>
        public bool IsDecisive(double minConfidence) {
            return Script != PosterScript.Unknown && Confidence >= minConfidence;
        }

        public static PosterClassification Unknown(string source = "none", double confidence = 0) {
            return new PosterClassification {
                Script = PosterScript.Unknown,
                Confidence = confidence,
                Source = source
            };
        }

        public static PosterScript ParseScript(string raw) {
            if (string.IsNullOrWhiteSpace(raw)) return PosterScript.Unknown;

            var value = raw.Trim().ToLowerInvariant().Replace("_", "-").Replace(" ", "-");
            if (value.StartsWith("zh-hans", StringComparison.Ordinal) ||
                value.StartsWith("zh-cn", StringComparison.Ordinal) ||
                value.StartsWith("zh-sg", StringComparison.Ordinal))
                return PosterScript.ZhHans;
            if (value.StartsWith("zh-hant", StringComparison.Ordinal) ||
                value.StartsWith("zh-tw", StringComparison.Ordinal) ||
                value.StartsWith("zh-hk", StringComparison.Ordinal) ||
                value.StartsWith("zh-mo", StringComparison.Ordinal))
                return PosterScript.ZhHant;

            switch (value) {
                case "zh-hans":
                case "zh-cn":
                case "zh-sg":
                case "hans":
                case "chs":
                case "simplified":
                case "simplified-chinese":
                case "简体":
                case "简体中文":
                    return PosterScript.ZhHans;
                case "zh-hant":
                case "zh-tw":
                case "zh-hk":
                case "zh-mo":
                case "hant":
                case "cht":
                case "traditional":
                case "traditional-chinese":
                case "繁体":
                case "繁体中文":
                case "繁體":
                case "繁體中文":
                    return PosterScript.ZhHant;
                case "textless":
                case "none-title":
                case "no-text":
                    return PosterScript.Textless;
                case "en":
                case "eng":
                case "english":
                    return PosterScript.English;
                case "latin":
                    return PosterScript.Latin;
                case "ja":
                case "jp":
                case "japanese":
                    return PosterScript.Japanese;
                case "ko":
                case "kr":
                case "korean":
                    return PosterScript.Korean;
                case "cyrillic":
                    return PosterScript.Cyrillic;
                case "arabic":
                    return PosterScript.Arabic;
                case "devanagari":
                    return PosterScript.Devanagari;
                case "thai":
                    return PosterScript.Thai;
                case "hebrew":
                    return PosterScript.Hebrew;
                case "greek":
                    return PosterScript.Greek;
                case "other":
                case "other-script":
                    return PosterScript.Other;
                default:
                    return PosterScript.Unknown;
            }
        }

        public static double ClampConfidence(double value) {
            if (double.IsNaN(value) || double.IsInfinity(value)) return 0;
            if (value < 0) return 0;
            if (value > 1) return 1;
            return value;
        }
    }
}