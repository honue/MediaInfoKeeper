using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;
using MediaInfoKeeper.Common;

namespace MediaInfoKeeper.Services {
    internal static class TodbService {
        private const string MetadataUrl = "https://playback.theotherdb.org/api/metadata";
        private const string MarkerCacheScope = "todb-markers";
        private static readonly TimeSpan CacheDuration = TimeSpan.FromHours(6);
        private static readonly JsonSerializerOptions JsonOptions = new() {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };

        public static async Task<MarkerLookupResult> GetMarkersAsync(BaseItem item,
            CancellationToken cancellationToken) {
            var query = BuildQuery(item);
            var httpClient = Plugin.SharedHttpClient;
            if (query == null || httpClient == null) return null;

            var detail = TheIntroDbService.FormatItemForLog(item);
            var runtimeTicks = item.RunTimeTicks.GetValueOrDefault();
            var apiKey = Plugin.Instance?.Options?.MetaData?.ScrapersEditor?.Todb?.ApiKey?.Trim();

            try {
                var cacheKey = $"{query.PlatformType}/{query.PlatformValue}/{query.Season}/{query.Episode}/{runtimeTicks}";
                var cachedResult = PluginDiskCache.GetJson<MarkerLookupResult>(
                    MarkerCacheScope, cacheKey, CacheDuration, JsonOptions);
                if (cachedResult != null) return NotFound("cache hit");

                // 让 Emby 的网络日志可以区分各条 POST 请求。
                var requestUrl = $"{MetadataUrl}?tmdb_id={query.PlatformValue}";
                if (query.Season.HasValue && query.Episode.HasValue)
                    requestUrl += $"&season={query.Season}&episode={query.Episode}";

                PlaybackVersion selectedVersion = null;
                var selectedDistance = double.PositiveInfinity;
                MetadataPage page;
                do {
                    cancellationToken.ThrowIfCancellationRequested();
                    var request = new HttpRequestOptions {
                        Url = requestUrl,
                        CancellationToken = cancellationToken,
                        AcceptHeader = "application/json",
                        RequestContent = JsonSerializer.Serialize(query, JsonOptions).AsMemory(),
                        RequestContentType = "application/json",
                        UserAgent = "MediaInfoKeeper",
                        EnableDefaultUserAgent = false,
                        TimeoutMs = 10000,
                        CacheMode = CacheMode.None,
                        ThrowOnErrorResponse = false
                    };
                    if (!string.IsNullOrWhiteSpace(apiKey)) request.RequestHeaders["Authorization"] = "Bearer " + apiKey;

                    using var response = await httpClient.SendAsync(request, "POST").ConfigureAwait(false);
                    var status = (int)response.StatusCode;
                    if (status == 404) {
                        var missing = NotFound("404 Not Found");
                        PluginDiskCache.SetJson(MarkerCacheScope, cacheKey, missing, JsonOptions);
                        return missing;
                    }

                    if (status == 429) {
                        Plugin.SharedLogger?.Info("TODB 请求达到限制: {0}", detail);
                        return new MarkerLookupResult { RateLimited = true, Reason = "rate limited" };
                    }

                    if (status < 200 || status >= 300) {
                        Plugin.SharedLogger?.Info("TODB 查询失败: status={0}, {1}", status, detail);
                        return null;
                    }

                    using var reader = new StreamReader(response.Content);
                    var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                    page = JsonSerializer.Deserialize<MetadataPage>(body, JsonOptions);
                    if (page?.Items == null || page.Page != query.Page) {
                        Plugin.SharedLogger?.Debug("TODB 查询返回无效分页: {0}", detail);
                        return null;
                    }

                    foreach (var version in page.Items) {
                        if (version == null) continue;

                        var distance = GetRuntimeDistance(version, runtimeTicks);
                        if (selectedVersion != null && distance >= selectedDistance) continue;

                        selectedVersion = version;
                        selectedDistance = distance;
                    }

                    query.Page++;
                } while (page.HasMore && page.Items.Count > 0 && selectedDistance > 0);

                var result = ReadMarkers(selectedVersion, runtimeTicks);
                PluginDiskCache.SetJson(MarkerCacheScope, cacheKey, result, JsonOptions);
                if (result.Found)
                    IntroDbMarkerSource.LogHit("TODB", detail, result.IntroStartTicks, result.IntroEndTicks,
                        result.CreditsStartTicks);

                return result;
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception ex) {
                Plugin.SharedLogger?.Info("TODB 查询异常: {0}, {1}", detail, ex.Message);
                Plugin.SharedLogger?.Debug(ex.StackTrace);
                return null;
            }
        }

