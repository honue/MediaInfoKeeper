using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Providers;

namespace MediaInfoKeeper.Services.PosterLanguage {
    /// <summary>
    ///     候选海报的语言分桶（对应设置项「候选图片优先级顺序」里的 token）。
    /// </summary>
    internal enum PosterBucket {
        Simplified,
        Traditional,
        UnknownChinese,
        OriginalLanguage,
        English,
        NoLanguage,
        Other
    }

    /// <summary>
    ///     把远程候选图片按用户配置的优先级顺序排列（语言分桶 → 分辨率/评分），供换图时逐张识别。
    /// </summary>
    internal static class PosterCandidateSelector {
        // 语言分桶优先按候选自身语言归类；非中文候选若与媒体原语言一致，会单独归入 OriginalLanguage，
        // 便于用户把“简体中文 → 原语言 → 其它语言 → 繁体中文”设为回退顺序。
        private static readonly PosterBucket[] DefaultOrder = {
            PosterBucket.Simplified,
            PosterBucket.OriginalLanguage,
            PosterBucket.UnknownChinese,
            PosterBucket.English,
            PosterBucket.NoLanguage,
            PosterBucket.Other,
            PosterBucket.Traditional
        };

        private static readonly char[] TokenSeparators = { ',', ';', '>', '|', '/', '，', '；', '、', ' ', '\t', '\r', '\n' };

        private static readonly Dictionary<string, string> LanguageAliases = new(StringComparer.OrdinalIgnoreCase) {
            ["eng"] = "en", ["jpn"] = "ja", ["kor"] = "ko", ["zho"] = "zh", ["chi"] = "zh",
            ["cmn"] = "zh", ["yue"] = "zh", ["chs"] = "zh", ["cht"] = "zh", ["cn"] = "zh",
            ["hans"] = "zh", ["hant"] = "zh", ["zhcn"] = "zh", ["zhtw"] = "zh", ["zhhk"] = "zh",
            ["fra"] = "fr", ["fre"] = "fr", ["deu"] = "de", ["ger"] = "de", ["spa"] = "es",
            ["ita"] = "it", ["por"] = "pt", ["rus"] = "ru", ["ara"] = "ar", ["hin"] = "hi",
            ["tha"] = "th", ["heb"] = "he", ["iw"] = "he",
            ["ell"] = "el", ["gre"] = "el", ["nld"] = "nl", ["dut"] = "nl", ["pol"] = "pl",
            ["tur"] = "tr", ["swe"] = "sv", ["nor"] = "no", ["dan"] = "da", ["fin"] = "fi",
            ["ces"] = "cs", ["cze"] = "cs", ["hun"] = "hu", ["ron"] = "ro", ["rum"] = "ro",
            ["ukr"] = "uk", ["vie"] = "vi", ["ind"] = "id", ["msa"] = "ms", ["may"] = "ms",
            ["fas"] = "fa", ["per"] = "fa", ["urd"] = "ur", ["ben"] = "bn", ["tam"] = "ta",
            ["tel"] = "te", ["kan"] = "kn", ["mal"] = "ml", ["mar"] = "mr", ["nep"] = "ne",
            ["pan"] = "pa", ["guj"] = "gu", ["sin"] = "si", ["mya"] = "my", ["khm"] = "km",
            ["lao"] = "lo", ["amh"] = "am", ["tir"] = "ti", ["hye"] = "hy", ["arm"] = "hy",
            ["kat"] = "ka", ["geo"] = "ka", ["aze"] = "az", ["kaz"] = "kk", ["kir"] = "ky",
            ["mon"] = "mn", ["tgk"] = "tg", ["tuk"] = "tk", ["pus"] = "ps", ["uig"] = "ug",
            ["snd"] = "sd", ["kur"] = "ku", ["ckb"] = "ckb", ["yid"] = "yi", ["ji"] = "yi",
            ["isl"] = "is", ["ice"] = "is", ["mlt"] = "mt", ["lat"] = "la", ["lit"] = "lt",
            ["lav"] = "lv", ["est"] = "et", ["slk"] = "sk", ["slo"] = "sk", ["slv"] = "sl",
            ["hrv"] = "hr", ["srp"] = "sr", ["bos"] = "bs", ["sqi"] = "sq", ["alb"] = "sq",
            ["mkd"] = "mk", ["bul"] = "bg", ["bel"] = "be", ["eus"] = "eu", ["baq"] = "eu",
            ["glg"] = "gl", ["cat"] = "ca", ["cym"] = "cy", ["wel"] = "cy", ["gle"] = "ga"
        };

