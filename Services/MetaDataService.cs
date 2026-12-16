using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaInfoKeeper.Patch;

namespace MediaInfoKeeper.Services {
    public class MetaDataService {
        private readonly IProviderManager providerManager;

        public MetaDataService(IProviderManager providerManager) {
            this.providerManager = providerManager;
        }

        internal async Task RefreshMetaDataAsync(
            BaseItem item,
            MetadataRefreshOptions options,
            CancellationToken cancellationToken,
            bool allowFfProcess) {
            if (item == null || options == null) return;

            LogRefresh(item, options);

            if (allowFfProcess) {
                using (FfProcessGuard.Allow()) {
                    await providerManager
                        .RefreshFullItem(item, options, cancellationToken)
                        .ConfigureAwait(false);
                }

                return;
            }

            await providerManager
                .RefreshFullItem(item, options, cancellationToken)
                .ConfigureAwait(false);
        }

        internal static void LogRefresh(BaseItem item, MetadataRefreshOptions options) {
            if (item is Movie or Series or Season or Episode or Audio or Book) {
                var name = item is Video or Audio ? item.FileName : item.Name;
                if (item is Season season) {
                    var seriesName = string.IsNullOrWhiteSpace(season.SeriesName) ? season.Series?.Name : season.SeriesName;
                    if (!string.IsNullOrWhiteSpace(seriesName)) name = $"{seriesName} {season.Name}";
                }

                var type = item.GetType().Name;
                if (options.MetadataRefreshMode != MetadataRefreshMode.Default &&
                    options.ImageRefreshMode != MetadataRefreshMode.Default)
                    Plugin.SharedLogger?.Info("刷新元数据 {0} {1}", type, name);
                Plugin.SharedLogger?.Debug("刷新元数据 {0} {1} id={2} metadata={3}(replace={4}) images={5}(replace={6})",
                    type, name, item.InternalId,
                    options.MetadataRefreshMode, options.ReplaceAllMetadata,
                    options.ImageRefreshMode, options.ReplaceAllImages);
            }
        }
    }
}
