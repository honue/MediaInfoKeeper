using System.ComponentModel;
using System.IO;
using System.Linq;
using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Editors;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.GenericEdit;

namespace MediaInfoKeeper.Options {
    public class MediaInfoOptions : EditableOptionsBase {
        public override string EditorTitle => "媒体信息";

        public override string EditorDescription => string.Empty;

        [DisplayName("启用 MediaInfo 预加载")]
        [Description("播放剧集时，预加载下一集媒体信息；关闭后不再自动预加载。")]
        public bool EnableMediaInfoPrefetch { get; set; } = true;

        [DisplayName("浏览剧集提取媒体信息")]
        [Description("浏览视频或音频详情接口时，若条目没有媒体信息，则后台提取并写入 JSON。")]
        public bool ExtractMediaInfoOnItemDetail { get; set; } = false;

        [DisplayName("条目移除时删除 JSON")]
        [Description("启用后，条目移除时删除已持久化的 JSON。")]
        public bool DeleteMediaInfoJsonOnRemove { get; set; } = false;

        [DisplayName("MediaInfo JSON 存储路径模板")]
        [Description("默认保存到 Emby 的 /config/data/MediaInfoKeeper。留空时保存到媒体文件同目录。支持路径模板，详见 https://github.com/honue/MediaInfoKeeper/wiki")]
        [EditFolderPicker]
        public string MediaInfoJsonRootFolder { get; set; } = GetDefaultMediaInfoJsonRootFolder();

        [DisplayName("提取尝试次数")]
        [Description("媒体信息刷新后仍检测不到音频或视频流时的最大尝试次数，包含首次提取。")]
        [MinValue(1)]
        [MaxValue(10)]
        public int ExtractMediaInfoAttemptCount { get; set; } = 3;

        [DisplayName("提取任务并发数")]
        [Description("媒体信息提取和缩略图生成共用此并发上限，默认 1。")]
        [MinValue(1)]
        [MaxValue(20)]
        public int MaxConcurrentCount { get; set; } = 1;

        public enum ThumbnailModeOption {
            [Description("仅章节图")] Chapters,
            [Description("视频预览（BIF）")] Bif
        }

        [DisplayName("生成模式")]
        [Description("BIF 用于进度条预览，也可为章节提供图片。仅章节图按已有章节抽帧，无章节时跳过。")]
        public ThumbnailModeOption ThumbnailMode { get; set; } = ThumbnailModeOption.Chapters;

        [VisibleCondition(nameof(ThumbnailMode), ValueCondition.IsEqual, nameof(ThumbnailModeOption.Bif))]
        [DisplayName("抽帧间隔（秒）")]
        [Description("可设为 1 至 300 秒。间隔越短，预览越精细，占用空间越大。")]
        [MinValue(1)]
        [MaxValue(300)]
        public int ThumbnailIntervalSeconds { get; set; } = 10;

        [VisibleCondition(nameof(ThumbnailMode), ValueCondition.IsEqual, nameof(ThumbnailModeOption.Bif))]
        [DisplayName("保存到媒体文件夹")]
        [Description("开启后将 BIF 保存到视频或 STRM 文件旁，关闭时保存到 Emby 元数据目录。")]
        public bool SaveLocalThumbnailSets { get; set; } = false;

        public void Initialize() {
        }

        public override IEditObjectContainer CreateEditContainer() {
            var container = (EditObjectContainer)base.CreateEditContainer();
            var root = container.EditorRoot;
            if (root?.EditorItems == null || root.EditorItems.Length == 0) return container;

            static bool IsThumbnailSetting(EditorBase item) =>
                (item.Name ?? item.Id) is nameof(ThumbnailMode) or nameof(ThumbnailIntervalSeconds) or nameof(SaveLocalThumbnailSets);

            root.EditorItems = new EditorBase[] {
                new EditorGroup("媒体信息提取", root.EditorItems.Where(item => !IsThumbnailSetting(item)).ToArray(), "group1", root.Id, null) {
                    Description = "插件会持续监听 .strm 文件内容变更，并阻止 Emby 系统 ffprobe/ffmpeg 运行；插件提取媒体信息或生成缩略图时按需放行。"
                },
                new EditorGroup("视频缩略图", root.EditorItems.Where(IsThumbnailSetting).ToArray(), "group2", root.Id, null) {
                    Description = "右键生成和入库自动生成共用以下设置。已有 BIF 会直接复用，不会重新抽帧或迁移文件。"
                }
            };

            return container;
        }

        internal static string GetDefaultMediaInfoJsonRootFolder() {
            try {
                var programDataPath = Plugin.Instance?.AppHost?.Resolve<IApplicationPaths>()?.ProgramDataPath;
                if (!string.IsNullOrWhiteSpace(programDataPath)) return Path.Combine(programDataPath, "data", Plugin.PluginName);
            }
            catch {
            }

            return Path.Combine("/config", "data", Plugin.PluginName);
        }
    }
}