        // 非拉丁文字语言（ISO 639-1/2/3 常见代码）。不在集合里的 2~3 字母代码按拉丁文字语言处理。
        private static readonly HashSet<string> NonLatinLanguages = new(StringComparer.OrdinalIgnoreCase) {
            "zh", "ja", "ko", "ru", "uk", "be", "bg", "sr", "mk", "kk", "ky", "mn", "tg", "tk",
            "tt", "ba", "cv", "ce", "ab", "av", "os", "sah", "udm", "kv", "mhr", "myv", "tyv",
            "bxr", "bua", "che", "chv", "inh", "kbd", "krc", "kum", "lez", "lbe", "nog", "tab",
            "ady", "dar", "gag", "ar", "fa", "ur", "ps", "ug", "sd", "ku", "ckb", "hi", "mr",
            "ne", "sa", "bh", "mai", "kok", "doi", "bho", "th", "he", "yi", "el", "hy", "ka",
            "am", "ti", "bn", "as", "ta", "te", "kn", "ml", "gu", "pa", "si", "my", "km", "lo",
            "bo", "dz", "ii", "ug", "dv", "chr", "iu", "oj", "cr", "ti", "gez"
        };

        public static List<PosterBucket> ParseOrder(string raw) {
            var order = new List<PosterBucket>();
            if (!string.IsNullOrWhiteSpace(raw)) {
                foreach (var token in raw.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries)) {
                    var bucket = ParseToken(token);
                    if (bucket.HasValue) {
                        if (!order.Contains(bucket.Value)) order.Add(bucket.Value);
                        continue;
                    }

                    // 兼容用 - 串联的顺序写法（如 Simplified-OriginalLanguage-English）；
                    // 先整段尝试解析，保证 zh-Hans / zh-Hant 这类带连字符的语言代码不会被拆坏。
                    if (token.IndexOf('-') < 0) continue;
                    foreach (var part in token.Split('-', StringSplitOptions.RemoveEmptyEntries)) {
                        var partBucket = ParseToken(part);
                        if (partBucket.HasValue && !order.Contains(partBucket.Value))
                            order.Add(partBucket.Value);
                    }
                }
            }

            // 未配置的桶按默认顺序追加到末尾，保证任何候选都有归属。
            foreach (var bucket in DefaultOrder)
                if (!order.Contains(bucket))
                    order.Add(bucket);

            return order;
        }

        private static PosterBucket? ParseToken(string token) {
            var value = (token ?? string.Empty).Trim().ToLowerInvariant();
            switch (value) {
                case "simplified":
                case "zh-hans":
                case "zh-cn":
                case "chs":
                case "简体":
                case "简体中文":
                case "简中":
                    return PosterBucket.Simplified;
                case "traditional":
                case "zh-hant":
                case "zh-tw":
                case "cht":
                case "繁体":
                case "繁体中文":
                case "繁中":
                    return PosterBucket.Traditional;
                case "unknownchinese":
                case "chinese":
                case "zh":
                case "中文":
                    return PosterBucket.UnknownChinese;
                case "originallanguage":
                case "original":
                case "orig":
                case "tl":
                case "原语言":
                case "媒体原语言":
                case "原声":
                    return PosterBucket.OriginalLanguage;
                case "english":
                case "en":
                case "英语":
                case "英文":
                    return PosterBucket.English;
                case "nolanguage":
                case "none":
                case "unknown":
                case "未标注":
                case "未标注语言":
                case "无语言":
                    return PosterBucket.NoLanguage;
                case "other":
                case "otherlanguage":
                case "其他":
                case "其他语言":
                    return PosterBucket.Other;
                default:
                    return null;
            }
        }

