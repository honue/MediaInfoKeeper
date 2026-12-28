using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;

namespace MediaInfoKeeper.Services {
    /// <summary>仅执行原生媒体探测，不触发元数据刷新或文件变化检测。</summary>
    internal static class FFProbeProviderService {
        internal static Task<bool> ExtractAsync(IMetadataProvider provider, BaseItem item,
            CustomMetadataProviderOptions options, CancellationToken token) {
            return item switch {
                Movie movie => FetchAsync(provider, movie, options, token),
                Episode episode => FetchAsync(provider, episode, options, token),
                MusicVideo music => FetchAsync(provider, music, options, token),
                Trailer trailer => FetchAsync(provider, trailer, options, token),
                Video video => FetchAsync(provider, video, options, token),
                Audio audio => FetchAsync(provider, audio, options, token),
                _ => throw new NotSupportedException(item.GetType().FullName)
            };
        }

        private static async Task<bool> FetchAsync<T>(IMetadataProvider provider, T item,
            CustomMetadataProviderOptions options, CancellationToken token) where T : BaseItem {
            // FFProbeProvider 的四参数 FetchAsync 在 Emby 中未实现。
            if (provider is not ICustomMetadataProviderWithOptions<T> probe)
                throw new NotSupportedException($"FFProbeProvider 未实现 {typeof(T).Name} 的带选项提取接口");

            token.ThrowIfCancellationRequested();
            var result = new MetadataResult<T> { Item = item };
            var previousStreams = BaseItem.MediaSourceManager.GetMediaStreams(item.InternalId);
            var previous = (item.DateModified, item.RunTimeTicks, item.Size, item.TotalBitrate,
                item.Container, item.Width, item.Height, item.MediaStreams);
            var saved = false;
            try {
                var update = await probe.FetchAsync(result, options, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (update == ItemUpdateType.None || !item.RunTimeTicks.HasValue ||
                    result.MediaStreams?.Any(IsPrimary) != true ||
                    previousStreams.Where(IsPrimary).Any(old =>
                        !result.MediaStreams.Any(s => IsPrimary(s) && s.Type == old.Type))) {
                    Plugin.SharedLogger.Warn($"FFProbeProvider 未返回完整的主媒体流: {item.Path}");
                    return false;
                }

                // 让后续读取使用刚写入的媒体流，不沿用条目加载时的缓存。
                item.MediaStreams = null;
                await SaveChaptersAsync(item, result, options, token).ConfigureAwait(false);
                item.UpdateToRepository(update, options.MetadataRefreshOptions);
                saved = true;
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                Plugin.SharedLogger.ErrorException("FFProbeProvider 提取失败: {0}", ex, item.Path);
                return false;
            }
            finally {
                // 原生 Probe 在返回前已覆盖数据库媒体流。空结果、异常或取消时恢复旧数据。
                if (!saved) {
                    (item.DateModified, item.RunTimeTicks, item.Size, item.TotalBitrate,
                        item.Container, item.Width, item.Height, item.MediaStreams) = previous;
                    if (result.MediaStreams != null)
                        Plugin.Instance.ItemRepository.SaveMediaStreams(item.InternalId, previousStreams,
                            CancellationToken.None);
                }
            }
        }

        private static bool IsPrimary(MediaStream stream) =>
            stream != null && !stream.IsExternal && stream.Type is MediaStreamType.Video or MediaStreamType.Audio;

        private static async Task SaveChaptersAsync(BaseItem item, BaseMetadataResult result,
            CustomMetadataProviderOptions options, CancellationToken token) {
            if (result.Chapters == null) return;

            // 与原生 SaveChapters 一致，关联已有缩略图，不在媒体信息任务中抽帧。
            if (item is Video video) {
                var source = result.GetMediaSource(options.CollectionFolders, options.LibraryOptions);
                var stream = result.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Video);
                await Plugin.LibraryManager.RefreshThumbnailImages(video, source, stream, options.LibraryOptions,
                    options.MetadataRefreshOptions, result.Chapters, false, false, false, token).ConfigureAwait(false);
            }

            Plugin.Instance.ItemRepository.SaveChapters(item.InternalId, false, result.Chapters);
        }
    }
}
