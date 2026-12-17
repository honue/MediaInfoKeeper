using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Emby.Web.GenericEdit.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Serialization;

namespace MediaInfoKeeper.Options.View {
    internal sealed class LibraryProviderGroup {
        public static readonly List<LibraryProviderGroup> All = BuildGroups();
        public string Label { get; }
        public string Title => IsSubtitle ? Label : Label + " · " + (IsImage ? LibraryPageOptions.ImageTitle : LibraryPageOptions.MetadataTitle);
        public string Command { get; }
        private readonly string type;
        private readonly bool images;
        public bool IsSubtitle => type == null;
        public bool IsImage => images;

        private LibraryProviderGroup(string title, string type = null, bool images = false) {
            Label = title;
            this.type = type;
            this.images = images;
            Command = "library." + (type == null ? "subtitles" : type + (images ? ".images" : ".metadata"));
        }

        private static List<LibraryProviderGroup> BuildGroups() {
            var groups = new List<LibraryProviderGroup> { new("字幕下载器") };
            foreach (var (type, name) in new[] { ("Movie", "电影"), ("Series", "剧集"), ("Season", "季"), ("Episode", "集") }) {
                groups.Add(new LibraryProviderGroup(name, type));
                groups.Add(new LibraryProviderGroup(name, type, true));
            }
            return groups;
        }

        public string[] Available(LibraryOptionsResult info) {
            var item = info.TypeOptions?.FirstOrDefault(t => t.Type == type);
            var providers = type == null ? info.SubtitleFetchers : images ? item?.ImageFetchers : item?.MetadataFetchers;
            return (providers ?? Array.Empty<LibraryOptionInfo>()).Select(p => p.Name)
                .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public (string[] names, string[] order) Read(LibraryOptions options) {
            if (type == null) return (options.DisabledSubtitleFetchers, options.SubtitleFetcherOrder);
            var item = options.TypeOptions == null ? null : options.GetTypeOptions(type);
            if (item == null) return (null, null);
            return images ? (item.ImageFetchers, item.ImageFetcherOrder) : (item.MetadataFetchers, item.MetadataFetcherOrder);
        }

        public string[] Enabled(string[] names, string[] order, string[] supported) {
            var comparer = StringComparer.OrdinalIgnoreCase;
            var enabled = type == null ? supported.Except(names, comparer).ToArray() : names;
            return (order ?? Array.Empty<string>()).Intersect(enabled, comparer).Union(enabled, comparer).ToArray();
        }

        public bool Apply(LibraryOptions options, IEnumerable<string> choices, string[] selected) {
            options.TypeOptions ??= Array.Empty<TypeOptions>();
            var (names, previous) = Read(options);
            var comparer = StringComparer.OrdinalIgnoreCase;
            var disabled = choices.Except(selected, comparer).ToArray();
            // 已启用项按右栏顺序置顶，未启用项沿用各库原顺序，新增项排在末尾。
            var remaining = (previous ?? Array.Empty<string>()).Intersect(disabled, comparer).Union(disabled, comparer);
            var order = selected.Concat(remaining).ToArray();
            // Emby 的字幕下载器使用禁用名单，其他两类使用启用名单。
            var next = type == null ? disabled : selected;
            if (names != null && names.SequenceEqual(next) && previous != null && previous.SequenceEqual(order))
                return false;
            if (type == null) {
                options.DisabledSubtitleFetchers = next;
                options.SubtitleFetcherOrder = order;
                return true;
            }
            var item = options.GetTypeOptions(type);
            if (item == null) {
                item = new TypeOptions { Type = type };
                options.TypeOptions = options.TypeOptions.Append(item).ToArray();
            }
            if (images) {
                item.ImageFetchers = next;
                item.ImageFetcherOrder = order;
            }
            else {
                item.MetadataFetchers = next;
                item.MetadataFetcherOrder = order;
            }
            return true;
        }
    }

    internal sealed class LibraryProviderDialog : MainPageTaskDialogView<LibraryProviderOptions> {
        private readonly LibraryProviderGroup group;
        private readonly Dictionary<string, string> libraryTypes = new();
        private readonly List<string> providers = new();

