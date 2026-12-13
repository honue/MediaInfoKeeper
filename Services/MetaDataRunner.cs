using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;

namespace MediaInfoKeeper.Services {
    /// <summary>
    ///     元数据刷新 runner，统一去重并限制插件触发的元数据刷新并发。
    /// </summary>
    public static class MetaDataRunner {
        private static readonly object QueueSync = new();

        // 按 Emby RefreshPriority 从 Highest 到 Low 排列，每个条目仅链首参与调度。
        private static readonly LinkedList<RefreshRequest>[] Ready = { new(), new(), new(), new() };

        private static readonly Dictionary<long, RefreshRequest> InFlightRefreshes = new();

        private static int maxConcurrentCount = 3;
        private static int activeCount;
        private static int waitingCount;

        /// <summary>
        ///     更新元数据 runner 的运行配置，避免执行热路径反复读取插件配置。
        /// </summary>
        /// <param name="maxConcurrent">最大并发数。</param>
        public static void Configure(int maxConcurrent) {
            lock (QueueSync) {
                maxConcurrentCount = Math.Max(1, maxConcurrent);
                DispatchInsideLock();
            }
        }

        /// <summary>
        ///     获取元数据刷新 runner 的实时队列状态。
        /// </summary>
        public static QueueStats GetQueueStats() {
            lock (QueueSync) {
                return new QueueStats {
                    Waiting = waitingCount,
                    Running = activeCount,
                    MaxConcurrent = maxConcurrentCount
                };
            }
        }

