using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaInfoKeeper.Patch;

namespace MediaInfoKeeper.Common {
    internal static class IntroDbMarkerSource {
        public const string MarkerSuffix = "#MIKDB";

        private static readonly ConditionalWeakTable<BaseMetadataResult, object> CompletedRefreshes =
            new();

        public static bool IsProviderMarker(ChapterInfo chapter) {
            return chapter?.Name?.EndsWith(MarkerSuffix, StringComparison.OrdinalIgnoreCase) == true;
        }

        public static bool HasAppliedMarkers(BaseMetadataResult refreshResult) {
            return refreshResult != null && CompletedRefreshes.TryGetValue(refreshResult, out _);
        }

        public static void LogHit(string providerName, string detail, long? introStartTicks, long? introEndTicks,
            long? creditsStartTicks) {
            Plugin.SharedLogger?.Info(
                "{0} 命中: {1} intro={2}-{3}, creditsStart={4}",
                providerName, detail, FormatTicks(introStartTicks), FormatTicks(introEndTicks),
                FormatTicks(creditsStartTicks));
        }

        private static string FormatTicks(long? ticks) {
            return ticks.HasValue ? new TimeSpan(ticks.Value).ToString(@"hh\:mm\:ss\.fff") : "<none>";
        }

        public static ItemUpdateType ApplyMarkers(BaseMetadataResult itemResult, long? introStartTicks,
            long? introEndTicks, long? creditsStartTicks) {
            var item = itemResult?.BaseItem;
            if (item == null || HasAppliedMarkers(itemResult)) return ItemUpdateType.None;

            var hasIntro = introStartTicks.HasValue &&
                           introEndTicks.HasValue &&
                           introEndTicks.Value > introStartTicks.Value;
            var hasCredits = creditsStartTicks.HasValue &&
                             (!item.RunTimeTicks.HasValue || creditsStartTicks.Value < item.RunTimeTicks.Value);
            if (!hasIntro && !hasCredits) return ItemUpdateType.None;

            var chapters = Plugin.IntroSkipChapterApi.GetChapters(item) ?? new List<ChapterInfo>();
            var updatedMarkerTypes = new List<MarkerType>();
            if (hasIntro) {
                updatedMarkerTypes.Add(MarkerType.IntroStart);
                updatedMarkerTypes.Add(MarkerType.IntroEnd);
            }

            if (hasCredits) updatedMarkerTypes.Add(MarkerType.CreditsStart);
            chapters.RemoveAll(chapter => chapter != null && updatedMarkerTypes.Contains(chapter.MarkerType));

            if (hasIntro) {
                chapters.Add(new ChapterInfo {
                    Name = MarkerType.IntroStart + MarkerSuffix,
                    MarkerType = MarkerType.IntroStart,
                    StartPositionTicks = introStartTicks.Value
                });
                chapters.Add(new ChapterInfo {
                    Name = MarkerType.IntroEnd + MarkerSuffix,
                    MarkerType = MarkerType.IntroEnd,
                    StartPositionTicks = introEndTicks.Value
                });
            }

            if (hasCredits) {
                chapters.Add(new ChapterInfo {
                    Name = MarkerType.CreditsStart + MarkerSuffix,
                    MarkerType = MarkerType.CreditsStart,
                    StartPositionTicks = creditsStartTicks.Value
                });
            }

            IntroMarkerProtect.SaveChapters(
                Plugin.Instance.ItemRepository,
                item,
                chapters,
                updatedMarkerTypes,
                filterPlainChapters: false);
            CompletedRefreshes.GetOrCreateValue(itemResult);
            return ItemUpdateType.MetadataImport;
        }
    }
}
