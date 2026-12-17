using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Logging;
using MediaInfoKeeper.Options;
using MediaInfoKeeper.Store;

namespace MediaInfoKeeper.Patch {
    /// <summary>
    ///     在删除媒体项成功后，独立清理分集 JSON 和本地挂载文件。
    /// </summary>
    public static class DeepDelete {
        private static Harmony harmony;
        private static ILogger logger;
        private static bool deepDeleteEnabled;
        private static bool deleteJsonEnabled;
        private static bool isPatched;
        private static MethodInfo deleteItem4Args;

        public static bool IsReady => harmony != null && (!(deepDeleteEnabled || deleteJsonEnabled) || isPatched);

        public static void Initialize(ILogger pluginLogger, PluginConfiguration options) {
            if (harmony != null) {
                Configure(options);
                return;
            }

            logger = pluginLogger;

            try {
                var implAssembly = Assembly.Load("Emby.Server.Implementations");
                var libraryManagerType = implAssembly?.GetType("Emby.Server.Implementations.Library.LibraryManager");
                if (libraryManagerType == null) {
                    PatchLog.InitFailed(logger, nameof(DeepDelete), "LibraryManager 类型缺失");
                    return;
                }

                var version = implAssembly?.GetName().Version;

                deleteItem4Args = PatchMethodResolver.Resolve(
                    libraryManagerType,
                    version,
                    new MethodSignatureProfile {
                        Name = "librarymanager-deleteitem-4args-exact",
                        MethodName = "DeleteItem",
                        BindingFlags = BindingFlags.Public | BindingFlags.Instance,
                        IsStatic = false,
                        ParameterTypes = new[]
                            { typeof(BaseItem), typeof(DeleteOptions), typeof(BaseItem), typeof(bool) },
                        ReturnType = typeof(void)
                    },
                    logger,
                    "DeepDelete.DeleteItem(4)");

                if (deleteItem4Args == null) {
                    PatchLog.InitFailed(logger, nameof(DeepDelete), "DeleteItem(4) 目标方法缺失");
                    return;
                }

                harmony = new Harmony("mediainfokeeper.deepdelete");

                Configure(options);
            }
            catch (Exception e) {
                logger?.Error("DeepDelete 初始化失败。");
                logger?.Error(e.Message);
                logger?.Error(e.ToString());
                harmony = null;
            }
        }

        public static void Configure(PluginConfiguration options) {
            var enabled = options.MainPage.PlugginEnabled;
            deepDeleteEnabled = enabled && options.Enhance.EnableDeepDelete;
            deleteJsonEnabled = enabled && options.MediaInfo?.DeleteMediaInfoJsonOnRemove == true;

            if (harmony == null) return;

            if (deepDeleteEnabled || deleteJsonEnabled)
                Patch();
            else
                Unpatch();
        }

        private static void Patch() {
            if (isPatched || harmony == null) return;

            if (deleteItem4Args != null)
                harmony.Patch(
                    deleteItem4Args,
                    new HarmonyMethod(typeof(DeepDelete), nameof(DeleteItem4Prefix)),
                    finalizer: new HarmonyMethod(typeof(DeepDelete), nameof(DeleteItemFinalizer)));

            isPatched = true;
        }

        private static void Unpatch() {
            if (!isPatched || harmony == null) return;

            if (deleteItem4Args != null) {
                harmony.Unpatch(deleteItem4Args, HarmonyPatchType.Prefix, harmony.Id);
                harmony.Unpatch(deleteItem4Args, HarmonyPatchType.Finalizer, harmony.Id);
            }

            isPatched = false;
        }

        [HarmonyPrefix]
        private static bool DeleteItem4Prefix(ILibraryManager __instance, BaseItem item, DeleteOptions options,
            BaseItem parent, bool notifyParentItem, out DeepDeleteState __state) {
            __state = null;
            if (deleteJsonEnabled && item is Series or Season)
                __state = new DeepDeleteState { JsonPaths = CollectEpisodeJsonPaths((Folder)item) };

            if (deepDeleteEnabled) {
                __state ??= new DeepDeleteState();
                __state.MountPaths = PrepareMountPaths(__instance, item, options);
            }
            return true;
        }

