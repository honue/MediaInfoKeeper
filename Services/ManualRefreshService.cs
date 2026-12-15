using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Providers;

namespace MediaInfoKeeper.Services {
    /// <summary>处理手动刷新、文件监控等 Emby QueueRefresh 请求，保留原始参数和优先级。</summary>
    internal static class ManualRefreshService {
        internal static void QueueRefresh(long id, MetadataRefreshOptions options, RefreshPriority priority,
            bool dequeueIfAlreadyQueued, bool allowFfProcess) {
            // 仅分流符合媒体信息提取特征的音视频，其他 ValidationOnly 请求仍交给元数据队列。
            if (IsMediaInfoRefreshOptions(options) && Plugin.LibraryManager?.GetItemById(id) is Video or Audio) {
                _ = MediaInfoRunner.ExtractMediaInfoAsync(id, "Emby刷新队列",
                    priority: priority, replaceQueued: dequeueIfAlreadyQueued);
                return;
            }

            _ = MetaDataRunner.RefreshMetaDataAsync(id, options, priority: priority,
                replaceQueued: dequeueIfAlreadyQueued, allowFfProcess: allowFfProcess);
        }

        private static bool IsMediaInfoRefreshOptions(MetadataRefreshOptions options) {
            return options != null &&
                   options.EnableRemoteContentProbe &&
                   options.MetadataRefreshMode == MetadataRefreshMode.ValidationOnly &&
                   !options.ReplaceAllMetadata &&
                   options.ImageRefreshMode == MetadataRefreshMode.ValidationOnly &&
                   !options.ReplaceAllImages &&
                   !options.EnableThumbnailImageExtraction &&
                   !options.EnableSubtitleDownloading;
        }
    }
}
