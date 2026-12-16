using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Providers;
using MediaInfoKeeper.Common;
using MediaInfoKeeper.Services;

namespace MediaInfoKeeper.Provider {
    public sealed class TheIntroDbProvider :
        IRemoteMetadataProvider<Movie, MovieInfo>,
        IRemoteMetadataProvider<Episode, EpisodeInfo>,
        ICustomMetadataProvider<Movie>,
        ICustomMetadataProvider<Episode>,
        IHasOrder {
        public const string ProviderName = "TheIntroDB";
        public const int DefaultOrder = int.MaxValue - 10;

        public async Task<ItemUpdateType> FetchAsync(
            MetadataResult<Episode> itemResult,
            MetadataRefreshOptions options,
            LibraryOptions libraryOptions,
            CancellationToken cancellationToken) {
            var item = itemResult?.Item;
            if (!ShouldFetch(itemResult, libraryOptions)) return ItemUpdateType.None;

            var result = await TheIntroDbService.GetMarkersAsync(item, cancellationToken).ConfigureAwait(false);
            if (result?.Found != true) return ItemUpdateType.None;

            return IntroDbMarkerSource.ApplyMarkers(itemResult, result.IntroStartTicks,
                result.IntroEndTicks, result.CreditsStartTicks);
        }

        public async Task<ItemUpdateType> FetchAsync(
            MetadataResult<Movie> itemResult,
            MetadataRefreshOptions options,
            LibraryOptions libraryOptions,
            CancellationToken cancellationToken) {
            var item = itemResult?.Item;
            if (!ShouldFetch(itemResult, libraryOptions)) return ItemUpdateType.None;

            var result = await TheIntroDbService.GetMarkersAsync(item, cancellationToken).ConfigureAwait(false);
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

        public Task<MetadataResult<Movie>> GetMetadata(MovieInfo info, CancellationToken cancellationToken) {
            return Task.FromResult(new MetadataResult<Movie> {
                Item = new Movie()
            });
        }

        public Task<IEnumerable<RemoteSearchResult>> GetSearchResults(MovieInfo searchInfo,
            CancellationToken cancellationToken) {
            return Task.FromResult<IEnumerable<RemoteSearchResult>>(Array.Empty<RemoteSearchResult>());
        }

        public Task<HttpResponseInfo> GetImageResponse(string url, CancellationToken cancellationToken) {
            return Task.FromResult<HttpResponseInfo>(null);
        }

        private static bool ShouldFetch(BaseMetadataResult itemResult, LibraryOptions libraryOptions) {
            var item = itemResult?.BaseItem;
            return item != null &&
                   libraryOptions != null &&
                   item.IsMetadataFetcherEnabled(libraryOptions, ProviderName) &&
                   IntroDbMarkerSource.GetMissingSegments(itemResult) !=
                   IntroDbMarkerSource.MarkerSegments.None;
        }
    }
}
