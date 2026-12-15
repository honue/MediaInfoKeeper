using System;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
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

            if (item is Series or Season or Episode) {
                var name = item is Episode ? item.FileName : item.Name;
                if (item is Season season) {
                    var seriesName = string.IsNullOrWhiteSpace(season.SeriesName) ? season.Series?.Name : season.SeriesName;
                    if (!string.IsNullOrWhiteSpace(seriesName)) name = $"{seriesName} {season.Name}";
                }

                Plugin.SharedLogger?.Info("刷新元数据 {0} {1} id={2} metadata={3} images={4}",
                    item.GetType().Name, name, item.InternalId, options.MetadataRefreshMode, options.ImageRefreshMode);
            }
            else if (item is Video or Audio) Plugin.SharedLogger?.Info("刷新元数据 {0}", item.FileName);

            var previousSeriesKey = (item as Series)?.PresentationUniqueKey;
            await RefreshFullItemAsync(item, options, cancellationToken, allowFfProcess).ConfigureAwait(false);

            if (item is Series series &&
                !string.Equals(previousSeriesKey, series.PresentationUniqueKey, StringComparison.Ordinal)) {
                // 剧识别后展示标识可能改变。按物理祖先关系找季和集，不能依赖此时已经失效的展示关联。
                var children = Plugin.LibraryManager.GetItemList(new InternalItemsQuery {
                    AncestorIds = new[] { series.InternalId },
                    IncludeItemTypes = new[] { nameof(Season), nameof(Episode) },
                    Recursive = true,
                    GroupByPresentationUniqueKey = false
                });
                foreach (var child in children)
                    if (!string.Equals(child.SeriesPresentationUniqueKey, series.PresentationUniqueKey,
                            StringComparison.Ordinal))
                        MetaDataRunner.QueueAssociationValidation(child.InternalId);
            }
        }

        private async Task RefreshFullItemAsync(BaseItem item, MetadataRefreshOptions options,
            CancellationToken cancellationToken, bool allowFfProcess) {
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
