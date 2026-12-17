using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaInfoKeeper.Options;
using MediaInfoKeeper.Patch;

namespace MediaInfoKeeper.Services {
    internal static class ThumbnailService {
        internal enum Trigger { Manual, ItemAdded }

        // 入库和快捷菜单共用同一份去重记录和生成器。
        private static readonly ConcurrentDictionary<long, byte> Pending = new();
        private static readonly object GeneratorLock = new();
        private static CancellationTokenSource shutdown = new();
        private static RefreshImages generator;
        private delegate Task<bool> RefreshImages(Video item, MediaSourceInfo source, MediaStream stream,
            LibraryOptions options, IDirectoryService directory, List<ChapterInfo> chapters,
            bool extractImages, bool replaceExistingImages, bool saveChapters, CancellationToken cancellationToken);

        // 插件卸载时取消正在排队和生成的任务
        public static void Shutdown() {
            var previous = Interlocked.Exchange(ref shutdown, new CancellationTokenSource());
            previous.Cancel();
            previous.Dispose();
        }

        internal static (int Queued, int Failed, string Message) Submit(List<Video> candidates, Trigger trigger) {
            var origin = trigger == Trigger.ItemAdded ? "入库" : "快捷菜单";
            var settings = Plugin.Instance.Options.MediaInfo;
            var chaptersOnly = settings.ThumbnailMode == MediaInfoOptions.ThumbnailModeOption.Chapters;
            var interval = chaptersOnly ? -1 : Math.Clamp(settings.ThumbnailIntervalSeconds, 1, 300);
            var saveLocal = !chaptersOnly && settings.SaveLocalThumbnailSets;
            var videos = candidates.Where(video => {
                if (!chaptersOnly && FindBif(video) == null) return true;
                return GetChapters(video).Any(chapter => !HasImage(chapter));
            }).ToList();
            if (videos.Count == 0) return (0, 0, "no missing thumbnails");

            try {
                lock (GeneratorLock)
                    generator ??= ResolveThumbnailGenerator();
            }
            catch (Exception ex) {
                Plugin.Instance.Logger.Error($"{origin}生成缩略图失败，无法初始化生成器：{ex.Message}");
                Plugin.Instance.Logger.Debug(ex.StackTrace);
                return (0, videos.Count, "thumbnail generator unavailable");
            }

            var batch = videos.Where(video => Pending.TryAdd(video.InternalId, 0)).ToList();
            if (batch.Count > 0)
                _ = RunBatchAsync(batch, origin, interval, saveLocal, shutdown.Token);
            return (batch.Count, 0, "submitted");
        }

