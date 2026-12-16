using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaInfoKeeper.Patch;

namespace MediaInfoKeeper.Common {
    internal static class IntroDbMarkerSource {
        [Flags]
        public enum MarkerSegments {
            None = 0,
            Intro = 1,
            Credits = 2,
            All = Intro | Credits
        }

        public const string MarkerSuffix = "#MIKDB";

        private static readonly ConditionalWeakTable<BaseMetadataResult, RefreshMarkerState> RefreshMarkerStates =
            new();

        public static bool IsProviderMarker(ChapterInfo chapter) {
            return chapter?.Name?.EndsWith(MarkerSuffix, StringComparison.OrdinalIgnoreCase) == true;
        }

        public static MarkerSegments GetMissingSegments(BaseMetadataResult refreshResult) {
            if (refreshResult == null || !RefreshMarkerStates.TryGetValue(refreshResult, out var state))
                return MarkerSegments.All;

            lock (state) return MarkerSegments.All & ~state.FilledSegments;
        }

        public static void MarkSegmentsFilled(BaseMetadataResult refreshResult, MarkerSegments segments) {
            if (refreshResult == null || segments == MarkerSegments.None) return;

            var state = RefreshMarkerStates.GetOrCreateValue(refreshResult);
            lock (state) state.FilledSegments |= segments;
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
            if (item == null) return ItemUpdateType.None;

            var missingSegments = GetMissingSegments(itemResult);
            var hasIntro = missingSegments.HasFlag(MarkerSegments.Intro) &&
                           introStartTicks.HasValue &&
                           introEndTicks.HasValue &&
                           introEndTicks.Value > introStartTicks.Value;
            var hasCredits = missingSegments.HasFlag(MarkerSegments.Credits) &&
                             creditsStartTicks.HasValue &&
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
            var filledSegments =
                (hasIntro ? MarkerSegments.Intro : MarkerSegments.None) |
                (hasCredits ? MarkerSegments.Credits : MarkerSegments.None);
            MarkSegmentsFilled(itemResult, filledSegments);
            return ItemUpdateType.MetadataImport;
        }

        private sealed class RefreshMarkerState {
            public MarkerSegments FilledSegments { get; set; }
        }
    }
}