        /// <summary>
        ///     使用指定刷新选项刷新单个条目的元数据，并受插件元数据并发设置限制。
        /// </summary>
        /// <param name="internalId">Emby 条目内部 ID。</param>
        /// <param name="options">Emby 原始刷新选项。</param>
        /// <param name="cancellationToken">取消标记。</param>
        public static async Task RefreshMetaDataAsync(
            long internalId,
            MetadataRefreshOptions options,
            CancellationToken cancellationToken = default,
            RefreshPriority priority = RefreshPriority.Normal,
            bool replaceQueued = false,
            bool allowFfProcess = false) {
            if (internalId <= 0 || options == null) return;

            var refreshTask = QueueRefresh(internalId, options, cancellationToken, priority, replaceQueued,
                allowFfProcess);
            await refreshTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        ///     使用插件默认的入库元数据刷新选项刷新单个条目。
        /// </summary>
        /// <param name="internalId">Emby 条目内部 ID。</param>
        /// <param name="cancellationToken">取消标记。</param>
        public static async Task RefreshMetaDataAsync(
            long internalId,
            CancellationToken cancellationToken = default,
            RefreshPriority priority = RefreshPriority.Normal,
            bool allowFfProcess = false) {
            var options = new MetadataRefreshOptions(new DirectoryService(Plugin.SharedLogger, Plugin.FileSystem)) {
                EnableRemoteContentProbe = false,
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllMetadata = true,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllImages = true,
                EnableThumbnailImageExtraction = Plugin.Instance?.Options?.MainPage?.PlugginEnabled ?? true,
                EnableSubtitleDownloading = false
            };
            await RefreshMetaDataAsync(internalId, options, cancellationToken, priority, allowFfProcess: allowFfProcess)
                .ConfigureAwait(false);
        }

        private static Task QueueRefresh(
            long internalId,
            MetadataRefreshOptions options,
            CancellationToken cancellationToken,
            RefreshPriority priority = RefreshPriority.Normal,
            bool replaceQueued = false,
            bool allowFfProcess = false) {
            lock (QueueSync) {
                cancellationToken.ThrowIfCancellationRequested();
                if ((uint)priority >= Ready.Length) priority = RefreshPriority.Normal;
                InFlightRefreshes.TryGetValue(internalId, out var head);
                RefreshRequest tail = null;
                for (var current = head; current != null; current = current.Next) {
                    tail = current;
                    // 可取消的请求不能替其他调用方承担刷新，否则取消会连带丢失工作。
                    var sameToken = current.CancellationToken == cancellationToken;
                    if (!sameToken && current.CancellationToken.CanBeCanceled) continue;

                    var covered = CoversRefresh(current.Options, options);
                    if (current == head && current.ReadyNode == null) {
                        if (covered && (!allowFfProcess || current.AllowFfProcess)) return current.Completion.Task;
                        continue;
                    }

                    // 选项各有侧重时分别执行，避免把单条目的替换操作扩大到递归子项。
                    var canReplace = sameToken && CoversRefresh(options, current.Options);
                    if (!covered && !canReplace) continue;

                    current.AllowFfProcess |= allowFfProcess;
                    if (canReplace && (!covered || replaceQueued || priority < current.Priority)) {
                        current.Options = options;
                    }

                    if (priority < current.Priority) {
                        current.Priority = priority;
                        if (current.ReadyNode != null) {
                            current.ReadyNode.List.Remove(current.ReadyNode);
                            Ready[(int)priority].AddLast(current.ReadyNode);
                        }
                    }

                    return current.Completion.Task;
                }

                var request = new RefreshRequest {
                    InternalId = internalId,
                    Options = options,
                    Priority = priority,
                    CancellationToken = cancellationToken,
                    AllowFfProcess = allowFfProcess
                };

                waitingCount++;
                if (tail != null) tail.Next = request;
                else {
                    InFlightRefreshes.Add(internalId, request);
                    request.ReadyNode = Ready[(int)priority].AddLast(request);
                    DispatchInsideLock();
                }

                return request.Completion.Task;
            }
        }

        private static bool CoversRefresh(MetadataRefreshOptions existing, MetadataRefreshOptions requested) {
            if (requested.Recursive) {
                // Default 递归由 Emby 校验子项，完整递归由插件展开，两种路径不能互相替代。
                if (!existing.Recursive || ShouldExpandRecursive(existing) != ShouldExpandRecursive(requested))
                    return false;
                if (existing.RefreshPaths?.Length > 0 &&
                    (requested.RefreshPaths == null || !existing.RefreshPaths.SequenceEqual(requested.RefreshPaths)))
                    return false;
            }

            return existing.MetadataRefreshMode >= requested.MetadataRefreshMode &&
                   existing.ImageRefreshMode >= requested.ImageRefreshMode &&
                   (existing.ReplaceAllMetadata || !requested.ReplaceAllMetadata) &&
                   (existing.ReplaceAllImages || !requested.ReplaceAllImages) &&
                   (existing.ReplaceThumbnailImages || !requested.ReplaceThumbnailImages);
        }

        private static void DispatchInsideLock() {
            foreach (var queue in Ready) {
                while (queue.First != null) {
                    if (activeCount >= maxConcurrentCount) return;
                    var request = queue.First.Value;
                    queue.RemoveFirst();
                    request.ReadyNode = null;
                    waitingCount--;
                    activeCount++;
                    _ = Task.Run(() => ProcessRefreshAsync(request));
                }
            }
        }

        private static async Task ProcessRefreshAsync(RefreshRequest request) {
            BaseItem item = null;
            OperationCanceledException cancellation = null;
            try {
                request.CancellationToken.ThrowIfCancellationRequested();

                item = Plugin.LibraryManager?.GetItemById(request.InternalId);
                if (item != null) {
                    if (ShouldExpandRecursive(request.Options) && item is Folder folder)
                        await RefreshRecursiveFolderAsync(folder, request)
                            .ConfigureAwait(false);
                    else
                        await RefreshItemAsync(item, request.Options, request.CancellationToken, request.AllowFfProcess)
                            .ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException ex) {
                cancellation = ex;
            }
            catch (Exception ex) {
                var displayName = item?.FileName ?? item?.Path ?? item?.Name ?? request.InternalId.ToString();
                Plugin.SharedLogger?.Error($"元数据刷新失败 item={displayName}");
                Plugin.SharedLogger?.Error(ex.Message);
                Plugin.SharedLogger?.Debug(ex.StackTrace);
            }
            finally {
                lock (QueueSync) {
                    activeCount--;
                    if (request.Next != null) {
                        var next = request.Next;
                        next.ValidateAssociationAfterRefresh |= request.ValidateAssociationAfterRefresh;
                        InFlightRefreshes[request.InternalId] = next;
                        next.ReadyNode = Ready[(int)next.Priority].AddLast(next);
                    }
                    else {
                        InFlightRefreshes.Remove(request.InternalId);
                    }

                    // 先更新队列再通知调用方，避免下一次提交复用已完成的任务。
                    if (cancellation != null) request.Completion.TrySetCanceled(cancellation.CancellationToken);
                    else request.Completion.TrySetResult(true);

                    if (request.Next == null && request.ValidateAssociationAfterRefresh)
                        QueueAssociationValidation(request.InternalId);
                    else DispatchInsideLock();
                }
            }
        }

        private static async Task RefreshItemAsync(
            BaseItem item,
            MetadataRefreshOptions options,
            CancellationToken cancellationToken,
            bool allowFfProcess) {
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
            await Plugin.MetaDataService
                .RefreshMetaDataAsync(item, options, cancellationToken, allowFfProcess)
                .ConfigureAwait(false);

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
                        QueueAssociationValidation(child.InternalId);
            }
        }

        private static void QueueAssociationValidation(long itemId) {
            lock (QueueSync) {
                if (InFlightRefreshes.TryGetValue(itemId, out var existing)) {
                    // 不能被普通去重吞掉：当前刷新可能已使用旧剧标识，结束后必须再校验一次。
                    existing.ValidateAssociationAfterRefresh = true;
                    return;
                }

                var options = new MetadataRefreshOptions(new DirectoryService(Plugin.SharedLogger, Plugin.FileSystem)) {
                    MetadataRefreshMode = MetadataRefreshMode.ValidationOnly,
                    ImageRefreshMode = MetadataRefreshMode.ValidationOnly,
                    EnableRemoteContentProbe = false,
                    EnableThumbnailImageExtraction = false,
                    EnableSubtitleDownloading = false,
                    Recursive = false
                };
                // 只提交，不在父任务中等待，保持并发数为 1 时也能继续执行。
                _ = QueueRefresh(itemId, options, CancellationToken.None, RefreshPriority.Highest);
            }
        }

        private static async Task RefreshRecursiveFolderAsync(Folder folder, RefreshRequest request) {
            var parentOptions = new MetadataRefreshOptions(request.Options) {
                Recursive = false
            };
            await RefreshItemAsync(folder, parentOptions, request.CancellationToken, request.AllowFfProcess)
                .ConfigureAwait(false);

            foreach (var child in folder.GetRecursiveChildren()) {
                if (child == null ||
                    child.InternalId == folder.InternalId ||
                    !request.Options.RefreshItem(child))
                    continue;

                var childOptions = new MetadataRefreshOptions(request.Options) {
                    Recursive = false
                };
                _ = QueueRefresh(
                    child.InternalId,
                    childOptions,
                    CancellationToken.None,
                    request.Priority,
                    allowFfProcess: request.AllowFfProcess);
            }
        }

        private static bool ShouldExpandRecursive(MetadataRefreshOptions options) {
            return options.Recursive &&
                   (options.MetadataRefreshMode == MetadataRefreshMode.FullRefresh ||
                    options.ImageRefreshMode == MetadataRefreshMode.FullRefresh ||
                    options.ReplaceAllMetadata || options.ReplaceAllImages || options.ReplaceThumbnailImages);
        }

        /// <summary>
        ///     runner 当前队列状态，用于插件设置页展示。
        /// </summary>
        public sealed class QueueStats {
            /// <summary>已进入 runner 但尚未获取并发槽的任务数。</summary>
            public int Waiting { get; set; }

            /// <summary>已获取并发槽并正在执行的任务数。</summary>
            public int Running { get; set; }

            /// <summary>当前配置允许的最大并发数。</summary>
            public int MaxConcurrent { get; set; }

            /// <summary>尚未完成的任务总数。</summary>
            public int Total => Waiting + Running;
        }

        private sealed class RefreshRequest {
            public long InternalId { get; set; }

            public MetadataRefreshOptions Options { get; set; }

            public RefreshPriority Priority { get; set; }

            public CancellationToken CancellationToken { get; init; }

            public bool AllowFfProcess { get; set; }

            public TaskCompletionSource<bool> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public RefreshRequest Next { get; set; }

            public LinkedListNode<RefreshRequest> ReadyNode { get; set; }

            public bool ValidateAssociationAfterRefresh { get; set; }
        }
    }
}
