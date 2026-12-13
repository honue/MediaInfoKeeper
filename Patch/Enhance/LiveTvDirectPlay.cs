using System;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Net;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.MediaInfo;

namespace MediaInfoKeeper.Patch {
    internal static class LiveTvDirectPlay {
        private static Harmony harmony;
        private static MethodInfo target;
        private static ILogger logger;
        private static bool patched;
        private static bool enabled;
        private static volatile string[] blacklist = Array.Empty<string>();

        public static bool IsReady => target != null && harmony != null && (!enabled || patched);

        public static void Initialize(ILogger pluginLogger, bool enable, string clients) {
            logger = pluginLogger;
            try {
                if (harmony == null) {
                    var assembly = Assembly.Load("Emby.Server.MediaEncoding");
                    var service = assembly.GetType("Emby.Server.MediaEncoding.Api.MediaInfoService");
                    if (service == null) {
                        PatchLog.InitFailed(logger, nameof(LiveTvDirectPlay), "未找到 MediaInfoService");
                        return;
                    }

                    target = PatchMethodResolver.Resolve(service, assembly.GetName().Version,
                        new MethodSignatureProfile {
                            Name = "mediainfoservice-setdevicespecificdata-playbackinfo",
                            MethodName = "SetDeviceSpecificData",
                            BindingFlags = BindingFlags.Instance | BindingFlags.NonPublic,
                            IsStatic = false,
                            ParameterTypes = new[] {
                                typeof(BaseItem), typeof(PlaybackInfoResponse), typeof(DeviceProfile),
                                typeof(AuthorizationInfo), typeof(long), typeof(long), typeof(string),
                                typeof(int?), typeof(int?), typeof(int?), typeof(User),
                                typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool)
                            },
                            ReturnType = typeof(void)
                        }, logger, "LiveTvDirectPlay.MediaInfoService.SetDeviceSpecificData");
                    if (target == null) return;
                    harmony = new Harmony("mediainfokeeper.livetv-direct-play");
                }

                Configure(enable, clients);
            }
            catch (Exception ex) {
                PatchLog.InitFailed(logger, nameof(LiveTvDirectPlay), ex.Message);
            }
        }

        public static void Configure(bool enable, string clients) {
            enabled = enable;
            blacklist = (clients ?? string.Empty).Split(new[] { ',', ';', '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim()).Where(value => value.Length > 0).ToArray();
            if (harmony == null || patched == enable) return;

            if (enable) {
                harmony.Patch(target, postfix: new HarmonyMethod(typeof(LiveTvDirectPlay), nameof(Postfix)));
                PatchLog.Patched(logger, nameof(LiveTvDirectPlay), target);
            }
            else {
                harmony.Unpatch(target, HarmonyPatchType.Postfix, harmony.Id);
            }
            patched = enable;
        }

        // 此时媒体源已按设备排序，GetPlaybackInfo 随后会根据 RequiresOpening 自动开流。
        private static void Postfix(
            [HarmonyArgument(0)] BaseItem item,
            [HarmonyArgument(1)] PlaybackInfoResponse result,
            [HarmonyArgument(2)] DeviceProfile profile,
            [HarmonyArgument(3)] AuthorizationInfo auth,
            [HarmonyArgument(5)] long startTimeTicks,
            [HarmonyArgument(6)] string mediaSourceId,
            [HarmonyArgument(11)] bool enableDirectPlay) {
            if (!(item is LiveTvChannel) || result?.MediaSources == null || result.ErrorCode.HasValue) return;

            var client = auth?.Client;
            if (string.IsNullOrWhiteSpace(client) ||
                blacklist.Any(pattern => client.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0)) return;

            var videoProfile = profile?.DirectPlayProfiles?.Any(p => p.Type == DlnaProfileType.Video) == true;
            if (!enableDirectPlay || startTimeTicks != 0 || !videoProfile) {
                logger.Info("LiveTvDirectPlay: 保留原流程 client={0}, directPlay={1}, start={2}, videoProfile={3}",
                    client, enableDirectPlay, startTimeTicks, videoProfile);
                return;
            }

            var source = string.IsNullOrWhiteSpace(mediaSourceId)
                ? result.MediaSources.FirstOrDefault()
                : result.MediaSources.FirstOrDefault(s => string.Equals(s.Id, mediaSourceId,
                    StringComparison.OrdinalIgnoreCase));
            if (source == null || !source.IsInfiniteStream || !source.RequiresOpening ||
                !string.IsNullOrEmpty(source.LiveStreamId) || source.Protocol != MediaProtocol.Http ||
                !Uri.TryCreate(source.Path, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.IsLoopback) {
                logger.Info("LiveTvDirectPlay: 跳过直播源 channelId={0}, protocol={1}, infinite={2}, requiresOpening={3}",
                    item.InternalId, source?.Protocol, source?.IsInfiniteStream, source?.RequiresOpening);
                return;
            }

            // Emby Web 4.10.3 会排除 IsRemote 的直放候选。仅调整本次播放响应中的副本。
            if (string.Equals(client, "Emby Web", StringComparison.OrdinalIgnoreCase)) {
                if (!uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(source.Container, "hls", StringComparison.OrdinalIgnoreCase)) {
                    logger.Info("LiveTvDirectPlay: Web 跳过非 HLS 直播源 channelId={0}", item.InternalId);
                    return;
                }

                source.IsRemote = false;
                source.Container = "hls";
            }

            source.RequiresOpening = false;
            source.RequiresClosing = false;
            source.RequiresLooping = false;
            source.OpenToken = null;
            source.SupportsDirectPlay = true;
            logger.Info("LiveTvDirectPlay: 返回直播直链 channelId={0}, client={1}", item.InternalId, client);
        }
    }
}
