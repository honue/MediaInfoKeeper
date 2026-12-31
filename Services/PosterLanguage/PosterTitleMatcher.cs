using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml.Linq;

namespace MediaInfoKeeper.Services.PosterLanguage {
    /// <summary>
    ///     当 OCR/大模型置信度低或无法区分简繁时，把识别出的图片标题与 NFO 中的简体片名比对：
    ///     - 图片文字与简体片名一致（或高度相似）→ 判为简体；
    ///     - 图片文字转换成简体后与片名一致（说明原字含繁体专用字形）→ 判为繁体；
    ///     - 对不上则不干预，保留原识别结果。
    /// </summary>
    internal static class PosterTitleMatcher {
        private const double TitleMatchConfidence = 0.93;

        private static readonly Lazy<Dictionary<string, string>> TraditionalToSimplified =
            new(LoadTraditionalToSimplified, isThreadSafe: true);

        public static PosterClassification Apply(PosterClassification source, string referenceTitle,
            double decisionThreshold) {
            if (source == null || string.IsNullOrWhiteSpace(source.Title) ||
                string.IsNullOrWhiteSpace(referenceTitle))
                return source;
            // 已明确识别为日文/韩文的标题不要被中文片名比对覆盖（避免把日文汉字/韩文汉字误判为中文简繁）。
            if (source.Script == PosterScript.Japanese || source.Script == PosterScript.Korean)
                return source;

            var recognized = Normalize(source.Title);
            var expected = Normalize(referenceTitle);
            if (recognized.Length == 0 || expected.Length == 0) return source;
            // NFO 的 title 不一定是中文：外语片没有中文译名时可能是英文/原语言片名，
            // 此时不能拿它做“简体片名”比对，否则英文海报命中英文片名会被误判成简体中文。
            if (!ContainsHan(expected) || !ContainsHan(recognized)) return source;

            var simplifiedRecognized = ToSimplified(recognized);
            var hasTraditionalGlyphs = !string.Equals(simplifiedRecognized, recognized, StringComparison.Ordinal);

            if (!hasTraditionalGlyphs && IsTitleMatch(recognized, expected))
                return WithTitleMatch(source, PosterScript.ZhHans);

            if (hasTraditionalGlyphs && IsTitleMatch(simplifiedRecognized, expected))
                return WithTitleMatch(source, PosterScript.ZhHant);

            return source;
        }

        private static PosterClassification WithTitleMatch(PosterClassification source, PosterScript script) {
            var sourceLabel = string.IsNullOrWhiteSpace(source.Source) ? "title-match" : source.Source + "+title-match";
            return new PosterClassification {
                Script = script,
                Confidence = Math.Max(source.Confidence, TitleMatchConfidence),
                Source = sourceLabel,
                Title = source.Title
            };
        }

        private static bool IsTitleMatch(string recognized, string expected) {
            if (string.Equals(recognized, expected, StringComparison.Ordinal)) return true;

            var shorter = recognized.Length <= expected.Length ? recognized : expected;
            var longer = recognized.Length <= expected.Length ? expected : recognized;
            if (shorter.Length >= 2 && longer.Contains(shorter, StringComparison.Ordinal)) return true;

            var maxLength = Math.Max(recognized.Length, expected.Length);
            if (maxLength < 4) return false;

            var distance = LevenshteinDistance(recognized, expected);
            return 1.0 - distance / (double)maxLength >= 0.75;
        }

        private static string Normalize(string text) {
            if (string.IsNullOrWhiteSpace(text)) return string.Empty;

            var normalized = text.Normalize(NormalizationForm.FormKC);
            var builder = new StringBuilder(normalized.Length);
            foreach (var ch in normalized) {
                if (IsHan(ch)) {
                    builder.Append(ch);
                }
                else if (char.IsLetterOrDigit(ch)) {
                    builder.Append(char.ToLowerInvariant(ch));
                }
            }

            return builder.ToString();
        }

        private static string ToSimplified(string text) {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            Dictionary<string, string> map;
            try {
                map = TraditionalToSimplified.Value;
            }
            catch {
                return text;
            }

            if (map.Count == 0) return text;

            var builder = new StringBuilder(text.Length);
            foreach (var rune in text.EnumerateRunes()) {
                var key = rune.ToString();
                builder.Append(map.TryGetValue(key, out var simplified) ? simplified : key);
            }

            return builder.ToString();
        }

        private static bool IsHan(char ch) {
            return (ch >= 0x3400 && ch <= 0x4DBF) ||
                   (ch >= 0x4E00 && ch <= 0x9FFF) ||
                   (ch >= 0xF900 && ch <= 0xFAFF);
        }

        private static bool ContainsHan(string text) {
            if (string.IsNullOrEmpty(text)) return false;
            foreach (var rune in text.EnumerateRunes()) {
                var value = rune.Value;
                if ((value >= 0x3400 && value <= 0x4DBF) ||
                    (value >= 0x4E00 && value <= 0x9FFF) ||
                    (value >= 0xF900 && value <= 0xFAFF) ||
                    (value >= 0x20000 && value <= 0x323AF))
                    return true;
            }

            return false;
        }

        private static int LevenshteinDistance(string a, string b) {
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;

            var previous = new int[b.Length + 1];
            var current = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) previous[j] = j;

            for (var i = 1; i <= a.Length; i++) {
                current[0] = i;
                for (var j = 1; j <= b.Length; j++) {
                    var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
                }

                var swap = previous;
                previous = current;
                current = swap;
            }

            return previous[b.Length];
        }

        private static Dictionary<string, string> LoadTraditionalToSimplified() {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var assembly = typeof(PosterTitleMatcher).Assembly;
            var resourceName = Array.Find(assembly.GetManifestResourceNames(),
                name => name.EndsWith("TSCharacters.txt", StringComparison.OrdinalIgnoreCase));
            if (string.IsNullOrEmpty(resourceName)) return map;

            using var stream = assembly.GetManifestResourceStream(resourceName);
            if (stream == null) return map;

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string line;
            while ((line = reader.ReadLine()) != null) {
                line = line.TrimStart('\uFEFF').Trim();
                if (line.Length == 0 || line[0] == '#') continue;

                var tab = line.IndexOf('\t');
                if (tab <= 0 || tab >= line.Length - 1) continue;

                var source = line.Substring(0, tab).Trim();
                var target = line.Substring(tab + 1).Trim();
                if (source.Length == 0 || target.Length == 0) continue;

                var whitespace = target.IndexOfAny(new[] { ' ', '\t' });
                if (whitespace > 0) target = target.Substring(0, whitespace);

                var firstRuneEnd = FirstRuneLength(target);
                if (firstRuneEnd <= 0) continue;
                var simplified = target.Substring(0, firstRuneEnd);
                if (!string.Equals(source, simplified, StringComparison.Ordinal))
                    map[source] = simplified;
            }

            return map;
        }

        private static int FirstRuneLength(string text) {
            if (string.IsNullOrEmpty(text)) return 0;
            return char.IsHighSurrogate(text[0]) && text.Length >= 2 && char.IsLowSurrogate(text[1]) ? 2 : 1;
        }
    }
}
