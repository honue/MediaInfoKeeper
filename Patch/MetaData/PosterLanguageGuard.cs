using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Net;
using MediaBrowser.Model.Providers;
using MediaInfoKeeper.Options;
using MediaInfoKeeper.Services.PosterLanguage;

namespace MediaInfoKeeper.Patch {
    /// <summary>
    ///     刮削图片时识别当前图片的文字语言，按用户配置的候选图片优先级从远程候选中选择更靠前的图片替换。
    ///     挂点：Emby.Providers.Manager.ProviderManager.SaveImage(Stream ...)（ItemImageProvider.DownloadImage 等的统一出口）。
    ///     设计说明见 Docs/poster-language-guard.md。
    /// </summary>
    public static class PosterLanguageGuard {
        private const long MaxImageBytes = 30L * 1024 * 1024;
        private const int CandidateDownloadTimeoutMs = 15000;

        private static readonly object InitLock = new();
        // SaveImage 前缀在 ProviderManager.SaveImage 返回 Task 之前同步执行，因此内部回存只需线程级标记；
        // 不用 AsyncLocal，避免标记泄漏到后续刷新异步链（曾导致自动刷新被整体跳过）。
        [ThreadStatic] private static bool skipGuard;
        // Emby 4.10 默认延迟缓存图片：刷新只保存远程 URL，客户端首次请求图片时由 LibraryManager.ConvertImageToLocal
        // 调用 SaveImage(updateImageCache: true) 下载到本地。它和手动选图虽然都传 true，但前者是自动刷新链路的一部分，
        // 仍需做语言检测；手动选图/上传不经过 ConvertImageToLocal，仍直接放行。
        private static readonly AsyncLocal<bool> LazyAutoConvert = new();

        private static Harmony harmony;
        private static ILogger logger;
        private static bool isEnabled;
        private static int diagStreamPrefixHits;
        private const int DiagStreamPrefixLogLimit = 24;
        private static MethodInfo saveImageStreamMethod;
        private static MethodInfo convertImageToLocalMethod;
        private static IRemoteImageProvider[] remoteImageProviders;

        // Emby 可能并发触发同一 item+type 的自动延迟缓存（ConvertImageToLocal），合并为一次处理，
        // 避免同一原图重复 OCR/下载/回存，也避免两次回存互相覆盖。
        private static readonly ConcurrentDictionary<string, Lazy<Task>> InFlight = new();
        // 手动选图/上传完成后递增；自动检测在开始前记录版本，回存前若发现版本变化则放弃覆盖手动选择。
        private static readonly ConcurrentDictionary<string, long> ManualEpochs = new();

        public static bool IsReady { get; private set; }

        public static bool IsWaiting => false;

        public static string StatusNote { get; private set; } = "未初始化";

        public static void Initialize(ILogger pluginLogger, bool enable) {
            logger = pluginLogger;
            isEnabled = enable;

            lock (InitLock) {
                if (IsReady) return;

                try {
                    harmony ??= new Harmony("mediainfokeeper.posterlanguageguard");

                    var embyProviders = Assembly.Load("Emby.Providers");
                    var version = embyProviders.GetName().Version;
                    var providerManager = embyProviders.GetType("Emby.Providers.Manager.ProviderManager", false);
                    if (providerManager == null) {
                        PatchLog.InitFailed(logger, nameof(PosterLanguageGuard), "ProviderManager 未找到");
                        StatusNote = "ProviderManager 未找到";
                        return;
                    }

                    saveImageStreamMethod = PatchMethodResolver.Resolve(
                        providerManager,
                        version,
                        new MethodSignatureProfile {
                            Name = "providermanager-saveimage-stream-exact",
                            MethodName = "SaveImage",
                            BindingFlags = BindingFlags.Instance | BindingFlags.Public,
                            IsStatic = false,
                            ParameterTypes = new[] {
                                typeof(BaseItem),
                                typeof(LibraryOptions),
                                typeof(Stream),
                                typeof(ReadOnlyMemory<char>),
                                typeof(ImageType),
                                typeof(int?),
                                typeof(long[]),
                                typeof(IDirectoryService),
                                typeof(bool),
                                typeof(CancellationToken)
                            },
                            ReturnType = typeof(Task)
                        },
                        logger,
                        "PosterLanguageGuard.ProviderManager.SaveImage(stream)");

                    var patched = PatchStreamSave();
                    var lazyPatched = PatchConvertImageToLocal();
                    IsReady = patched > 0 && saveImageStreamMethod != null;
                    StatusNote = IsReady ? (lazyPatched > 0 ? "已就绪" : "已就绪（延迟图片转换钩子未装上）") : "Patch 失败";
                    if (!IsReady) PatchLog.InitFailed(logger, nameof(PosterLanguageGuard), "SaveImage hooks 安装失败");
                    else {
                        logger?.Info("海报简繁检测：补丁已安装。hook=SaveImage(stream) + ConvertImageToLocal，当前启用={0}", isEnabled);
                        try {
                            var info = Harmony.GetPatchInfo(saveImageStreamMethod);
                            var prefixes = info?.Prefixes;
                            if (prefixes != null) {
                                var owners = string.Join(" | ", prefixes.Select(p =>
                                    $"{p.owner}/prio={p.priority}/{(p.PatchMethod == null ? "" : p.PatchMethod.Name)}"));
                                logger?.Info("海报简繁检测：SaveImage(stream) 前缀列表（{0} 个）：{1}", prefixes.Count, owners);
                            }
                        }
                        catch { }
                    }
                }
                catch (Exception ex) {
                    IsReady = false;
                    StatusNote = "初始化异常";
                    PatchLog.InitFailed(logger, nameof(PosterLanguageGuard), ex.Message);
                    logger?.Error("PosterLanguageGuard init failed: {0}", ex);
                }
            }
        }