        public static string NormalizeLanguage(string language) {
            if (string.IsNullOrWhiteSpace(language)) return string.Empty;
            return language.Trim().ToLowerInvariant().Replace('_', '-');
        }

        public static string FirstSubtag(string language) {
            var value = NormalizeLanguage(language);
            if (value.Length == 0) return string.Empty;
            var dash = value.IndexOf('-');
            return dash > 0 ? value.Substring(0, dash) : value;
        }

        /// <summary>把常见的 ISO 639-2/3 语言代码归一到 ISO 639-1 主语言代码，便于原语言匹配。</summary>
        public static string CanonicalFirstSubtag(string language) {
            var first = FirstSubtag(language);
            if (first.Length == 0) return string.Empty;
            return LanguageAliases.TryGetValue(first, out var canonical) ? canonical : first;
        }

        public static bool IsNoLanguageMarker(string language) {
            var first = CanonicalFirstSubtag(language);
            if (first.Length == 0) return true;
            return first == "xx" || first == "und" || first == "zxx" || first == "none" ||
                   first == "null" || first == "unknown" || first == "mul" || first == "mis";
        }

        public static bool IsSimplifiedChinese(string language) {
            var lang = NormalizeLanguage(language);
            return lang == "zh-cn" || lang == "zh-sg" || lang == "zh-hans" || lang == "zh-chs" ||
                   lang == "chs" || lang == "cn" || lang == "hans" ||
                   lang.StartsWith("zh-hans", StringComparison.Ordinal) ||
                   lang.StartsWith("zh-cn", StringComparison.Ordinal) ||
                   lang.StartsWith("zh-sg", StringComparison.Ordinal);
        }

        public static bool IsTraditionalChinese(string language) {
            var lang = NormalizeLanguage(language);
            return lang == "zh-tw" || lang == "zh-hk" || lang == "zh-mo" || lang == "zh-hant" ||
                   lang == "zh-cht" || lang == "cht" || lang == "hant" ||
                   lang.StartsWith("zh-hant", StringComparison.Ordinal) ||
                   lang.StartsWith("zh-tw", StringComparison.Ordinal) ||
                   lang.StartsWith("zh-hk", StringComparison.Ordinal) ||
                   lang.StartsWith("zh-mo", StringComparison.Ordinal);
        }

        public static bool IsChinese(string language) {
            var lang = NormalizeLanguage(language);
            if (lang.Length == 0) return false;
            if (lang.StartsWith("zh", StringComparison.Ordinal)) return true;
            var first = CanonicalFirstSubtag(lang);
            return first == "cn" || first == "chs" || first == "cht" || first == "zh" ||
                   first == "zho" || first == "chi" || first == "yue" || first == "cmn";
        }

        public static bool IsEnglish(string language) {
            return CanonicalFirstSubtag(language) == "en";
        }

        public static bool IsLatinScriptLanguage(string language) {
            var first = CanonicalFirstSubtag(language);
            if (first.Length == 0) return false;
            if (first == "xx" || first == "und" || first == "zxx" || first == "none" ||
                first == "null" || first == "unknown" || first == "mul" || first == "mis")
                return false;
            return !NonLatinLanguages.Contains(first);
        }

        public static bool MatchesLanguage(string candidateLanguage, string originalLanguage) {
            var candidate = NormalizeLanguage(candidateLanguage);
            var original = NormalizeLanguage(originalLanguage);
            if (candidate.Length == 0 || original.Length == 0) return false;
            if (string.Equals(candidate, original, StringComparison.Ordinal)) return true;

            var candidatePrimary = CanonicalFirstSubtag(candidate);
            var originalPrimary = CanonicalFirstSubtag(original);
            return candidatePrimary.Length > 0 &&
                   string.Equals(candidatePrimary, originalPrimary, StringComparison.Ordinal);
        }

        private static bool MatchesScriptLanguage(PosterScript script, string originalLanguage) {
            var primary = CanonicalFirstSubtag(originalLanguage);
            if (primary.Length == 0) return false;
            switch (script) {
                case PosterScript.Cyrillic:
                    return CyrillicLanguages.Contains(primary);
                case PosterScript.Arabic:
                    return ArabicLanguages.Contains(primary);
                case PosterScript.Devanagari:
                    return DevanagariLanguages.Contains(primary);
                case PosterScript.Thai:
                    return primary == "th" || primary == "tha";
                case PosterScript.Hebrew:
                    return HebrewLanguages.Contains(primary);
                case PosterScript.Greek:
                    return primary == "el" || primary == "gre" || primary == "ell" || primary == "greek";
                default:
                    return false;
            }
        }