        [HarmonyFinalizer]
        private static void DeleteItemFinalizer(Exception __exception, DeepDeleteState __state, bool __runOriginal) {
            if (__state == null || !__runOriginal) return;
            if (__exception != null) {
                logger?.Warn("DeepDelete - DeleteItem 发生异常，跳过删除清理。");
                logger?.Warn(__exception.ToString());
                return;
            }

            if (deleteJsonEnabled && __state.JsonPaths != null) {
                foreach (var path in __state.JsonPaths)
                    MediaInfoDocument.DeleteMediaInfoJson(path, "DeleteItem");
            }

            if (__state.MountPaths == null || __state.MountPaths.Count == 0) return;

            if (Plugin.LibraryService == null) {
                logger?.Warn("DeepDelete - LibraryService 不可用，跳过深度删除。");
                return;
            }

            Task.Run(() => {
                if (Plugin.LibraryManager?.IsScanRunning == true) {
                    logger?.Warn("DeepDelete - 库扫描运行中，跳过本地深度删除。");
                    return;
                }

                var allCount = __state.MountPaths.Count;
                var localMountPaths = new HashSet<string>(__state.MountPaths
                    .Where(kv => kv.Value)
                    .Select(kv => kv.Key), StringComparer.OrdinalIgnoreCase);
                var remoteCount = allCount - localMountPaths.Count;

                logger?.Debug("DeepDelete - 挂载路径统计: total={0}, local={1}, remote={2}",
                    allCount, localMountPaths.Count, remoteCount);

                if (localMountPaths.Count > 0) {
                    logger?.Debug("DeepDelete - 开始执行本地深度删除。");
                    Plugin.LibraryService.ExecuteDeepDelete(localMountPaths);
                }
                else {
                    logger?.Debug("DeepDelete - 仅检测到远程路径，跳过本地深度删除。");
                }
            }).ConfigureAwait(false);
        }

        // Emby 删除整剧或整季后只通知父项，必须在删除前保存分集路径。
        private static HashSet<string> CollectEpisodeJsonPaths(Folder folder) {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            try {
                var root = Plugin.Instance.Options.MediaInfo.MediaInfoJsonRootFolder;
                var episodes = folder.GetItemList(new InternalItemsQuery {
                    Recursive = true,
                    // 避免按剧集标识跨目录聚合其他版本。
                    ForceOriginalFolders = true,
                    GroupByPresentationUniqueKey = false,
                    IncludeItemTypes = new[] { nameof(Episode) }
                });
                foreach (var episode in episodes.OfType<Episode>()) {
                    if (string.IsNullOrWhiteSpace(episode.Path)) continue;
                    try {
                        paths.Add(MediaInfoDocument.GetMediaInfoJsonPath(episode, root));
                    }
                    catch (Exception ex) {
                        logger?.Warn("无法获取分集 JSON 路径: {0}, {1}", episode.Path, ex.Message);
                    }
                }
            }
            catch (Exception ex) {
                logger?.Warn("查询待删除分集失败: {0}, {1}", folder.Path, ex.Message);
            }
            return paths;
        }

        private static Dictionary<string, bool> PrepareMountPaths(ILibraryManager libraryManager, BaseItem item,
            DeleteOptions options) {
            if (options == null || item == null || Plugin.LibraryService == null) return null;

            if (libraryManager?.IsScanRunning == true) {
                logger?.Warn("DeepDelete - 库扫描运行中，跳过深度删除准备。Item={0}", item.Name);
                return null;
            }

            if (!options.DeleteFileLocation) {
                logger?.Debug("DeepDelete - DeleteFileLocation=false，跳过深度删除准备。Item={0}", item.Name);
                return null;
            }

            try {
                var collectionFolders = options.CollectionFolders ?? libraryManager.GetCollectionFolders(item);
                var scope = item.GetDeletePaths(true, collectionFolders).Select(i => i.FullName).ToArray();
                var mountPaths = Plugin.LibraryService.PrepareDeepDelete(item, scope);
                var localCount = mountPaths.Count(kv => kv.Value);
                var remoteCount = mountPaths.Count - localCount;

                logger?.Debug("DeepDelete - 准备完成。Item={0}, scope={1}, mountPaths={2}, local={3}, remote={4}",
                    item.Name, scope.Length, mountPaths.Count, localCount, remoteCount);

                return mountPaths;
            }
            catch (Exception ex) {
                logger?.Error("DeepDelete - PrepareDeepDelete 失败: {0}", ex.Message);
                logger?.Debug(ex.StackTrace);
                return null;
            }
        }

        private sealed class DeepDeleteState {
            public HashSet<string> JsonPaths { get; set; }
            public Dictionary<string, bool> MountPaths { get; set; }
        }
    }
}