        public static void Configure(bool enable) {
            var previous = isEnabled;
            isEnabled = enable;
            if (previous != enable)
                logger?.Info("海报简繁检测：功能{0}", enable ? "已启用" : "已停用");
        }

        private static int PatchStreamSave() {
            if (saveImageStreamMethod == null || harmony == null) return 0;

            harmony.Patch(saveImageStreamMethod,
                new HarmonyMethod(typeof(PosterLanguageGuard).GetMethod(nameof(SaveImageStreamPrefix),
                    BindingFlags.Static | BindingFlags.NonPublic)));
            PatchLog.Patched(logger, nameof(PosterLanguageGuard), saveImageStreamMethod);
            return 1;
        }

        private static int PatchConvertImageToLocal() {
            if (harmony == null) return 0;
            try {
                var implAssembly = Assembly.Load("Emby.Server.Implementations");
                var libraryManager = implAssembly.GetType("Emby.Server.Implementations.Library.LibraryManager", false);
                if (libraryManager == null) {
                    logger?.Warn("海报简繁检测：未找到 LibraryManager，延迟图片转换将按手动选图处理");
                    return 0;
                }

                convertImageToLocalMethod = PatchMethodResolver.Resolve(
                    libraryManager,
                    implAssembly.GetName().Version,
                    new MethodSignatureProfile {
                        Name = "librarymanager-convertimagetolocal-exact",
                        MethodName = "ConvertImageToLocal",
                        BindingFlags = BindingFlags.Instance | BindingFlags.Public,
                        IsStatic = false,
                        ParameterTypes = new[] {
                            typeof(BaseItem),
                            typeof(ItemImageInfo),
                            typeof(int),
                            typeof(CancellationToken)
                        },
                        ReturnType = typeof(Task<ItemImageInfo>)
                    },
                    logger,
                    "PosterLanguageGuard.LibraryManager.ConvertImageToLocal");

                if (convertImageToLocalMethod == null) return 0;

                harmony.Patch(convertImageToLocalMethod,
                    new HarmonyMethod(typeof(PosterLanguageGuard).GetMethod(nameof(ConvertImageToLocalPrefix),
                        BindingFlags.Static | BindingFlags.NonPublic)),
                    new HarmonyMethod(typeof(PosterLanguageGuard).GetMethod(nameof(ConvertImageToLocalPostfix),
                        BindingFlags.Static | BindingFlags.NonPublic)));
                PatchLog.Patched(logger, nameof(PosterLanguageGuard), convertImageToLocalMethod);
                return 1;
            }
            catch (Exception ex) {
                logger?.Warn("海报简繁检测：挂接 ConvertImageToLocal 失败：{0}", ex.Message);
                return 0;
            }
        }

        private static void ConvertImageToLocalPrefix(out bool __state) {
            __state = LazyAutoConvert.Value;
            LazyAutoConvert.Value = true;
        }

        private static void ConvertImageToLocalPostfix(bool __state) {
            // 异步方法在首个 await 时已捕获值为 true 的 ExecutionContext；这里只需还原调用方上下文，避免标记泄漏。
            LazyAutoConvert.Value = __state;
        }