        private static readonly HashSet<string> CyrillicLanguages = new(StringComparer.OrdinalIgnoreCase) {
            "ru", "uk", "be", "bg", "sr", "mk", "kk", "ky", "mn", "tg", "tk", "tt", "ba", "cv",
            "ce", "ab", "av", "os", "sah", "udm", "kv", "mhr", "myv", "tyv", "bxr", "bua", "che",
            "chv", "inh", "kbd", "krc", "kum", "lez", "lbe", "nog", "tab", "ady", "dar", "gag"
        };

        private static readonly HashSet<string> ArabicLanguages = new(StringComparer.OrdinalIgnoreCase) {
            "ar", "fa", "ur", "ps", "ug", "sd", "ku", "ckb"
        };

        private static readonly HashSet<string> DevanagariLanguages = new(StringComparer.OrdinalIgnoreCase) {
            "hi", "mr", "ne", "sa", "bh", "mai", "kok", "doi", "bho"
        };

        private static readonly HashSet<string> HebrewLanguages = new(StringComparer.OrdinalIgnoreCase) {
            "he", "iw", "yi", "ji"
        };

        public static PosterBucket BucketOf(RemoteImageInfo candidate, string originalLanguage = null) {
            var lang = NormalizeLanguage(candidate?.Language);
            if (IsNoLanguageMarker(lang)) return PosterBucket.NoLanguage;
            if (IsSimplifiedChinese(lang)) return PosterBucket.Simplified;
            if (IsTraditionalChinese(lang)) return PosterBucket.Traditional;
            if (IsChinese(lang)) return PosterBucket.UnknownChinese;
            if (MatchesLanguage(lang, originalLanguage)) return PosterBucket.OriginalLanguage;

            if (IsEnglish(lang)) return PosterBucket.English;
            return PosterBucket.Other;
        }

        /// <summary>
        ///     把 OCR/大模型识别出的文字脚本映射为语言分桶（用于判断当前图片自身的优先级）。
        ///     - 中文简繁桶优先于媒体原语言匹配；识别不出文字按未标注简繁的中文处理；无文字按未标注语言处理。
        ///     - 本地 OCR 只能识别拉丁字母脚本，无法区分 en/fr/de 等语种：候选图片有明确语言标注时按标注归类；
        ///       当前图片没有标注时，若媒体原语言本身使用拉丁文字则按原语言处理，否则按英语处理。
        ///     - 西里尔/阿拉伯/天城文/泰文/希伯来/希腊脚本按媒体原语言脚本族匹配，匹配时归原语言，否则归其他。
        /// </summary>
        public static PosterBucket BucketOfClassification(PosterClassification classification,
            string originalLanguage, string candidateLanguage = null) {
            var script = classification?.Script ?? PosterScript.Unknown;
            var fallback = CanonicalFirstSubtag(candidateLanguage);
            switch (script) {
                case PosterScript.ZhHans:
                    return PosterBucket.Simplified;
                case PosterScript.ZhHant:
                    return PosterBucket.Traditional;
                case PosterScript.Textless:
                    return PosterBucket.NoLanguage;
                case PosterScript.Unknown:
                    return PosterBucket.UnknownChinese;
                case PosterScript.English:
                    return MatchesLanguage("en", originalLanguage)
                        ? PosterBucket.OriginalLanguage
                        : PosterBucket.English;
                case PosterScript.Japanese:
                    return MatchesLanguage("ja", originalLanguage)
                        ? PosterBucket.OriginalLanguage
                        : PosterBucket.Other;
                case PosterScript.Korean:
                    return MatchesLanguage("ko", originalLanguage)
                        ? PosterBucket.OriginalLanguage
                        : PosterBucket.Other;
                case PosterScript.Latin:
                    if (fallback.Length > 0 && IsLatinScriptLanguage(fallback)) {
                        if (MatchesLanguage(fallback, originalLanguage)) return PosterBucket.OriginalLanguage;
                        return IsEnglish(fallback) ? PosterBucket.English : PosterBucket.Other;
                    }

                    if (IsLatinScriptLanguage(originalLanguage)) return PosterBucket.OriginalLanguage;
                    return PosterBucket.English;
                case PosterScript.Cyrillic:
                case PosterScript.Arabic:
                case PosterScript.Devanagari:
                case PosterScript.Thai:
                case PosterScript.Hebrew:
                case PosterScript.Greek:
                    return MatchesScriptLanguage(script, originalLanguage)
                        ? PosterBucket.OriginalLanguage
                        : PosterBucket.Other;
                case PosterScript.Other:
                default:
                    if (fallback.Length > 0) {
                        if (MatchesLanguage(fallback, originalLanguage)) return PosterBucket.OriginalLanguage;
                        if (IsEnglish(fallback)) return PosterBucket.English;
                    }

                    return PosterBucket.Other;
            }
        }

