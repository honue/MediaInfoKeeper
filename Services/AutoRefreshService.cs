using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaInfoKeeper.Store;

namespace MediaInfoKeeper.Services {
    /// <summary>处理 ItemAdded，按媒体库配置准备媒体信息、提交单项刷新并执行入库后处理。</summary>
    internal sealed class AutoRefreshService {
        // 在 ItemAdded 返回前登记，避免线程池调度颠倒 Emby 的父子事件顺序。
        private readonly Dictionary<long, Task> pendingParents = new();
        private readonly Plugin plugin;
        private readonly SemaphoreSlim itemAddedSemaphore;

        internal AutoRefreshService(Plugin plugin, int maxConcurrent) {
            this.plugin = plugin;
            itemAddedSemaphore = new SemaphoreSlim(maxConcurrent, maxConcurrent);
        }

        /// <summary>处理新入库条目，按配置执行持久化或恢复。</summary>
        internal void OnItemAdded(object sender, ItemChangeEventArgs e) {
            var item = e?.Item;
            if (item == null || item.InternalId <= 0) return;

            if (item is not (Season or Series or Episode)) {
                _ = Task.Run(() => ProcessAddedItemAsync(item, Task.CompletedTask, false));
                return;
            }

            var parent = item is Season or Episode ? e.Parent : null;
            var parentId = parent?.InternalId > 0 ? parent.InternalId : item.ParentId;
            var seriesId = item.SeriesId;
            if (seriesId == 0 && parent is Season season)
                seriesId = season.SeriesId > 0 ? season.SeriesId : season.ParentId;

            lock (pendingParents) {
                var tracked = item is Series or Season;
                if (tracked && pendingParents.ContainsKey(item.InternalId)) return;

                // 只捕获已登记的物理父级。展示标识可能在父剧识别后改变。
                var dependency = Task.CompletedTask;
                if (item is Season or Episode) {
                    dependency = pendingParents.GetValueOrDefault(parentId, Task.CompletedTask);
                    if (seriesId > 0 && seriesId != parentId && pendingParents.TryGetValue(seriesId, out var series))
                        dependency = Task.WhenAll(dependency, series);
                }

                var task = Task.Run(() => ProcessAddedItemAsync(item, dependency, tracked));
                if (tracked) pendingParents.Add(item.InternalId, task);
            }
        }

        private async Task ProcessAddedItemAsync(BaseItem item, Task dependency, bool tracked) {
            var itemId = item.InternalId;
            try {
                bool refreshMetadata, scanIntro, scanFavoriteIntro, generateThumbnails;
                await itemAddedSemaphore.WaitAsync().ConfigureAwait(false);
                try {
                    if (!plugin.PlugginEnabled) return;

                    var pluginOptions = plugin.OptionsStore.GetOptions();
                    var itemAddedOptions = pluginOptions?.MainPage?.ItemAddedTaskEditor;
                    var libraryScopeKeys = Plugin.LibraryService.GetItemLibraryScopeKeys(item);
                    var extractMediaInfo = Plugin.LibraryService.IsLibraryScopeMatch(
                        libraryScopeKeys,
                        itemAddedOptions?.ItemAddedMediaInfoLibraries);
                    refreshMetadata = Plugin.LibraryService.IsLibraryScopeMatch(
                        libraryScopeKeys,
                        itemAddedOptions?.ItemAddedRefreshMetadataLibraries);
                    generateThumbnails = item is Video && Plugin.LibraryService.IsLibraryScopeMatch(
                        libraryScopeKeys,
                        itemAddedOptions?.ItemAddedThumbnailLibraries);
                    scanIntro = item is Episode && Plugin.LibraryService.IsLibraryScopeMatch(
                        libraryScopeKeys,
                        itemAddedOptions?.ItemAddedIntroScanLibraries);

                    scanFavoriteIntro = pluginOptions?.IntroSkip?.ScanIntroOnFavorite == true && !scanIntro;
                    if (item is Video or Audio) {
                        var name = item.FileName ?? item.Path;
                        plugin.Logger.Info($"新入库事件 {name}");
                        await PrepareMediaInfoAsync(item, itemId, name, extractMediaInfo).ConfigureAwait(false);
                    }
                    else if (item is not Folder) return;
                }
                finally {
                    itemAddedSemaphore.Release();
                }

                // 等待期间既不持有媒体信息信号量，也不占用元数据队列槽位。
                if (refreshMetadata) {
                    await dependency.ConfigureAwait(false);
                    await RefreshAddedItemAsync(item).ConfigureAwait(false);
                }

                if (item is Episode episode) {
                    if (episode.ExtraType == null)
                        NotifyFavorites(episode, scanFavoriteIntro);
                    if (scanIntro)
                        _ = IntroScanRunner.ScanEpisodeAsync(episode, "入库片头扫描", priority: RefreshPriority.High);
                }

                // 刷新或提取可能更新了条目，使用最新的视频信息提交后台任务。
                if (generateThumbnails && plugin.PlugginEnabled &&
                    Plugin.LibraryManager.GetItemById(itemId) is Video video && video.SupportsThumbnails) {
                    var result = ThumbnailService.Submit(new List<Video> { video }, ThumbnailService.Trigger.ItemAdded);
                    if (result.Queued == 0 && result.Failed == 0)
                        plugin.Logger.Debug($"入库缩略图无需生成或已排队，跳过 {video.FileName}");
                }
            }
            catch (Exception ex) {
                plugin.Logger.Error($"入库处理失败 itemId={itemId} {ex.Message}");
                plugin.Logger.Debug(ex.StackTrace);
            }
            finally {
                if (tracked) {
                    lock (pendingParents) pendingParents.Remove(itemId);
                }
            }
        }