        private static bool IsLazyAutoConvertCall() {
            if (LazyAutoConvert.Value) return true;
            try {
                var frames = new System.Diagnostics.StackTrace(2, false).GetFrames();
                if (frames == null) return false;
                foreach (var frame in frames) {
                    var method = frame.GetMethod();
                    var declaring = method?.DeclaringType;
                    if (declaring == null) continue;
                    var fullName = declaring.FullName ?? string.Empty;
                    if (fullName.IndexOf("Emby.Server.Implementations.Library.LibraryManager", StringComparison.Ordinal) < 0)
                        continue;
                    if (declaring.Name.IndexOf("ConvertImageToLocal", StringComparison.Ordinal) >= 0 ||
                        string.Equals(method.Name, "ConvertImageToLocal", StringComparison.Ordinal))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static PosterLanguageOptions GetActiveOptions() {
            try {
                var config = Plugin.Instance?.OptionsStore?.GetOptions();
                var options = config?.MetaData?.PosterLanguage;
                if (options != null) return options;
                // 配置对象尚未反序列化出 MetaData 时，回退到插件 Options 访问器（会补齐默认值）。
                return Plugin.Instance?.Options?.MetaData?.PosterLanguage;
            }
            catch (Exception ex) {
                logger?.Warn("海报简繁检测：读取配置失败：{0}", ex.Message);
                return null;
            }
        }

        /// <summary>
        ///     拦截 ProviderManager.SaveImage(Stream ...)。自动刷新有两种保存方式：
        ///     1) ItemImageProvider 直接保存，updateImageCache=false；
        ///     2) Emby 4.10 默认延迟缓存：刷新只记远程 URL，客户端首次取图时由 LibraryManager.ConvertImageToLocal
        ///        下载并保存，updateImageCache=true。
        ///     手动选图/上传走 Emby.Api 的 DownloadRemoteImage / PostItemImage，也传 updateImageCache=true，但不经过
        ///     ConvertImageToLocal，因此用后者作为“自动延迟缓存”的标记来区分，手动选择直接放行。
        /// </summary>
        [HarmonyPrefix]
        private static bool SaveImageStreamPrefix(
            BaseItem item,
            LibraryOptions libraryOptions,
            Stream source,
            ReadOnlyMemory<char> mimeType,
            ImageType type,
            int? imageIndex,
            long[] generatedFromItemIds,
            IDirectoryService directoryService,
            bool updateImageCache,
            CancellationToken cancellationToken,
            ref Task __result) {
            var options = GetActiveOptions();
            var autoLazyConvert = updateImageCache && IsLazyAutoConvertCall();
            if (Interlocked.Increment(ref diagStreamPrefixHits) <= DiagStreamPrefixLogLimit) {
                logger?.Info(
                    "海报简繁检测：诊断—SaveImage(stream) 已进入补丁(#{0})。item={1}({2})，type={3}，enabled={4}，pluginNull={5}，optionsNull={6}，skipGuard={7}，updateImageCache={8}，autoLazyConvert={9}，generatedFromItemIds={10}，canRead={11}",
                    diagStreamPrefixHits, item?.Name, item?.GetType().Name, type, isEnabled, Plugin.Instance == null,
                    options == null, skipGuard, updateImageCache, autoLazyConvert,
                    generatedFromItemIds?.Length ?? -1, source?.CanRead.ToString() ?? "<null>");
            }

            if (!isEnabled || options == null || skipGuard) return true;

            // 手动选图/上传（Emby.Api 的 DownloadRemoteImage、PostItemImage、UpdateItemImageFromUrl）传
            // updateImageCache=true 且不经过 ConvertImageToLocal，直接放行，尊重用户明确选择。
            if (updateImageCache && !autoLazyConvert) {
                if (item != null) MarkManualSelection(item, type, imageIndex);
                logger?.Debug("海报简繁检测：手动选图/上传保存，跳过检测。item={0}，type={1}", item?.Name, type);
                return true;
            }

            if (!ShouldGuard(item, type, generatedFromItemIds, options)) return true;
            if (source == null || !source.CanRead) return true;

            var operationKey = GetOperationKey(item, type, imageIndex);
            __result = RunCoalescedAsync(operationKey, () => GuardAndSaveAsync(item, libraryOptions, source,
                mimeType, type, imageIndex, generatedFromItemIds, directoryService, updateImageCache,
                cancellationToken, options, operationKey), cancellationToken);
            return false;
        }

        private static string GetOperationKey(BaseItem item, ImageType type, int? imageIndex) {
            return $"{(item?.InternalId ?? 0)}:{(int)type}:{imageIndex ?? -1}";
        }

        private static void MarkManualSelection(BaseItem item, ImageType type, int? imageIndex) {
            try {
                if (ManualEpochs.Count > 4096) ManualEpochs.Clear();
                var key = GetOperationKey(item, type, imageIndex);
                ManualEpochs.AddOrUpdate(key, 1, (_, value) => value + 1);
            }
            catch {
            }
        }

        private static long GetManualEpoch(string operationKey) {
            return operationKey != null && ManualEpochs.TryGetValue(operationKey, out var epoch) ? epoch : 0;
        }

        private static Task RunCoalescedAsync(string operationKey, Func<Task> action,
            CancellationToken cancellationToken) {
            if (string.IsNullOrEmpty(operationKey)) return action();

            while (true) {
                if (InFlight.TryGetValue(operationKey, out var existing)) {
                    var existingTask = existing.Value;
                    return cancellationToken.CanBeCanceled
                        ? existingTask.WaitAsync(cancellationToken)
                        : existingTask;
                }

                var lazy = new Lazy<Task>(action, LazyThreadSafetyMode.ExecutionAndPublication);
                if (InFlight.TryAdd(operationKey, lazy))
                    return AwaitAndRemoveAsync(operationKey, lazy);
            }
        }

        private static async Task AwaitAndRemoveAsync(string operationKey, Lazy<Task> lazy) {
            try {
                await lazy.Value.ConfigureAwait(false);
            }
            finally {
                InFlight.TryRemove(operationKey, out _);
            }
        }

        private static bool ShouldGuard(BaseItem item, ImageType type, long[] generatedFromItemIds,
            PosterLanguageOptions options) {
            if (item == null || options == null) return false;
            if (item is not (Movie or Series or Season or Episode)) return false;

            var selectedTypes = options.GetSelectedImageTypes();
            if (!selectedTypes.Contains(type)) return false;

            // 动态生成图（视频截帧、内嵌图提取等）不属于远程刮削图片
            if (generatedFromItemIds != null && generatedFromItemIds.Length > 0) return false;

            return true;
        }

        private static async Task GuardAndSaveAsync(
            BaseItem item,
            LibraryOptions libraryOptions,
            Stream source,
            System.ReadOnlyMemory<char> mimeType,
            ImageType type,
            int? imageIndex,
            long[] generatedFromItemIds,
            IDirectoryService directoryService,
            bool updateImageCache,
            CancellationToken cancellationToken,
            PosterLanguageOptions options,
            string operationKey) {
            var itemLabel = GetItemLabel(item);
            var manualEpochAtStart = GetManualEpoch(operationKey);
            var mime = mimeType.ToString();
            if (string.IsNullOrWhiteSpace(mime)) mime = "image/jpeg";

            byte[] originalBytes;
            try {
                originalBytes = await ReadAllBytesAsync(source, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception ex) {
                logger?.Warn("海报简繁检测：读取原图失败，交回原生保存流程。item={0}，错误={1}", itemLabel, ex.Message);
                // 流已被部分读取，无法交回原方法重读；直接抛出与原生行为一致。
                throw;
            }

            if (originalBytes.Length == 0) {
                await SaveBytesAsync(item, libraryOptions, originalBytes, mime, type, imageIndex, generatedFromItemIds,
                    directoryService, updateImageCache, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (originalBytes.Length > MaxImageBytes) {
                logger?.Debug("海报简繁检测：图片过大（{0} 字节），跳过检测。item={1}", originalBytes.Length, itemLabel);
                await SaveBytesAsync(item, libraryOptions, originalBytes, mime, type, imageIndex, generatedFromItemIds,
                    directoryService, updateImageCache, cancellationToken).ConfigureAwait(false);
                return;
            }

            try {
                var originalLanguage = ResolveOriginalLanguageHint(item, cancellationToken);
                var reference = PosterReferenceTitleResolver.Resolve(item);
                // 识别提示：NFO 片名是简体中文时按中文海报处理（hint=zh），否则再参考媒体原语言；
                // 韩/日剧常配中文海报，不能让 hint=ko/ja 否决汉字判定。
                var hint = reference.HasChineseTitle ? "zh" : PosterOcrClient.ResolveHint(originalLanguage);
                var originalHash = PosterLanguageService.HashHex(originalBytes);
                var isLogo = LogoImageAnalyzer.IsLogoImageType(type);
                var originalLogo = isLogo
                    ? LogoImageAnalyzer.Analyze(originalBytes, true)
                    : LogoImageAnalysis.None;
                var originalOcrBytes = originalLogo.OcrBytes ?? originalBytes;
                var preferLightLogo = isLogo && options.PreferLightLogo;
                if (isLogo) {
                    logger?.Debug(
                        "海报简繁检测：Logo 前景色调。item={0}，tone={1}，luminance={2:0.00}，preferLight={3}，ocrPrepared={4}",
                        itemLabel, originalLogo.Tone, originalLogo.Luminance, preferLightLogo,
                        originalLogo.OcrBytes != null);
                }
                if (reference.HasAny)
                    logger?.Debug("海报简繁检测：参考片名。item={0}，title={1}，originaltitle={2}",
                        itemLabel, reference.Title, reference.OriginalTitle);

                PosterClassification classification = null;
                var fromCache = false;
                try {
                    var classifyResult = await PosterLanguageService
                        .ClassifyAsync(originalOcrBytes, hint, options, cancellationToken,
                            reference.Title, reference.OriginalTitle).ConfigureAwait(false);
                    classification = classifyResult?.Classification;
                    fromCache = classifyResult?.FromCache == true;
                }
                catch (OperationCanceledException) {
                    throw;
                }
                catch (Exception ex) {
                    logger?.Warn("海报简繁检测：识别过程异常，保留原图。item={0}，错误={1}", itemLabel, ex.Message);
                }

                var action = PosterLanguageService.Decide(classification, options);
                var order = PosterCandidateSelector.ParseOrder(options.PriorityOrder);
                var originalBucket = PosterCandidateSelector.BucketOfClassification(classification, originalLanguage);
                var originalRank = PosterCandidateSelector.RankOf(originalBucket, order);
                var originalUnknown = classification == null || classification.Script == PosterScript.Unknown;
                var canUpgradeLogoBrightness =
                    preferLightLogo && originalLogo.Tone != LogoTextTone.Light;
                logger?.Info(
                    "海报简繁检测：item={0}，type={1}，判定={2}({3:0.00},{4})，当前语言桶={5}(rank={6})，动作={7}{8}",
                    itemLabel, type, classification?.Script ?? PosterScript.Unknown,
                    classification?.Confidence ?? 0, classification?.Source ?? "none", originalBucket, originalRank,
                    action, fromCache ? "(cache)" : string.Empty);

                if (action == PosterGuardAction.Replace) {
                    if (originalRank <= 0 && !canUpgradeLogoBrightness) {
                        logger?.Debug("海报简繁检测：当前图片已是最高优先级语言桶，保留原图。item={0}，type={1}",
                            itemLabel, type);
                    }
                    else {
                        var replacement = await TryFindReplacementAsync(item, libraryOptions, type, options,
                            originalHash, originalLanguage, hint, reference, itemLabel, originalBucket, originalRank,
                            originalUnknown, preferLightLogo, originalLogo.Tone, cancellationToken)
                            .ConfigureAwait(false);
                        if (replacement != null) {
                            if (GetManualEpoch(operationKey) != manualEpochAtStart) {
                                logger?.Info(
                                    "海报简繁检测：检测到处理期间发生了手动选图/上传，放弃自动替换以保留手动选择。item={0}，type={1}",
                                    itemLabel, type);
                                return;
                            }
                            logger?.Info(
                                "海报简繁检测：已替换。item={0}，type={1}，新候选 provider={2}，language={3}，url={4}，候选判定={5}({6:0.00},{7})",
                                itemLabel, type, replacement.Candidate.ProviderName,
                                replacement.Candidate.Language ?? "<none>", replacement.Candidate.Url,
                                replacement.Classification?.Script ?? PosterScript.Unknown,
                                replacement.Classification?.Confidence ?? 0,
                                replacement.Classification?.Source ?? "none");

                            await SaveBytesAsync(item, libraryOptions, replacement.Bytes, replacement.MimeType, type,
                                imageIndex, generatedFromItemIds, directoryService, updateImageCache, cancellationToken)
                                .ConfigureAwait(false);
                            return;
                        }

                        logger?.Info(
                            "海报简繁检测：未找到语言优先级高于当前图片的候选，保留原图。item={0}，type={1}，当前语言桶={2}(rank={3})",
                            itemLabel, type, originalBucket, originalRank);
                    }
                }
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception ex) {
                logger?.Warn("海报简繁检测：处理异常，保留原图。item={0}，错误={1}", itemLabel, ex.Message);
            }

            if (GetManualEpoch(operationKey) != manualEpochAtStart) {
                logger?.Info(
                    "海报简繁检测：检测到处理期间发生了手动选图/上传，不再回存原图以保留手动选择。item={0}，type={1}",
                    itemLabel, type);
                return;
            }

            await SaveBytesAsync(item, libraryOptions, originalBytes, mime, type, imageIndex, generatedFromItemIds,
                directoryService, updateImageCache, cancellationToken).ConfigureAwait(false);
        }

        private static async Task SaveBytesAsync(
            BaseItem item,
            LibraryOptions libraryOptions,
            byte[] bytes,
            string mimeType,
            ImageType type,
            int? imageIndex,
            long[] generatedFromItemIds,
            IDirectoryService directoryService,
            bool updateImageCache,
            CancellationToken cancellationToken) {
            var providerManager = Plugin.ProviderManager;
            if (providerManager == null) throw new InvalidOperationException("ProviderManager 不可用");

            // skipGuard 只在调用 SaveImage 的这一小段同步代码里置位，调用返回 Task 后立刻还原：
            // 被 patch 的前缀在方法入口同步执行，能读到 true 而放行；不会残留到后续异步流程里。
            var previous = skipGuard;
            var stream = new MemoryStream(bytes, false);
            Task saveTask;
            skipGuard = true;
            try {
                saveTask = providerManager.SaveImage(item, libraryOptions, stream,
                    (string.IsNullOrWhiteSpace(mimeType) ? "image/jpeg" : mimeType).AsMemory(), type, imageIndex,
                    generatedFromItemIds, directoryService, updateImageCache, cancellationToken);
            }
            finally {
                skipGuard = previous;
            }

            try {
                await saveTask.ConfigureAwait(false);
            }
            finally {
                stream.Dispose();
            }
        }

        private static string ResolveOriginalLanguageHint(BaseItem item, CancellationToken cancellationToken) {
            try {
                var originalLanguage = OriginalPoster.TryGetOriginalLanguage(item, cancellationToken);
                return string.IsNullOrWhiteSpace(originalLanguage) ? null : originalLanguage.Trim();
            }
            catch (Exception ex) {
                logger?.Debug("海报简繁检测：获取媒体原语言失败：{0}", ex.Message);
                return null;
            }
        }

        private static async Task<ReplacementCandidate> TryFindReplacementAsync(
            BaseItem item,
            LibraryOptions libraryOptions,
            ImageType type,
            PosterLanguageOptions options,
            string originalHash,
            string originalLanguage,
            string hint,
            PosterReferenceTitles reference,
            string itemLabel,
            PosterBucket originalBucket,
            int originalRank,
            bool originalUnknown,
            bool preferLightLogo,
            LogoTextTone originalTone,
            CancellationToken cancellationToken) {
            var candidates = await GetCandidatePoolAsync(item, libraryOptions, type, cancellationToken)
                .ConfigureAwait(false);
            if (candidates.Count == 0) return null;

            var ordered = PosterCandidateSelector.Order(candidates, originalLanguage, options.PriorityOrder);
            var order = PosterCandidateSelector.ParseOrder(options.PriorityOrder);
            var maxCandidates = Math.Clamp(options.MaxCandidatesToCheck, 1, 12);
            // 只在本次换图流程内去重。不要做成进程级永久记录：
            // 否则一次替换之后，后续刷新/手动选图再次遇到同一张原图时，所有候选都会被当成“已尝试”跳过，
            // 导致最终又保留原图（日志表现为“未找到语言优先级高于当前图片的候选”）。
            var attemptedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 开启 Logo 亮色优先后，允许在语言优先级不降级的前提下用同优先级的亮色 Logo 替换深色 Logo。
            var allowToneUpgrade = preferLightLogo && originalTone != LogoTextTone.Light;

            var checkedCount = 0;
            ReplacementCandidate bestDecisive = null;
            var bestDecisiveRank = int.MaxValue;
            var bestDecisiveTone = LogoTextTone.Unknown;
            ReplacementCandidate bestChineseFallback = null;
            var bestChineseFallbackRank = int.MaxValue;
            var bestChineseFallbackTone = LogoTextTone.Unknown;
            ReplacementCandidate bestOtherFallback = null;
            var bestOtherFallbackRank = int.MaxValue;
            var bestOtherFallbackTone = LogoTextTone.Unknown;

            bool IsAcceptable(int rank, LogoTextTone tone) {
                if (rank < originalRank) return true;
                if (rank > originalRank || !preferLightLogo) return false;
                return LogoImageAnalyzer.IsBrighterTone(tone, originalTone);
            }

            bool IsBetter(int rank, LogoTextTone tone, ReplacementCandidate current, int currentRank,
                LogoTextTone currentTone) {
                if (current == null) return true;
                if (rank != currentRank) return rank < currentRank;
                if (!preferLightLogo) return false;
                return LogoImageAnalyzer.ToneScore(tone) > LogoImageAnalyzer.ToneScore(currentTone);
            }

            foreach (var candidate in ordered) {
                cancellationToken.ThrowIfCancellationRequested();
                if (checkedCount >= maxCandidates) break;

                // 下载前先用候选的语言标注预估最好名次；连理论名次都不可能优于当前图片的候选直接跳过。
                // Logo 亮色优先时，名次相同的候选仍可能靠更亮的文字胜出，不能直接跳过。
                var potentialRank =
                    PosterCandidateSelector.PotentialRankOf(candidate, originalLanguage, order);
                if (potentialRank > originalRank ||
                    (potentialRank == originalRank && !allowToneUpgrade)) {
                    logger?.Debug(
                        "海报简繁检测：候选理论优先级不高于当前图片，跳过。item={0}，language={1}，url={2}",
                        itemLabel, candidate.Language ?? "<none>", candidate.Url);
                    continue;
                }

                var url = candidate.Url.Trim();
                if (!attemptedUrls.Add(url)) continue;

                checkedCount++;
                var bytes = await DownloadCandidateAsync(candidate, cancellationToken).ConfigureAwait(false);
                if (bytes == null || bytes.Length == 0) {
                    logger?.Debug("海报简繁检测：候选下载失败，跳过。item={0}，url={1}", itemLabel, url);
                    continue;
                }

                if (bytes.Length > MaxImageBytes) continue;
                if (string.Equals(PosterLanguageService.HashHex(bytes), originalHash, StringComparison.Ordinal)) {
                    logger?.Debug("海报简繁检测：候选与原图相同，跳过。item={0}，url={1}", itemLabel, url);
                    continue;
                }

                var candidateLogo = preferLightLogo
                    ? LogoImageAnalyzer.Analyze(bytes, true)
                    : LogoImageAnalysis.None;
                var candidateTone = candidateLogo.Tone;
                var candidateOcrBytes = candidateLogo.OcrBytes ?? bytes;
                if (preferLightLogo) {
                    logger?.Debug(
                        "海报简繁检测：候选 Logo 色调。item={0}，tone={1}，luminance={2:0.00}，ocrPrepared={3}，url={4}",
                        itemLabel, candidateTone, candidateLogo.Luminance, candidateLogo.OcrBytes != null, url);
                }

                var candidateHint = string.IsNullOrWhiteSpace(candidate.Language)
                    ? hint
                    : PosterOcrClient.ResolveCandidateHint(candidate.Language);
                PosterClassification candidateClassification;
                try {
                    var result = await PosterLanguageService
                        .ClassifyAsync(candidateOcrBytes, candidateHint, options, cancellationToken,
                            reference?.Title, reference?.OriginalTitle).ConfigureAwait(false);
                    candidateClassification = result?.Classification ?? PosterClassification.Unknown();
                }
                catch (OperationCanceledException) {
                    throw;
                }
                catch (Exception ex) {
                    logger?.Debug("海报简繁检测：候选识别异常，跳过。url={0}，错误={1}", url, ex.Message);
                    continue;
                }

                var replacement = new ReplacementCandidate {
                    Candidate = candidate,
                    Bytes = bytes,
                    MimeType = DetectMimeType(bytes),
                    Classification = candidateClassification
                };

                if (candidateClassification.Script == PosterScript.Unknown) {
                    if (PosterCandidateSelector.IsChinese(candidate.Language)) {
                        // 中文标注（TMDB 简繁统一标 zh）但 OCR 判不出简繁：常见于“我的有罪之人”这类
                        // 全部由简繁同形字组成的片名（没有繁体专用字 = 可以安全当作非繁体使用）。
                        var candidateBucket = PosterCandidateSelector.BucketOf(candidate, originalLanguage);
                        var candidateRank = PosterCandidateSelector.RankOf(candidateBucket, order);
                        logger?.Debug(
                            "海报简繁检测：候选检查。item={0}，provider={1}，language={2}，判定={3}({4:0.00},{5})，语言桶={6}(rank={7})，url={8}",
                            itemLabel, candidate.ProviderName, candidate.Language ?? "<none>",
                            candidateClassification.Script, candidateClassification.Confidence,
                            candidateClassification.Source, candidateBucket, candidateRank, url);
                        // 先记为中文兜底而不是立刻返回：同批里可能还有能明确识别为简体的候选，
                        // 不能因为第一张中文图识别不出简繁就停止检查。
                        if (IsAcceptable(candidateRank, candidateTone) &&
                            IsBetter(candidateRank, candidateTone, bestChineseFallback,
                                bestChineseFallbackRank, bestChineseFallbackTone)) {
                            bestChineseFallbackRank = candidateRank;
                            bestChineseFallbackTone = candidateTone;
                            bestChineseFallback = replacement;
                        }
                        continue;
                    }

                    var unknownBucket = PosterCandidateSelector.BucketOf(candidate, originalLanguage);
                    var unknownRank = PosterCandidateSelector.RankOf(unknownBucket, order);
                    logger?.Debug(
                        "海报简繁检测：候选检查。item={0}，provider={1}，language={2}，判定={3}({4:0.00},{5})，语言桶={6}(rank={7})，url={8}",
                        itemLabel, candidate.ProviderName, candidate.Language ?? "<none>",
                        candidateClassification.Script, candidateClassification.Confidence,
                        candidateClassification.Source, unknownBucket, unknownRank, url);

                    // 原图也识别不出文字时，不能只凭候选的语言标注（如韩语 ko → OriginalLanguage）
                    // 就把它当成“更高优先级”去替换原图，否则会把中文海报误换成韩语/日语海报。
                    // 这种情况只接受明确识别出文字的候选，或中文兜底候选。
                    if (originalUnknown) {
                        logger?.Debug("海报简繁检测：原图与候选均识别不出文字，跳过该非中文兜底候选。item={0}，url={1}",
                            itemLabel, url);
                        continue;
                    }
                    if (options.AllowUnknownCandidate && unknownRank < originalRank &&
                        IsBetter(unknownRank, candidateTone, bestOtherFallback,
                            bestOtherFallbackRank, bestOtherFallbackTone)) {
                        bestOtherFallbackRank = unknownRank;
                        bestOtherFallbackTone = candidateTone;
                        bestOtherFallback = replacement;
                    }
                    continue;
                }

                var actualBucket = PosterCandidateSelector.BucketOfClassification(
                    candidateClassification, originalLanguage, candidate.Language);
                var actualRank = PosterCandidateSelector.RankOf(actualBucket, order);
                logger?.Debug(
                    "海报简繁检测：候选检查。item={0}，provider={1}，language={2}，判定={3}({4:0.00},{5})，语言桶={6}(rank={7})，url={8}",
                    itemLabel, candidate.ProviderName, candidate.Language ?? "<none>",
                    candidateClassification.Script, candidateClassification.Confidence,
                    candidateClassification.Source, actualBucket, actualRank, url);

                if (!IsAcceptable(actualRank, candidateTone)) continue;

                // 不要遇到第一张“比原图好一点”的候选就立刻返回（例如原图繁体，先遇到韩语原语言候选），
                // 要继续检查后续可能名次更高的候选（例如同样标 zh 但实际是简体的中文海报）。
                if (IsBetter(actualRank, candidateTone, bestDecisive, bestDecisiveRank, bestDecisiveTone)) {
                    bestDecisiveRank = actualRank;
                    bestDecisiveTone = candidateTone;
                    bestDecisive = replacement;
                }

                // 已命中当前优先级顺序下的最高名次；Logo 亮色优先时还要确认为亮色（白色）才提前停止。
                if (bestDecisiveRank <= 0 &&
                    (!preferLightLogo || bestDecisiveTone == LogoTextTone.Light))
                    break;
            }

            if (bestDecisive != null) return bestDecisive;
            if (bestChineseFallback != null) return bestChineseFallback;
            return options.AllowUnknownCandidate && !originalUnknown ? bestOtherFallback : null;
        }

        private static async Task<List<RemoteImageInfo>> GetCandidatePoolAsync(BaseItem item,
            LibraryOptions libraryOptions, ImageType type, CancellationToken cancellationToken) {
            var providerManager = Plugin.ProviderManager;
            if (providerManager == null) return new List<RemoteImageInfo>();

            var query = new RemoteImageQuery {
                IncludeAllLanguages = true,
                IncludeDisabledProviders = false,
                ImageType = type
            };

            var previous = OriginalPoster.BypassOriginalLanguage.Value;
            OriginalPoster.BypassOriginalLanguage.Value = true;
            try {
                var images = await providerManager
                    .GetAvailableRemoteImages(item, libraryOptions ?? new LibraryOptions(), query, cancellationToken)
                    .ConfigureAwait(false);

                return images?
                           .Where(c => c != null && c.Type == type && PosterCandidateSelector.IsHttpUrl(c.Url))
                           .ToList() ?? new List<RemoteImageInfo>();
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception ex) {
                logger?.Debug("海报简繁检测：获取候选图片失败：{0}", ex.Message);
                return new List<RemoteImageInfo>();
            }
            finally {
                OriginalPoster.BypassOriginalLanguage.Value = previous;
            }
        }

        private static IRemoteImageProvider[] GetRemoteImageProviders() {
            if (remoteImageProviders != null) return remoteImageProviders;

            try {
                var providers = Plugin.Instance?.AppHost?.TryResolve<IEnumerable<IRemoteImageProvider>>();
                if (providers != null) {
                    var resolved = providers.Where(p => p != null).ToArray();
                    if (resolved.Length > 0) remoteImageProviders = resolved;
                }
            }
            catch (Exception ex) {
                logger?.Debug("海报简繁检测：解析远程图片提供器失败：{0}", ex.Message);
            }

            return remoteImageProviders;
        }

        private static async Task<byte[]> DownloadCandidateAsync(RemoteImageInfo candidate,
            CancellationToken cancellationToken) {
            // 优先用候选所属 provider 自己的 GetImageResponse（带正确的 UA / Referer 等）
            try {
                var providers = GetRemoteImageProviders();
                var provider = providers?.FirstOrDefault(p =>
                    string.Equals(p.Name, candidate.ProviderName, StringComparison.OrdinalIgnoreCase));
                if (provider != null) {
                    using var response = await provider.GetImageResponse(candidate.Url, cancellationToken)
                        .ConfigureAwait(false);
                    if (response?.Content != null) {
                        var bytes = await ReadAllBytesAsync(response.Content, cancellationToken).ConfigureAwait(false);
                        if (bytes.Length > 0) return bytes;
                    }
                }
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception ex) {
                logger?.Debug("海报简繁检测：provider 下载候选失败，改用直连：{0}", ex.Message);
            }

            try {
                var httpClient = Plugin.SharedHttpClient;
                if (httpClient == null) return null;

                var request = new HttpRequestOptions {
                    Url = candidate.Url,
                    CancellationToken = cancellationToken,
                    TimeoutMs = CandidateDownloadTimeoutMs,
                    EnableDefaultUserAgent = true,
                    CacheMode = CacheMode.None,
                    ThrowOnErrorResponse = false,
                    LogRequest = false,
                    LogResponse = false,
                    LogErrors = false,
                    EnableHttpCompression = true
                };
                using var response = await httpClient.GetResponse(request).ConfigureAwait(false);
                var status = (int)response.StatusCode;
                if (status < 200 || status >= 300 || response.Content == null) return null;
                var bytes = await ReadAllBytesAsync(response.Content, cancellationToken).ConfigureAwait(false);
                return bytes.Length > 0 ? bytes : null;
            }
            catch (OperationCanceledException) {
                throw;
            }
            catch (Exception ex) {
                logger?.Debug("海报简繁检测：直连下载候选失败：{0}", ex.Message);
                return null;
            }
        }

        private static async Task<byte[]> ReadAllBytesAsync(Stream stream, CancellationToken cancellationToken) {
            if (stream == null) return Array.Empty<byte>();
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, 81920, cancellationToken).ConfigureAwait(false);
            return buffer.ToArray();
        }

        private static string DetectMimeType(byte[] bytes) {
            if (bytes == null || bytes.Length < 12) return "image/jpeg";

            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46) return "image/gif";
            if (bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50) return "image/webp";
            return "image/jpeg";
        }

        private static string GetItemLabel(BaseItem item) {
            return item?.Name ?? item?.FileName ?? item?.Path ?? item?.InternalId.ToString() ?? "<null>";
        }

        private sealed class ReplacementCandidate {
            public RemoteImageInfo Candidate { get; set; }
            public byte[] Bytes { get; set; }
            public string MimeType { get; set; }
            public PosterClassification Classification { get; set; }
        }
    }
}