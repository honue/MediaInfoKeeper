using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Entities.Audio;
using MediaInfoKeeper.Patch;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Library;

namespace MediaInfoKeeper.Services {
    /// <summary>
    ///     元数据刷新 runner，统一去重并限制插件触发的元数据刷新并发。
    /// </summary>
    public static class MetaDataRunner {
        private static readonly object QueueSync = new();

        // 按 Emby RefreshPriority 从 Highest 到 Low 排列，每个条目仅链首参与调度。
        private static readonly LinkedList<RefreshRequest>[] Ready = { new(), new(), new(), new() };

        private static readonly Dictionary<long, RefreshRequest> InFlightRefreshes = new();

        // 只跟踪已派发的顶层请求，递归分集借用的槽位不增加剩余任务数。
        private static readonly HashSet<RefreshRequest> RunningRoots = new();
        private static readonly AsyncLocal<RefreshRequest> Current = new();

        internal static long? CurrentRootId => Current.Value?.InternalId;

        internal static bool IsItemAddedRefresh(long itemId) =>
            Current.Value is { IsItemAdded: true } request && request.InternalId == itemId;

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
                    Total = waitingCount + RunningRoots.Sum(r => r.Remaining),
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

        // 入库刷新可使用 FFmpeg 截图，媒体探测只由入库提取任务负责。
        internal static Task RefreshAddedItemAsync(long internalId, MetadataRefreshOptions options,
            RefreshPriority priority) =>
            QueueRefresh(internalId, options, CancellationToken.None, priority, allowFfProcess: true, isItemAdded: true);

