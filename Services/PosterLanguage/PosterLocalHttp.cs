using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;

namespace MediaInfoKeeper.Services.PosterLanguage {
    /// <summary>
    ///     直连本地/LAN 服务（OCR sidecar、Ollama）的 HttpClient：显式关闭代理，
    ///     避免受容器 HTTP_PROXY 环境变量或插件的代理配置影响。
    /// </summary>
    internal static class PosterLocalHttp {
        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient() {
            var handler = new SocketsHttpHandler {
                UseProxy = false,
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            };
            return new HttpClient(handler, true) { Timeout = Timeout.InfiniteTimeSpan };
        }

        public static async Task<(int Status, byte[] Body)> SendAsync(HttpMethod method, string url, byte[] body,
            string contentType, string accept, CancellationToken cancellationToken, int timeoutMs) {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(Math.Max(1000, timeoutMs));

            using var request = new HttpRequestMessage(method, url);
            if (body != null) {
                request.Content = new ByteArrayContent(body);
                if (!string.IsNullOrEmpty(contentType))
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            }

            if (!string.IsNullOrEmpty(accept)) request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));

            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeoutCts.Token)
                .ConfigureAwait(false);
            var bytes = response.Content == null
                ? Array.Empty<byte>()
                : await response.Content.ReadAsByteArrayAsync(timeoutCts.Token).ConfigureAwait(false);
            return ((int)response.StatusCode, bytes ?? Array.Empty<byte>());
        }
    }
}