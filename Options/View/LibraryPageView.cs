using System.Linq;
using System.Threading.Tasks;
using Emby.Web.GenericEdit.Elements;
using Emby.Web.GenericEdit.Elements.List;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Plugins.UI.Views;
using MediaInfoKeeper.Options.Store;
using MediaInfoKeeper.Options.UIBaseClasses.Views;

namespace MediaInfoKeeper.Options.View {
    internal sealed class LibraryPageView : PluginPageView {
        private readonly PluginOptionsStore store;

        public LibraryPageView(PluginInfo pluginInfo, PluginOptionsStore store)
            : base(pluginInfo.Id) {
            this.store = store;
            LoadPage();
        }

        private void LoadPage() {
            var config = store.GetOptions();
            var library = config.Library ?? new LibrarySettings();
            var options = new LibraryPageOptions {
                EnableStrmFileWatcher = library.EnableStrmFileWatcher,
                FileChangeRefreshDelaySeconds = library.FileChangeRefreshDelaySeconds,
                EnforceLibraryOrder = library.EnforceLibraryOrder
            };
            options.SubtitleProviders = CreateList(group => group.IsSubtitle);
            options.MetadataProviders = CreateList(group => !group.IsSubtitle && !group.IsImage);
            options.ImageProviders = CreateList(group => group.IsImage);
            ContentData = options;
        }

        private static GenericItemList CreateList(System.Func<LibraryProviderGroup, bool> filter) {
            return new GenericItemList(LibraryProviderGroup.All.Where(filter).Select(group =>
                new GenericListItem {
                    PrimaryText = group.Label,
                    Button2 = new ButtonItem("配置") { CommandId = group.Command, Icon = IconNames.settings }
                }));
        }

        public override Task<IPluginUIView> RunCommand(string itemId, string commandId, string data) {
            var group = LibraryProviderGroup.All.FirstOrDefault(g => g.Command == commandId);
            if (group == null) return base.RunCommand(itemId, commandId, data);
            return Task.FromResult<IPluginUIView>(new LibraryProviderDialog(PluginId, group) { User = User });
        }

        public override Task<IPluginUIView> OnSaveCommand(string itemId, string commandId, string data) {
            var config = store.GetOptions();
            var options = (LibraryPageOptions)ContentData;
            config.Library ??= new LibrarySettings();
            config.Library.EnableStrmFileWatcher = options.EnableStrmFileWatcher;
            config.Library.FileChangeRefreshDelaySeconds = options.FileChangeRefreshDelaySeconds;
            config.Library.EnforceLibraryOrder = options.EnforceLibraryOrder;
            store.SetOptions(config);
            LoadPage();
            return base.OnSaveCommand(itemId, commandId, data);
        }
    }
}
