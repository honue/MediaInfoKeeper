using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;

namespace MediaInfoKeeper.Services.PosterLanguage {
    /// <summary>从媒体同目录 .nfo 读取的参考片名（title 视为简体中文标准名，originaltitle 作辅助）。</summary>
    internal sealed class PosterReferenceTitles {
        public string Title { get; set; } = string.Empty;
        public string OriginalTitle { get; set; } = string.Empty;

        public bool HasChineseTitle => ContainsHan(Title);

        public bool HasAny => !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(OriginalTitle);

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
    }

    internal static class PosterReferenceTitleResolver {
        public static PosterReferenceTitles Resolve(BaseItem item) {
            var result = new PosterReferenceTitles();
            if (item == null) return result;

            try {
                foreach (var path in GetCandidateNfoPaths(item).Distinct(StringComparer.OrdinalIgnoreCase)) {
                    if (!File.Exists(path)) continue;

                    var nfo = ReadNfoTitles(path);
                    if (nfo == null) continue;

                    if (string.IsNullOrWhiteSpace(result.Title) && !string.IsNullOrWhiteSpace(nfo.Title))
                        result.Title = nfo.Title;
                    if (string.IsNullOrWhiteSpace(result.OriginalTitle) &&
                        !string.IsNullOrWhiteSpace(nfo.OriginalTitle))
                        result.OriginalTitle = nfo.OriginalTitle;

                    if (!string.IsNullOrWhiteSpace(result.Title) && !string.IsNullOrWhiteSpace(result.OriginalTitle))
                        break;
                }
            }
            catch (Exception ex) {
                PosterLog.WarnThrottled(Plugin.SharedLogger, "nfo-title-read",
                    "海报简繁检测：读取 NFO 片名失败：{0}", ex.Message);
            }

            if (string.IsNullOrWhiteSpace(result.Title)) result.Title = (item.Name ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(result.OriginalTitle))
                result.OriginalTitle = (item.OriginalTitle ?? string.Empty).Trim();

            return result;
        }

        private static IEnumerable<string> GetCandidateNfoPaths(BaseItem item) {
            var path = item?.Path;
            if (string.IsNullOrWhiteSpace(path)) yield break;

            if (Directory.Exists(path)) {
                var dir = path;
                if (item is Series) {
                    yield return Path.Combine(dir, "tvshow.nfo");
                    yield return Path.Combine(dir, "series.nfo");
                }
                else if (item is Season) {
                    yield return Path.Combine(dir, "season.nfo");
                    var parent = Path.GetDirectoryName(dir);
                    if (!string.IsNullOrEmpty(parent)) yield return Path.Combine(parent, "tvshow.nfo");
                }
                else if (item is Movie) {
                    yield return Path.Combine(dir, "movie.nfo");
                    foreach (var videoNfo in FindVideoNfoPaths(dir)) yield return videoNfo;
                    var firstNfo = TryFirstNfo(dir);
                    if (!string.IsNullOrEmpty(firstNfo)) yield return firstNfo;
                }
                else {
                    yield return Path.Combine(dir, "tvshow.nfo");
                    yield return Path.Combine(dir, "movie.nfo");
                }

                yield break;
            }

            yield return Path.ChangeExtension(path, ".nfo");

            var folder = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(folder)) yield break;

            if (item is Movie) {
                yield return Path.Combine(folder, "movie.nfo");
                foreach (var videoNfo in FindVideoNfoPaths(folder)) yield return videoNfo;
                var firstNfo = TryFirstNfo(folder);
                if (!string.IsNullOrEmpty(firstNfo)) yield return firstNfo;
            }
            else if (item is Series) {
                yield return Path.Combine(folder, "tvshow.nfo");
            }
            else if (item is Season) {
                yield return Path.Combine(folder, "season.nfo");
                var parent = Path.GetDirectoryName(folder);
                if (!string.IsNullOrEmpty(parent)) yield return Path.Combine(parent, "tvshow.nfo");
            }
            else if (item is Episode) {
                // 剧集单集的 NFO 通常是“视频同名 .nfo”，就在单集文件同目录；
                // 少数剧集 NFO 缺失时，向上回退到季目录 season.nfo / 剧集根目录 tvshow.nfo。
                yield return Path.Combine(folder, "season.nfo");
                var parent = Path.GetDirectoryName(folder);
                if (!string.IsNullOrEmpty(parent)) yield return Path.Combine(parent, "tvshow.nfo");
                else yield return Path.Combine(folder, "tvshow.nfo");
            }
        }

        private static readonly string[] VideoExtensions = {
            ".mkv", ".mp4", ".avi", ".m4v", ".mov", ".ts", ".m2ts", ".wmv", ".flv", ".webm", ".mpg", ".mpeg",
            ".iso", ".strm"
        };

        private static List<string> FindVideoNfoPaths(string dir) {
            var result = new List<string>();
            try {
                foreach (var file in Directory.EnumerateFiles(dir)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
                    if (!VideoExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                    var nfo = Path.ChangeExtension(file, ".nfo");
                    if (File.Exists(nfo)) result.Add(nfo);
                }
            }
            catch {
                // 目录不可读时忽略，后续继续尝试 movie.nfo / 首个 nfo / item.Name。
            }

            return result;
        }

        private static string TryFirstNfo(string dir) {
            try {
                return Directory.EnumerateFiles(dir, "*.nfo")
                    .Where(p => !string.Equals(Path.GetFileName(p), "index.nfo", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
            }
            catch {
                return null;
            }
        }

        private static PosterReferenceTitles ReadNfoTitles(string path) {
            try {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = XmlReader.Create(stream, new XmlReaderSettings {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    IgnoreComments = true,
                    IgnoreWhitespace = true,
                    CloseInput = true
                });
                var doc = XDocument.Load(reader, LoadOptions.None);
                var root = doc.Root;
                if (root == null) return null;

                string title = null;
                string originalTitle = null;
                foreach (var element in root.Elements()) {
                    var name = element.Name.LocalName;
                    if (string.Equals(name, "title", StringComparison.OrdinalIgnoreCase)) {
                        if (string.IsNullOrWhiteSpace(title)) title = element.Value?.Trim();
                    }
                    else if (string.Equals(name, "originaltitle", StringComparison.OrdinalIgnoreCase)) {
                        if (string.IsNullOrWhiteSpace(originalTitle)) originalTitle = element.Value?.Trim();
                    }
                }

                return new PosterReferenceTitles {
                    Title = title ?? string.Empty,
                    OriginalTitle = originalTitle ?? string.Empty
                };
            }
            catch {
                return null;
            }
        }
    }
}
