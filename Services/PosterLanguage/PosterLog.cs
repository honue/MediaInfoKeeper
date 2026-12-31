using System;
using System.Collections.Concurrent;
using MediaBrowser.Model.Logging;

namespace MediaInfoKeeper.Services.PosterLanguage {
    /// <summary>
    ///     同一类告警 5 分钟内只输出一次，避免刮削高峰刷屏。
    /// </summary>
    internal static class PosterLog {
        private static readonly TimeSpan ThrottleWindow = TimeSpan.FromMinutes(5);
        private static readonly ConcurrentDictionary<string, DateTime> LastWarnUtc = new(StringComparer.Ordinal);

        public static void WarnThrottled(ILogger logger, string key, string message, params object[] args) {
            if (logger == null) return;

            var now = DateTime.UtcNow;
            if (LastWarnUtc.TryGetValue(key, out var last) && now - last < ThrottleWindow) return;

            LastWarnUtc[key] = now;
            try {
                logger.Warn(message, args);
            }
            catch {
                // ignored
            }
        }
    }
}