        public LibraryProviderDialog(string pluginId, LibraryProviderGroup group)
            : base(pluginId, new LibraryProviderOptions(), "批量配置 · " + group.Title) {
            this.group = group;
            ViewOptions.OKButtonCaption = "批量应用";
            var current = new Dictionary<string, string[]>();
            foreach (var libraries in Plugin.LibraryManager.GetVirtualFolders().GroupBy(f => f.CollectionType)) {
                var supported = group.Available(Plugin.ProviderManager.GetLibraryOptionsInfo(libraries.Key));
                // 按 Emby 声明的内容类型和下载器类别筛选，不依赖库内已保存的启用名单。
                if (supported.Length == 0) continue;
                foreach (var name in supported)
                    if (!providers.Contains(name, StringComparer.OrdinalIgnoreCase)) providers.Add(name);
                foreach (var folder in libraries) {
                    if (!Guid.TryParse(folder.Guid, out var id)) continue;
                    var key = id.ToString("N");
                    libraryTypes[key] = libraries.Key;
                    Options.Libraries.Add(new EditorSelectOption(key, folder.Name));
                    if (folder.LibraryOptions == null) continue;
                    var (names, order) = group.Read(folder.LibraryOptions);
                    if (names == null) continue;
                    current[key] = group.Enabled(names, order, supported);
                }
            }
            Options.MikProviderTransfer = JsonSerializer.Serialize(new { providers, current });
            AllowOk = libraryTypes.Count > 0 && providers.Count > 0;
        }

        private static string[] Split(string value) => (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        private string[] Selected(string value) {
            if (string.IsNullOrWhiteSpace(value) || !value.StartsWith("[", StringComparison.Ordinal))
                throw new ArgumentException("配置界面未加载完成，请刷新页面。");
            var ids = JsonSerializer.Deserialize<int[]>(value);
            if (ids == null || ids.Distinct().Count() != ids.Length || ids.Any(i => i < 0 || i >= providers.Count))
                throw new ArgumentException("所选项目无效，请重新打开。");
            return ids.Select(i => providers[i]).ToArray();
        }

        public override async Task OnOkCommand(string providerId, string commandId, string data) {
            await base.OnOkCommand(providerId, commandId, data).ConfigureAwait(false);
            var targets = Split(Options.Targets).Distinct().ToArray();
            if (targets.Length == 0 || targets.Any(id => !libraryTypes.ContainsKey(id)))
                throw new ArgumentException("请选择有效的目标媒体库。");
            var selected = Selected(Options.MikProviderTransfer);
            var serializer = Plugin.Instance.AppHost.Resolve<IJsonSerializer>();
            var changed = 0;
            var failed = 0;
            foreach (var key in targets) {
                try {
                    if (Plugin.LibraryManager.GetItemById(Guid.Parse(key)) is not CollectionFolder folder)
                        throw new InvalidOperationException("媒体库不存在。");
                    var current = folder.GetLibraryOptions();
                    if (!string.Equals(current.ContentType, libraryTypes[key], StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("媒体库类型已变化，请重新打开批量配置。");
                    var copy = serializer.DeserializeFromString<LibraryOptions>(serializer.SerializeToString(current));
                    copy.PathInfos = current.PathInfos;
                    if (!group.Apply(copy, providers, selected)) continue;
                    folder.UpdateLibraryOptions(copy);
                    changed++;
                }
                catch (Exception ex) {
                    failed++;
                    Plugin.SharedLogger.Error("批量配置 {0} 失败，媒体库 {1}：{2}", group.Title, key, ex);
                }
            }
            var message = $"{group.Title}：更新 {changed} 个，未更改 {targets.Length - changed - failed} 个，失败 {failed} 个";
            Plugin.SharedLogger.Info(message);
            if (Plugin.NotificationApi == null) return;
            try {
                await Plugin.NotificationApi.DisplayMessage(User, message, 3000).ConfigureAwait(false);
            }
            catch (Exception ex) {
                Plugin.SharedLogger.Error("发送批量配置结果提示失败：{0}", ex);
            }
        }
    }
}