        private void NotifyFavorites(Episode episode, bool scanFavoriteIntro) {
            var series = Plugin.LibraryService.GetSeries(episode.SeriesId);
            if (series == null) {
                plugin.Logger.Info($"收藏入库通知跳过: 未找到所属剧集，episodeId={episode.InternalId}");
                return;
            }

            var users = Plugin.LibraryService.GetFavoriteUsersBySeriesId(series.InternalId);
            if (users.Count == 0) {
                plugin.Logger.Debug($"收藏入库通知跳过: 剧集={series.Name}，无收藏用户");
                return;
            }

            if (scanFavoriteIntro)
                _ = IntroScanRunner.ScanEpisodeAsync(episode, "收藏入库", priority: RefreshPriority.High);

            plugin.Logger.Info($"收藏入库事件: 剧集={series.Name} {episode.Name}, 收藏用户={string.Join(", ", users)}");
            var sentCount = Plugin.NotificationApi.LibraryNewSendNotification(series, episode, users);
            if (sentCount > 0)
                plugin.Logger.Info($"已发送入库通知: 剧集={series.Name} {episode.Name}, 通知用户数={sentCount}");
        }

        private static Task RefreshAddedItemAsync(BaseItem item) {
            var options = new MetadataRefreshOptions(new DirectoryService(Plugin.SharedLogger, Plugin.FileSystem)) {
                EnableRemoteContentProbe = false,
                MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllMetadata = true,
                ImageRefreshMode = MetadataRefreshMode.FullRefresh,
                ReplaceAllImages = true,
                // 入库预览图只由自动化选项提交，避免元数据刷新按 Emby 媒体库设置另行抽帧。
                EnableThumbnailImageExtraction = false,
                EnableSubtitleDownloading = false
            };
            // 父剧识别后先更新季关联，避免季排在整批待识别的剧和分集后面。
            var priority = item is Series or Episode ? RefreshPriority.High : RefreshPriority.Highest;
            return MetaDataRunner.RefreshMetaDataAsync(item.InternalId, options,
                priority: priority, allowFfProcess: true);
        }

        private async Task PrepareMediaInfoAsync(BaseItem item, long itemId, string itemDisplayName, bool extractMediaInfo) {
            // 判断当前条目是否已有 MediaInfo。
            var hasMediaInfo = Plugin.MediaInfoService.HasMediaInfo(item);
            if (!hasMediaInfo) {
                // 优先尝试从 JSON 恢复，减少首次提取耗时。
                plugin.Logger.Debug("尝试从 JSON 恢复 MediaInfo");
                var restoreResult = Plugin.MediaSourceInfoStore.ApplyToItem(item);
                var shouldRefreshAfterRestore =
                    restoreResult == MediaInfoDocument.MediaInfoRestoreResult.Failed;

                // 如果不存在Json文件，则使用ffprobe 提取一次
                if (shouldRefreshAfterRestore) {
                    if (!extractMediaInfo)
                        plugin.Logger.Info($"已关闭入库提取媒体信息，跳过提取 item={item.FileName ?? item.Path}");
                    else
                        try {
                            // 恢复失败时先触发媒体信息提取，再写入 JSON。
                            var extracted = await MediaInfoRunner.ExtractMediaInfoAsync(itemId, "入库媒体信息",
                                    cancellationToken: CancellationToken.None,
                                    priority: RefreshPriority.Highest)
                                .ConfigureAwait(false);
                            if (!extracted) plugin.Logger.Info($"入库媒体信息: 提取失败 item={itemDisplayName}");
                        }
                        catch (Exception extractEx) {
                            plugin.Logger.Error($"入库媒体信息: 提取异常 item={itemDisplayName}");
                            plugin.Logger.Error(extractEx.Message);
                            plugin.Logger.Debug(extractEx.StackTrace);
                        }
                }
                // 使用Json媒体信息数据，恢复成功后触发当前条目刷新。
                else if (restoreResult == MediaInfoDocument.MediaInfoRestoreResult.Restored) {
                    var itemPath = item.Path ?? item.ContainingFolderPath ?? item.InternalId.ToString();
                    plugin.Logger.Info($"入库媒体信息: JSON 恢复成功 item={itemPath}");

                    if (item is Video) Plugin.ChaptersStore.ApplyToItem(item);

                    if (item is Audio) Plugin.EmbeddedInfoStore.ApplyToItem(item);
                }
            }

            // 只等待当前条目的媒体信息任务完成。
            await MediaInfoRunner.WaitForItemFinishAsync(itemId, CancellationToken.None)
                .ConfigureAwait(false);
        }
    }
}
