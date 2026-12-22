using System.ComponentModel;
using System.Linq;
using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Editors;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.GenericEdit;
using Emby.Web.GenericEdit.Elements.List;

namespace MediaInfoKeeper.Options {
    public sealed class LibrarySettings {
        public bool EnableStrmFileWatcher { get; set; } = true;
        public int FileChangeRefreshDelaySeconds { get; set; } = 15;
        public bool EnforceLibraryOrder { get; set; }
    }

    public class LibraryPageOptions : EditableOptionsBase {
        internal const string MetadataTitle = "元数据下载器";
        internal const string ImageTitle = "图像下载器";

        public override string EditorTitle => "媒体库";
        public override string EditorDescription => string.Empty;

        [DisplayName("STRM 文件监听")]
        [Description("监听所有媒体库中的 STRM 文件变化。使用 NFS 等网络挂载或子目录较多时，关闭监听可缩短 Emby 启动时间。")]
        public bool EnableStrmFileWatcher { get; set; } = true;

        [DisplayName("Emby入库扫描延迟（秒）")]
        [Description("控制 Emby 实时入库扫描的等待时间，Emby 默认值 90s。光速入库，不建议小于10s。")]
        [MinValue(5)]
        [MaxValue(90)]
        public int FileChangeRefreshDelaySeconds { get; set; } = 10;

        [DisplayName("统一媒体库顺序")]
        [Description("让所有用户的媒体库顺序跟随首个管理员的 OrderedViews 配置。")]
        public bool EnforceLibraryOrder { get; set; } = false;

        public GenericItemList SubtitleProviders { get; set; } = new();
        public GenericItemList MetadataProviders { get; set; } = new();
        public GenericItemList ImageProviders { get; set; } = new();

        public override IEditObjectContainer CreateEditContainer() {
            var container = (EditObjectContainer)base.CreateEditContainer();
            var root = container.EditorRoot;
            if (root?.EditorItems == null) return container;

            var items = root.EditorItems;
            root.EditorItems = new EditorBase[] {
                new EditorGroup("实时入库设置", items.Where(item => (item.Name ?? item.Id) is
                    nameof(EnableStrmFileWatcher) or nameof(FileChangeRefreshDelaySeconds)).ToArray(),
                    "realtimeScanGroup", root.Id, null),
                new EditorGroup("媒体库设置", items.Where(item => (item.Name ?? item.Id) is
                    nameof(EnforceLibraryOrder) or nameof(SubtitleProviders)).ToArray(), "libraryGroup", root.Id, null),
                new EditorGroup(MetadataTitle, items.Where(item => (item.Name ?? item.Id) == nameof(MetadataProviders)).ToArray(),
                    "metadataGroup", root.Id, null),
                new EditorGroup(ImageTitle, items.Where(item => (item.Name ?? item.Id) == nameof(ImageProviders)).ToArray(),
                    "imageGroup", root.Id, null)
            };
            return container;
        }
    }
}
