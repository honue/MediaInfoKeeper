using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Logging;
using MediaInfoKeeper.Services;

namespace MediaInfoKeeper.Patch {
    internal static class ParallelEpisodeRefresh {
        private delegate Task<ItemUpdateType> RefreshRecursive(BaseItem parent, BaseItem[] children,
            MetadataRefreshOptions options, BaseItem[] folders, LibraryOptions library, bool recursive,
            Dictionary<long, bool> newItemIds, IProgress<double> progress, CancellationToken token);

        private static RefreshRecursive refresh;
        internal static volatile bool Enabled;
        internal static bool IsReady => refresh != null;

        internal static void Initialize(ILogger logger) {
            if (IsReady) return;
            var type = typeof(BaseItem);
            var method = PatchMethodResolver.Resolve(type, type.Assembly.GetName().Version,
                new MethodSignatureProfile {
                    Name = "refresh-metadata-recursive-exact",
                    MethodName = "RefreshMetadataRecursive",
                    BindingFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    ParameterTypes = new[] {
                        typeof(BaseItem[]), typeof(MetadataRefreshOptions), typeof(BaseItem[]), typeof(LibraryOptions),
                        typeof(bool), typeof(Dictionary<long, bool>), typeof(IProgress<double>), typeof(CancellationToken)
                    },
                    ReturnType = typeof(Task<ItemUpdateType>)
                }, logger, nameof(ParallelEpisodeRefresh));
            if (method == null) return;

            try {
                var invoke = method.CreateDelegate<RefreshRecursive>();
                new Harmony("mediainfokeeper.parallelepisoderefresh").Patch(method,
                    new HarmonyMethod(typeof(ParallelEpisodeRefresh), nameof(Prefix)),
                    new HarmonyMethod(typeof(ParallelEpisodeRefresh), nameof(Postfix)));
                refresh = invoke;
                PatchLog.Patched(logger, nameof(ParallelEpisodeRefresh), method);
            }
            catch (Exception ex) {
                PatchLog.InitFailed(logger, nameof(ParallelEpisodeRefresh), ex.ToString());
            }
        }

        // 并发分集会用同一个 Season 包装每次单集调用。跳过这些包装，原生递归仍会进入每个 Episode。
        private static void Postfix(BaseItem __instance, IProgress<double> __6, ref Task<ItemUpdateType> __result) {
            if (__6 is not IgnoreProgress)
                __result = MetaDataRunner.TrackRecursiveItem(__instance.InternalId, __result);
        }

        private static bool Prefix(BaseItem __instance, BaseItem[] __0, MetadataRefreshOptions __1, BaseItem[] __2,
            LibraryOptions __3, bool __4, Dictionary<long, bool> __5, IProgress<double> __6, CancellationToken __7,
            ref Task<ItemUpdateType> __result) {
            // 原生刷新子项后才进入其递归方法。根请求已记录，分集并发包装也不能重复记录季。
            if (Enabled && __6 is not IgnoreProgress && MetaDataRunner.CurrentRootId is long rootId &&
                __instance.InternalId != rootId && __1.RefreshItem(__instance))
                MetaDataService.LogRefresh(__instance, __1);

            // 单项调用直接进入原生循环。重新识别与路径受限的请求保留原生共享状态和过滤语义。
            if (!Enabled || !IsReady || __instance is not Season || __0.Length <= 1 ||
                __1.SearchResult != null || __1.RefreshPaths?.Length > 0 ||
                __1.DirectoryService is not DirectoryService ||
                !Array.TrueForAll(__0, child => child is Episode && child.InternalId > 0)) return true;

            if (!MetaDataRunner.TryBorrowEpisodeSlots(__1, __0.Length, out var extra)) return true;
            __result = RunAsync(__instance, __0, __1, __2, __3, __4, __5, __6, __7, extra);
            return false;
        }

        private static async Task<ItemUpdateType> RunAsync(BaseItem parent, BaseItem[] children,
            MetadataRefreshOptions options, BaseItem[] folders, LibraryOptions library, bool recursive,
            Dictionary<long, bool> newItemIds, IProgress<double> progress, CancellationToken token, int extra) {
            var next = -1;
            var completed = 0;
            var workers = new Task<ItemUpdateType>[extra + 1];

            async Task<ItemUpdateType> WorkerAsync(bool borrowed) {
                try {
                    // DirectoryService 内部有非线程安全的缓存，每路独立，串行处理的分集可复用缓存。
                    var directory = new DirectoryService(Plugin.SharedLogger, Plugin.FileSystem);
                    var result = ItemUpdateType.None;
                    while (true) {
                        var index = Interlocked.Increment(ref next);
                        if (index >= children.Length) break;
                        token.ThrowIfCancellationRequested();
                        var episode = (Episode)children[index];
                        var copy = CopyOptions(options, directory);
                        result |= await MetaDataRunner.RunEpisodeAsync(episode, copy, token,
                            () => refresh(parent, new BaseItem[] { episode }, copy, folders, library, recursive,
                                newItemIds, IgnoreProgress.Instance, token)).ConfigureAwait(false);
                        lock (workers) progress.Report(100.0 * ++completed / children.Length);
                    }
                    return result;
                }
                finally {
                    if (borrowed) MetaDataRunner.ReturnEpisodeSlot();
                }
            }

            for (var i = 0; i < workers.Length; i++) workers[i] = WorkerAsync(i != 0);
            var results = await Task.WhenAll(workers).ConfigureAwait(false);
            var combined = ItemUpdateType.None;
            foreach (var result in results) combined |= result;
            return combined;
        }

        private static MetadataRefreshOptions CopyOptions(MetadataRefreshOptions source, DirectoryService directory) {
            return new MetadataRefreshOptions(directory) {
                MetadataRefreshMode = source.MetadataRefreshMode,
                ImageRefreshMode = source.ImageRefreshMode,
                ReplaceAllMetadata = source.ReplaceAllMetadata,
                ReplaceAllImages = source.ReplaceAllImages,
                ReplaceThumbnailImages = source.ReplaceThumbnailImages,
                IsAutomated = source.IsAutomated,
                IsSecondPass = source.IsSecondPass,
                RefreshPaths = source.RefreshPaths,
                SearchResultApplied = source.SearchResultApplied,
                SearchResultItemId = source.SearchResultItemId,
                ForceSave = source.ForceSave,
                EnableRemoteContentProbe = source.EnableRemoteContentProbe,
                OverwriteLocalMetadataProviderIds = source.OverwriteLocalMetadataProviderIds,
                EnableSubtitleDownloading = source.EnableSubtitleDownloading,
                EnableThumbnailImageExtraction = source.EnableThumbnailImageExtraction,
                UpdateMetadataFromRelatedItems = source.UpdateMetadataFromRelatedItems,
                Recursive = source.Recursive
            };
        }

        private sealed class IgnoreProgress : IProgress<double> {
            internal static readonly IgnoreProgress Instance = new();
            public void Report(double value) { }
        }
    }
}