        public static int RankOf(PosterBucket bucket, IReadOnlyList<PosterBucket> order) {
            if (order == null) return int.MaxValue;
            for (var i = 0; i < order.Count; i++)
                if (order[i] == bucket)
                    return i;

            return int.MaxValue;
        }

        /// <summary>
        ///     候选按语言标注理论上可能达到的最好名次（下载前预筛，避免明知不可能更优还下载识别）。
        ///     TMDB 常把简繁都标成 zh，所以中文标注候选可能实际识别为简体，需要按简体等桶的最低名次计算。
        /// </summary>
        public static int PotentialRankOf(RemoteImageInfo candidate, string originalLanguage,
            IReadOnlyList<PosterBucket> order) {
            var rank = RankOf(BucketOf(candidate, originalLanguage), order);
            if (IsChinese(candidate?.Language)) {
                rank = Math.Min(rank, RankOf(PosterBucket.Simplified, order));
                rank = Math.Min(rank, RankOf(PosterBucket.UnknownChinese, order));
                rank = Math.Min(rank, RankOf(PosterBucket.Traditional, order));
            }

            // 任何候选都可能是无字图（识别为 Textless → NoLanguage）。
            rank = Math.Min(rank, RankOf(PosterBucket.NoLanguage, order));
            return rank;
        }

        public static bool IsHttpUrl(string url) {
            return !string.IsNullOrWhiteSpace(url) &&
                   Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
                   (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        public static List<RemoteImageInfo> Order(IEnumerable<RemoteImageInfo> candidates, string originalLanguage,
            string priorityOrder) {
            var result = new List<RemoteImageInfo>();
            if (candidates == null) return result;

            var order = ParseOrder(priorityOrder);
            var bucketIndex = new Dictionary<PosterBucket, int>();
            for (var i = 0; i < order.Count; i++) bucketIndex[order[i]] = i;

            var ordered = candidates
                .Where(c => c != null && IsHttpUrl(c.Url))
                .Select(c => new {
                    Candidate = c,
                    Bucket = BucketOf(c, originalLanguage),
                    PotentialRank = PotentialRankOf(c, originalLanguage, order)
                })
                // 先按“理论最好名次”排：TMDB 的简体中文海报常统一标成 zh，
                // 若只按标注桶排序会排在韩语原语言候选之后，导致简化候选还没轮到就被韩语海报截胡。
                .OrderBy(x => x.PotentialRank)
                .ThenBy(x => bucketIndex.TryGetValue(x.Bucket, out var idx) ? idx : int.MaxValue)
                .ThenByDescending(x => (long)(x.Candidate.Width ?? 0) * (x.Candidate.Height ?? 0))
                .ThenByDescending(x => x.Candidate.CommunityRating ?? 0)
                .ThenByDescending(x => x.Candidate.VoteCount ?? 0)
                .ThenBy(x => x.Candidate.ProviderName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.Candidate.Url, StringComparer.Ordinal);

            var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in ordered) {
                var url = item.Candidate.Url.Trim();
                if (!seenUrls.Add(url)) continue;
                result.Add(item.Candidate);
            }

            return result;
        }
    }
}