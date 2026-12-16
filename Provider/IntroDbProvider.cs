using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Providers;
using MediaInfoKeeper.Common;
using MediaInfoKeeper.Services;

namespace MediaInfoKeeper.Provider {
    public sealed class IntroDbProvider :
        IRemoteMetadataProvider<Episode, EpisodeInfo>,
        ICustomMetadataProvider<Episode>,
        IHasOrder {
        public const string ProviderName = "IntroDB";
        public const int DefaultOrder = int.MaxValue - 9;

        public async Task<ItemUpdateType> FetchAsync(
            MetadataResult<Episode> itemResult,
            MetadataRefreshOptions options,
            LibraryOptions libraryOptions,
            CancellationToken cancellationToken) {
            var item = itemResult?.Item;
            if (!ShouldFetch(itemResult, libraryOptions)) return ItemUpdateType.None;

            var result = await IntroDbService.GetMarkersAsync(item, cancellationToken).ConfigureAwait(false);
            if (result?.Found != true) return ItemUpdateType.None;

            return IntroDbMarkerSource.ApplyMarkers(itemResult, result.IntroStartTicks,
                result.IntroEndTicks, result.CreditsStartTicks);
        }

        public int Order => DefaultOrder;

        public Task<MetadataResult<Episode>> GetMetadata(EpisodeInfo info, CancellationToken cancellationToken) {
            return Task.FromResult(new MetadataResult<Episode> {
                Item = new Episode()
            });
        }

        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(EpisodeInfo searchInfo,
            CancellationToken cancellationToken) {
            return Task.FromResult<IEnumerable<RemoteSearchResult>>(Array.Empty<RemoteSearchResult>());
        }

        public string Name => ProviderName;

        public Task<HttpResponseInfo> GetImageResponse(string url, CancellationToken cancellationToken) {
            return Task.FromResult<HttpResponseInfo>(null);
        }

        private static bool ShouldFetch(MetadataResult<Episode> itemResult, LibraryOptions libraryOptions) {
            var item = itemResult?.Item;
            return item != null &&
                   libraryOptions != null &&
                   item.IsMetadataFetcherEnabled(libraryOptions, ProviderName) &&
                   IntroDbMarkerSource.GetMissingSegments(itemResult) !=
                   IntroDbMarkerSource.MarkerSegments.None;
        }
    }
}