        private static Task QueueRefresh(
            long internalId,
            MetadataRefreshOptions options,
            CancellationToken cancellationToken,
            RefreshPriority priority = RefreshPriority.Normal,
            bool replaceQueued = false,
            bool allowFfProcess = false,
            bool isItemAdded = false) {
            lock (QueueSync) {
                cancellationToken.ThrowIfCancellationRequested();
                if ((uint)priority >= Ready.Length) priority = RefreshPriority.Normal;
                InFlightRefreshes.TryGetValue(internalId, out var head);
                RefreshRequest tail = null;
                for (var current = head; current != null; current = current.Next) {
                    tail = current;
                    // 只有链首可能正在执行。新请求只与等待项合并，仍按同一 ID 串行执行。
                    if (current == head && current.ReadyNode == null) continue;

                    // 即使刷新参数相同，也不能合并探测策略不同的入库和手动请求。
                    if (current.IsItemAdded != isItemAdded) continue;

                    // 可取消的请求不能替其他调用方承担刷新，否则取消会连带丢失工作。
                    var sameToken = current.CancellationToken == cancellationToken;
                    if (!sameToken && current.CancellationToken.CanBeCanceled) continue;

                    var covered = CoversRefresh(current.Options, options);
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
                    IsItemAdded = isItemAdded,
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
                if (!existing.Recursive) return false;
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
                    RunningRoots.Add(request);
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
                    InitializeRemaining(request, item);
                    Current.Value = request;
                    await Plugin.MetaDataService.RefreshMetaDataAsync(item, request.Options, request.CancellationToken,
                            request.AllowFfProcess)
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
                Current.Value = null;
                lock (QueueSync) {
                    activeCount--;
                    RunningRoots.Remove(request);
                    CompleteInsideLock(request, cancellation);
                }
            }
        }

        private static void CompleteInsideLock(RefreshRequest request, OperationCanceledException cancellation) {
            if (request.Next != null) {
                var next = request.Next;
                InFlightRefreshes[request.InternalId] = next;
                next.ReadyNode = Ready[(int)next.Priority].AddLast(next);
            }
            else {
                InFlightRefreshes.Remove(request.InternalId);
            }

            // 先更新队列再通知调用方，避免下一次提交复用已完成的任务。
            if (cancellation != null) request.Completion.TrySetCanceled(cancellation.CancellationToken);
            else request.Completion.TrySetResult(true);

            DispatchInsideLock();
        }

        private static void InitializeRemaining(RefreshRequest request, BaseItem item) {
            if (!request.Options.Recursive || item is not Folder folder ||
                !ParallelEpisodeRefresh.IsReady || !ParallelEpisodeRefresh.Enabled ||
                request.Options.RefreshPaths?.Length > 0) return;

            try {
                var token = request.CancellationToken;
                // 按原生验证范围做 COUNT，不枚举或缓存子项。虚拟专辑通过 AlbumIds 关联音轨。
                var query = new InternalItemsQuery { Recursive = true, ForceOriginalFolders = true, AllowOwnedItems = true };
                if (folder is MusicAlbum) {
                    query.AlbumIds = new[] { folder.InternalId };
                    query.IncludeItemTypes = new[] { nameof(Audio) };
                }
                else {
                    query.AncestorIds = folder.GetIdsForAncestorIdsQuery(null, null, token);
                    if (query.AncestorIds.Length == 0) return;
                }

                var count = Plugin.Instance.ItemRepository.GetCount(query, token);
                // 整库只计物理目录下的内容，直接刷新剧、季等文件夹时也计入其自身。
                if (folder is CollectionFolder) request.LibraryRoots = query.AncestorIds;
                else count++;
                lock (QueueSync) request.Remaining = Math.Max(1, count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                Plugin.SharedLogger?.Warn("统计刷新条目失败 id={0}，按单个任务显示：{1}", item.InternalId, ex.Message);
            }
        }

        // 最后一项保留到整个请求收尾，取消或失败后由 RunningRoots 统一移除。
        internal static Task<ItemUpdateType> TrackRecursiveItem(long id, Task<ItemUpdateType> task) {
            var request = Current.Value;
            if (request == null || Volatile.Read(ref request.Remaining) <= 1 ||
                Array.IndexOf(request.LibraryRoots, id) >= 0) return task;

            // 叶子节点通常同步完成，直接复用原任务。
            if (!task.IsCompleted) return AwaitCompletionAsync(request, task);
            DecrementRemaining(request);
            return task;
        }

        private static async Task<ItemUpdateType> AwaitCompletionAsync(RefreshRequest request, Task<ItemUpdateType> task) {
            try {
                return await task.ConfigureAwait(false);
            }
            finally {
                DecrementRemaining(request);
            }
        }

        private static void DecrementRemaining(RefreshRequest request) {
            lock (QueueSync) {
                if (request.Remaining > 1) request.Remaining--;
            }
        }

        // 只给 runner 持有的递归任务借出空闲槽位。父任务自己执行一路，永不等待空闲槽。
        internal static bool TryBorrowEpisodeSlots(MetadataRefreshOptions options, int count, out int extra) {
            extra = 0;
            var parent = Current.Value;
            if (parent == null || !ReferenceEquals(parent.Options.DirectoryService, options.DirectoryService)) return false;
            lock (QueueSync) {
                if (maxConcurrentCount <= 1 || !InFlightRefreshes.TryGetValue(parent.InternalId, out var active) ||
                    active != parent) return false;
                extra = Math.Clamp(maxConcurrentCount - activeCount, 0, count - 1);
                activeCount += extra;
                return true;
            }
        }

        internal static void ReturnEpisodeSlot() {
            lock (QueueSync) {
                activeCount--;
                DispatchInsideLock();
            }
        }

        // 原生单集递归必须执行（含新增事件和更新结果）。只等待已启动的同 ID 任务，
        // 不等待排队任务，否则所有槽位都被父任务占用时无法继续。
        internal static async Task<ItemUpdateType> RunEpisodeAsync(
            Episode episode, MetadataRefreshOptions options, CancellationToken token, Func<Task<ItemUpdateType>> run) {
            var id = episode.InternalId;
            var request = new RefreshRequest {
                InternalId = id, Options = options, CancellationToken = token,
                AllowFfProcess = Current.Value.AllowFfProcess
            };
            while (true) {
                token.ThrowIfCancellationRequested();
                Task running;
                lock (QueueSync) {
                    InFlightRefreshes.TryGetValue(id, out var head);
                    if (head == null || head.ReadyNode != null) {
                        if (head != null) {
                            head.ReadyNode.List.Remove(head.ReadyNode);
                            head.ReadyNode = null;
                            // 被递归覆盖的等待项沿用原来的完成通知，否则保留在链首之后。
                            if (!head.IsItemAdded && head.CancellationToken == token &&
                                (!head.AllowFfProcess || request.AllowFfProcess) &&
                                head.Options.SearchResult == null && CoversRefresh(options, head.Options)) {
                                waitingCount--;
                                head.Options = options;
                                head.AllowFfProcess = request.AllowFfProcess;
                                request = head;
                            }
                            else request.Next = head;
                        }
                        InFlightRefreshes[id] = request;
                        break;
                    }
                    running = head.Completion.Task;
                }
                try {
                    await running.WaitAsync(token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) {
                    // 其他调用方取消不影响本次递归。
                }
            }

            OperationCanceledException cancellation = null;
            try {
                return await run().ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) {
                cancellation = ex;
                throw;
            }
            finally {
                lock (QueueSync) CompleteInsideLock(request, cancellation);
            }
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
            public int Total { get; init; }
        }

        private sealed class RefreshRequest {
            public int Remaining = 1;
            public long[] LibraryRoots = Array.Empty<long>();

            public long InternalId { get; set; }

            public MetadataRefreshOptions Options { get; set; }

            public RefreshPriority Priority { get; set; }

            public CancellationToken CancellationToken { get; init; }

            public bool AllowFfProcess { get; set; }

            public bool IsItemAdded { get; init; }

            public TaskCompletionSource<bool> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public RefreshRequest Next { get; set; }

            public LinkedListNode<RefreshRequest> ReadyNode { get; set; }
        }
    }
}
