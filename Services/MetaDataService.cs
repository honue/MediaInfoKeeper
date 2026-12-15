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

            if (item is Series or Season or Episode or Movie) {
                var name = item is Episode or Movie ? item.FileName : item.Name;
                if (item is Season season) {
                    var seriesName = string.IsNullOrWhiteSpace(season.SeriesName) ? season.Series?.Name : season.SeriesName;
                    if (!string.IsNullOrWhiteSpace(seriesName)) name = $"{seriesName} {season.Name}";
                }

                Plugin.SharedLogger?.Info("刷新元数据 {0} {1} id={2} metadata={3}(replace={4}) images={5}(replace={6})",
                    item.GetType().Name, name, item.InternalId,
                    options.MetadataRefreshMode, options.ReplaceAllMetadata,
                    options.ImageRefreshMode, options.ReplaceAllImages);
            }
            else if (item is Video or Audio) Plugin.SharedLogger?.Info("刷新元数据 {0}", item.FileName);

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
    }
}
