using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaInfoKeeper.Services;

namespace MediaInfoKeeper.Web.Handler {
    internal sealed class GenerateThumbnailsRouteHandler {
        private readonly Func<IEnumerable<string>, List<BaseItem>> _expandToTargetItems;

        public GenerateThumbnailsRouteHandler(Func<IEnumerable<string>, List<BaseItem>> expandToTargetItems) {
            _expandToTargetItems = expandToTargetItems;
        }

        public MediaInfoMenuResponse Handle(GenerateThumbnailsRequest request) {
            var response = new MediaInfoMenuResponse();

            if (request?.Ids == null || request.Ids.Length == 0) {
                response.Message = "no items";
                return response;
            }

            if (Plugin.Instance.Options.MainPage?.PlugginEnabled != true) {
                response.Total = request.Ids.Length;
                response.Skipped = request.Ids.Length;
                response.Message = "plugin disabled";
                return response;
            }

            var candidates = _expandToTargetItems(request.Ids)
                .OfType<Video>()
                .Where(video => video.SupportsThumbnails)
                .ToList();
            response.Total = candidates.Count;

            if (candidates.Count == 0) {
                response.Message = "no supported items";
                Plugin.Instance.Logger.Info(
                    $"ShortcutMenu GenerateThumbnails result: total={response.Total}, processed={response.Processed}, succeeded={response.Succeeded}, failed={response.Failed}, skipped={response.Skipped}, message={response.Message}");
                return response;
            }

            var result = ThumbnailService.Submit(candidates, ThumbnailService.Trigger.Manual);
            response.Processed = response.Succeeded = result.Queued;
            response.Failed = result.Failed;
            response.Skipped = candidates.Count - result.Queued - result.Failed;
            response.Message = result.Message;
            Plugin.Instance.Logger.Info($"缩略图提交：入队 {result.Queued}，跳过 {response.Skipped}，失败 {result.Failed}");
            return response;
        }
    }
}