        private static async Task RunBatchAsync(List<Video> batch, string origin, int interval, bool saveLocal, CancellationToken token) {
            var timer = Stopwatch.StartNew();
            var logger = Plugin.Instance.Logger;
            var completed = 0;
            var succeeded = 0;
            var skipped = 0;
            var failed = 0;

            async Task RunItemAsync(Video video) {
                var label = $"{origin}缩略图 {video.FileName} (Id={video.InternalId})";
                var elapsed = new Stopwatch();
                string result;
                try {
                    var generated = await MediaInfoRunner.QueueThumbnailAsync(async () => {
                        elapsed.Start();
                        var bif = FindBif(video);
                        var chapters = GetChapters(video);
                        if (bif != null) {
                            // Emby 的仅章节图分支会删除内部 BIF，已有文件时直接补关联。
                            var linked = LinkImages(video, bif, chapters);
                            if (linked) logger.Info($"{label} 已复用 BIF 补全章节图");
                            return linked;
                        }
                        if (interval == -1 && chapters.All(HasImage)) return false;

                        var options = new LibraryOptions {
                            EnableChapterImageExtraction = true,
                            SaveLocalThumbnailSets = saveLocal,
                            ThumbnailImagesIntervalSeconds = interval
                        };
                        var stats = MediaInfoRunner.GetQueueStats();
                        var mode = interval == -1 ? $"章节图（{chapters.Count} 个章节）" : $"BIF（间隔 {interval} 秒）";
                        logger.Info($"{label} 开始生成{mode}，共享并发 {stats.Running}/{stats.MaxConcurrent}，等待 {stats.Waiting}");
                        await GenerateAsync(video, options, chapters, token).ConfigureAwait(false);
                        return true;
                    }, token).ConfigureAwait(false);
                    if (generated) {
                        Interlocked.Increment(ref succeeded);
                        result = "生成成功";
                    }
                    else {
                        Interlocked.Increment(ref skipped);
                        result = "无需生成，跳过";
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) {
                    result = "已取消";
                }
                catch (Exception ex) {
                    Interlocked.Increment(ref failed);
                    logger.Error($"{label} 生成失败，{ex.Message}");
                    logger.Debug(ex.StackTrace);
                    result = "生成失败";
                }
                finally {
                    Pending.TryRemove(video.InternalId, out _);
                }
                logger.Info($"[{Interlocked.Increment(ref completed)}/{batch.Count}] {label} {result}，用时 {elapsed.Elapsed.TotalSeconds:F1} 秒");
            }

            await Task.WhenAll(batch.Select(RunItemAsync)).ConfigureAwait(false);
            var cancelled = batch.Count - succeeded - failed - skipped;
            logger.Info($"{origin}缩略图批次结束：成功 {succeeded}，失败 {failed}，跳过 {skipped}，取消 {cancelled}，用时 {timer.Elapsed.TotalSeconds:F1} 秒");
        }

        private static List<ChapterInfo> GetChapters(Video video) =>
            Plugin.Instance.ItemRepository.GetChapters(video)
                .Where(c => c.MarkerType == MarkerType.Chapter && c.StartPositionTicks >= 0 &&
                            c.StartPositionTicks < (video.RunTimeTicks ?? long.MaxValue))
                .OrderBy(c => c.StartPositionTicks).ToList();

        private static bool HasImage(ChapterInfo chapter) =>
            !string.IsNullOrWhiteSpace(chapter.ImagePath) && new FileInfo(chapter.ImagePath) is { Exists: true, Length: > 0 };

        private static FileInfo FindBif(Video video) {
            var directory = new DirectoryService(Plugin.SharedLogger, Plugin.FileSystem);
            return Video.GetThumbnailSetInfos(video.Path, video.Id, false, directory)
                .Where(set => !string.IsNullOrWhiteSpace(set.Path))
                .Select(set => new FileInfo(set.Path))
                .FirstOrDefault(file => file is { Exists: true, Length: > 0 });
        }

        private static async Task GenerateAsync(Video video, LibraryOptions options, List<ChapterInfo> chapters,
            CancellationToken token) {
            var library = Plugin.LibraryManager.GetLibraryOptions(video);
            var source = video.GetMediaSources(false, false, library).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(source?.Path))
                throw new InvalidOperationException("未找到媒体源路径，请先提取媒体信息");

            using (FfProcessGuard.Allow()) {
                var success = await generator(video, source, null, options,
                    new DirectoryService(Plugin.SharedLogger, Plugin.FileSystem), chapters,
                    extractImages: true, replaceExistingImages: false, saveChapters: false,
                    cancellationToken: token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!success)
                    throw new InvalidOperationException("Emby 抽帧失败，请查看 ThumbnailGenerator 日志");
            }

            var bif = FindBif(video);
            if (options.ThumbnailImagesIntervalSeconds > 0 && bif == null)
                throw new InvalidOperationException("Emby 已返回，但未找到生成的 BIF 文件");
            if (bif == null && !chapters.All(HasImage))
                throw new InvalidOperationException("部分章节未生成图片，请查看 ThumbnailGenerator 日志");
            LinkImages(video, bif, chapters);
        }

        // 抽帧期间片头扫描可能已更新标记。重新读取完整列表，仅补齐普通章节的图片字段。
        private static bool LinkImages(Video video, FileInfo bif, List<ChapterInfo> chapters) {
            if (chapters.Count == 0) return false;
            var repository = Plugin.Instance.ItemRepository;
            var latest = repository.GetChapters(video);
            var images = chapters.ToLookup(c => c.StartPositionTicks);
            var changed = false;
            foreach (var chapter in latest) {
                if (chapter.MarkerType != MarkerType.Chapter || HasImage(chapter)) continue;
                var image = images[chapter.StartPositionTicks].FirstOrDefault();
                if (image == null) continue;
                chapter.ImagePath = bif?.FullName ?? image.ImagePath;
                chapter.ImageDateModified = bif?.LastWriteTimeUtc ?? image.ImageDateModified;
                changed = true;
            }
            if (changed)
                IntroMarkerProtect.SaveChapters(repository, video, latest, clearExtractionFailureResult: true,
                    filterPlainChapters: false);
            return changed;
        }

        private static RefreshImages ResolveThumbnailGenerator() {
            var assembly = Assembly.Load("Emby.Providers");
            var type = assembly.GetType("Emby.Providers.MediaInfo.ThumbnailGenerator", true);
            var method = PatchMethodResolver.Resolve(type, assembly.GetName().Version, new MethodSignatureProfile {
                Name = "ThumbnailGenerator.RefreshThumbnailImages",
                MethodName = "RefreshThumbnailImages",
                BindingFlags = BindingFlags.Public | BindingFlags.Instance,
                ParameterTypes = new[] {
                    typeof(Video), typeof(MediaSourceInfo), typeof(MediaStream), typeof(LibraryOptions),
                    typeof(IDirectoryService), typeof(List<ChapterInfo>), typeof(bool), typeof(bool),
                    typeof(bool), typeof(CancellationToken)
                },
                ReturnType = typeof(Task<bool>)
            }, Plugin.Instance.Logger, "GenerateThumbnails");
            if (method == null)
                throw new MissingMethodException(type.FullName, "RefreshThumbnailImages");

            return method.CreateDelegate<RefreshImages>(Plugin.Instance.AppHost.CreateInstance(type));
        }
    }
}