        private static MetadataQuery BuildQuery(BaseItem item) {
            if (item is Movie movie &&
                TryParseTmdbId(movie.GetProviderId(MetadataProviders.Tmdb), out var movieId))
                return new MetadataQuery { PlatformType = "tmdb_id_movie", PlatformValue = movieId };

            if (item is Episode episode &&
                episode.ParentIndexNumber is >= 0 && episode.IndexNumber is > 0 &&
                TryParseTmdbId(episode.Series?.GetProviderId(MetadataProviders.Tmdb), out var seriesId))
                return new MetadataQuery {
                    PlatformType = "tmdb_id_tv",
                    PlatformValue = seriesId,
                    Season = episode.ParentIndexNumber,
                    Episode = episode.IndexNumber
                };

            return null;
        }

        private static bool TryParseTmdbId(string value, out string id) {
            id = null;
            if (!int.TryParse(value?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number <= 0) return false;

            id = number.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        private static double GetRuntimeDistance(PlaybackVersion version, long runtimeTicks) {
            if (runtimeTicks <= 0) return 0;

            return version.RuntimeSeconds is > 0
                ? Math.Abs(version.RuntimeSeconds.Value - TimeSpan.FromTicks(runtimeTicks).TotalSeconds)
                : double.PositiveInfinity;
        }

        private static MarkerLookupResult ReadMarkers(PlaybackVersion version, long runtimeTicks) {
            var result = new MarkerLookupResult();
            if (version?.Markers == null) return NotFound("no usable segment");

            foreach (var marker in version.Markers) {
                var startTicks = SecondsToTicks(marker?.StartSeconds);
                if (!startTicks.HasValue || (runtimeTicks > 0 && startTicks.Value >= runtimeTicks)) continue;

                switch (marker.Type) {
                    case "intro" when !result.IntroEndTicks.HasValue:
                        var endTicks = SecondsToTicks(marker.EndSeconds);
                        if (endTicks.HasValue && endTicks.Value > startTicks.Value &&
                            (runtimeTicks <= 0 || endTicks.Value <= runtimeTicks)) {
                            result.IntroStartTicks = startTicks;
                            result.IntroEndTicks = endTicks;
                        }

                        break;
                    case "credits" when !result.CreditsStartTicks.HasValue && startTicks.Value > 0:
                        result.CreditsStartTicks = startTicks;
                        break;
                }
            }

            if (!result.IntroEndTicks.HasValue && !result.CreditsStartTicks.HasValue)
                return NotFound("no usable segment");

            result.Found = true;
            return result;
        }

        private static MarkerLookupResult NotFound(string reason) {
            return new MarkerLookupResult { Found = false, Reason = reason };
        }

        private static long? SecondsToTicks(decimal? seconds) {
            if (!seconds.HasValue || seconds.Value < 0 || seconds.Value > (decimal)long.MaxValue / TimeSpan.TicksPerSecond)
                return null;

            return (long)(seconds.Value * TimeSpan.TicksPerSecond);
        }

        internal sealed class MarkerLookupResult {
            public bool Found { get; set; }
            public bool RateLimited { get; set; }
            public string Reason { get; set; }
            public long? IntroStartTicks { get; set; }
            public long? IntroEndTicks { get; set; }
            public long? CreditsStartTicks { get; set; }
        }

        private sealed class MetadataQuery {
            [JsonPropertyName("platform_type")] public string PlatformType { get; init; }
            [JsonPropertyName("platform_value")] public string PlatformValue { get; init; }
            [JsonPropertyName("season_number")] public int? Season { get; init; }
            [JsonPropertyName("episode_number")] public int? Episode { get; init; }
            [JsonPropertyName("includes")] public string[] Includes { get; } = { "marker" };
            [JsonPropertyName("page")] public int Page { get; set; } = 1;
            [JsonPropertyName("page_size")] public int PageSize { get; } = 30;
        }

        private sealed class MetadataPage {
            [JsonPropertyName("page")] public int Page { get; set; }
            [JsonPropertyName("has_more")] public bool HasMore { get; set; }
            [JsonPropertyName("items")] public List<PlaybackVersion> Items { get; set; }
        }

        private sealed class PlaybackVersion {
            [JsonPropertyName("version_runtime")] public double? RuntimeSeconds { get; set; }
            [JsonPropertyName("marker")] public List<PlaybackMarker> Markers { get; set; }
        }

        private sealed class PlaybackMarker {
            [JsonPropertyName("marker_type")] public string Type { get; set; }
            [JsonPropertyName("time_start")] public decimal? StartSeconds { get; set; }
            [JsonPropertyName("time_end")] public decimal? EndSeconds { get; set; }
        }
    }
}
