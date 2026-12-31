using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Emby.Web.GenericEdit;
using Emby.Web.GenericEdit.Common;
using Emby.Web.GenericEdit.Editors;
using Emby.Web.GenericEdit.Elements;
using MediaBrowser.Model.Attributes;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.GenericEdit;

namespace MediaInfoKeeper.Options {
    /// <summary>
    ///     图片语言优先级：刮削图片时识别当前图片的文字语言，按候选图片优先级顺序自动替换为更靠前的候选。
    ///     挂在元数据页签的嵌套分组中（JSON 路径 MetaData.PosterLanguage）。
    /// </summary>
    public class PosterLanguageOptions : EditableOptionsBase {
        public enum RecognitionModeOption {
            /// <summary>仅使用本地 OCR sidecar。</summary>
            LocalOnly,

            /// <summary>本地 OCR 为主，无法确定时调用大模型复核。</summary>
            LocalWithVlmFallback,

            /// <summary>跳过本地 OCR，直接调用大模型。</summary>
            VlmOnly
        }

        public enum LowConfidenceActionOption {
            /// <summary>保留原图，仅记录日志。</summary>
            KeepOriginal,

            /// <summary>仍按当前语言桶尝试寻找优先级更高的候选。</summary>
            ReplaceAsSuspectedTraditional
        }

        public enum VlmProviderOption {
            /// <summary>不启用大模型复核。</summary>
            None,

            /// <summary>本地 Ollama（/api/chat）。</summary>
            Ollama,

            /// <summary>OpenAI 兼容接口（/chat/completions）。</summary>
            OpenAiCompatible
        }

        public const string DefaultPriorityOrder =
            "Simplified,OriginalLanguage,UnknownChinese,English,NoLanguage,Other,Traditional";

        public const string DefaultImageTypes = "Primary";

        /// <summary>可选的图片类别（对应 Emby ImageType 枚举名）。</summary>
        internal static readonly (string Value, string Name)[] ImageTypeChoices = {
            ("Primary", "Primary — 主图 / 海报（poster）"),
            ("Backdrop", "Backdrop — 背景图 / 横图（landscape）"),
            ("Logo", "Logo — 片名 Logo（clearlogo）"),
            ("Art", "Art — 艺术图（clearart）"),
            ("Banner", "Banner — 横幅（banner）"),
            ("Thumb", "Thumb — 缩略图（thumb）"),
            ("Disc", "Disc — 光盘图（disc）"),
            ("Box", "Box — 包装盒正面（box）"),
            ("BoxRear", "BoxRear — 包装盒背面"),
            ("Screenshot", "Screenshot — 截图（screenshot）"),
            ("Menu", "Menu — 菜单图（menu）"),
            ("Chapter", "Chapter — 章节图（chapter）"),
            ("Thumbnail", "Thumbnail — 缩略图（thumbnail）"),
            ("LogoLight", "LogoLight — 亮色 Logo"),
            ("LogoLightColor", "LogoLightColor — 彩色 Logo")
        };

        public override string EditorTitle => "图片语言优先级";

        public override string EditorDescription => "刮削图片时识别当前图片的文字语言，按「候选图片优先级顺序」自动寻找并替换为优先级更高的候选图片（如优先简体中文，没有时回落到媒体原语言）。支持海报、背景图、Logo、横幅等图片类别。";

        [DisplayName("启用图片语言优先级")]
        [Description("开启后，Emby 自动下载远程图片时识别图中文字语言，并把当前图片与远程候选按「候选图片优先级顺序」比较；存在优先级更高的候选时自动下载并替换。下方可勾选要检测的图片类别。")]
        public bool EnablePosterLanguageGuard { get; set; } = false;

        /// <summary>旧版配置兼容项，仅用于把旧配置迁移到 ImageTypes。</summary>
        [Browsable(false)]
        public bool IncludeBackdrop { get; set; } = false;

        [Browsable(false)] public List<EditorSelectOption> RecognitionModeList { get; set; } = new();

        [DisplayName("识别模式")]
        [Description("仅本地 OCR：只用本地 OCR 服务，速度最快、不需要大模型。本地 OCR + 大模型复核：先用本地 OCR，文字语言不确定或置信度不足时再让大模型判断。仅大模型：跳过本地 OCR，直接让大模型识别（较慢）。")]
        [Editor(typeof(EditorSelectSingle), typeof(EditorBase))]
        [SelectItemsSource(nameof(RecognitionModeList))]
        public string RecognitionMode { get; set; } = nameof(RecognitionModeOption.LocalWithVlmFallback);

        [Browsable(false)] public List<EditorSelectOption> ImageTypeList { get; set; } = new();

        [DisplayName("检测的图片类别")]
        [Description("选择要检测并按语言优先级自动替换的图片类别，可多选；不选则默认只检测主图（Primary）。例如海报选 Primary，背景横图选 Backdrop，片名 Logo 选 Logo，横幅选 Banner。")]
        [EditMultilSelect]
        [SelectItemsSource(nameof(ImageTypeList))]
        public string ImageTypes { get; set; } = string.Empty;

        [DisplayName("Logo 优先亮色（白色文字）")]
        [Description("默认开启。针对 Logo / LogoLight / LogoLightColor：识别时先把透明底 Logo 按文字明暗合成到黑/白对比底，避免白色文字因默认白底而识别不出；比较候选时语言优先级相同则优先白色/亮色文字；原图是深色 Logo 时，也会在不降低语言优先级的前提下换成同优先级的亮色 Logo。")]
        public bool PreferLightLogo { get; set; } = true;

        [DisplayName("候选图片优先级顺序")]
        [Description("从高到低排列，逗号或 - 分隔。可用：Simplified(简体中文)、OriginalLanguage(与媒体原语言相同的图片)、UnknownChinese(未标注简繁的中文)、English(英语)、NoLanguage(未标注语言)、Other(其他语言)、Traditional(繁体中文)。当前图片不是最高优先级时，会按此顺序寻找并替换为更靠前的候选；留空使用默认顺序。")]
        public string PriorityOrder { get; set; } = DefaultPriorityOrder;

        [DisplayName("最多检查候选数量")]
        [Description("每张图片换图时最多下载并识别多少张候选图片，默认 5。")]
        [MinValue(1)]
        [MaxValue(12)]
        [Required]
        public int MaxCandidatesToCheck { get; set; } = 5;

        [DisplayName("识别不出文字时，也换用候选图片（兜底）")]
        [Description("默认关闭。开启后，如果没找到能明确判断语言的更高优先级候选，但存在识别不出文字、语言标注优先级更高的候选，会换用其中第一张兜底；关闭则保留原图。注意：这类候选仍可能是繁体艺术字，只是程序看不出来。")]
        public bool AllowUnknownCandidate { get; set; } = false;

        [Browsable(false)] public List<EditorSelectOption> LowConfidenceActionList { get; set; } = new();

        [DisplayName("低置信度处理")]
        [Description("文字识别置信度低于「自动替换置信度阈值」或结果无法判定时的动作：默认保留原图仅记录日志；选择「尝试换用更高优先级候选」时会继续按优先级寻找更合适的候选。")]
        [Editor(typeof(EditorSelectSingle), typeof(EditorBase))]
        [SelectItemsSource(nameof(LowConfidenceActionList))]
        public string LowConfidenceAction { get; set; } = nameof(LowConfidenceActionOption.KeepOriginal);

        [DisplayName("OCR 文字置信度下限(%)")]
        [Description("OCR 文本行置信度低于该百分比的行不参与语言判定，默认 70。")]
        [MinValue(10)]
        [MaxValue(99)]
        [Required]
        public int TextConfidence { get; set; } = 70;

        [DisplayName("判定置信度阈值(%)")]
        [Description("识别置信度低于该值视为“不确定”，交给大模型复核；默认 78。")]
        [MinValue(10)]
        [MaxValue(99)]
        [Required]
        public int DecisionConfidence { get; set; } = 78;

        [DisplayName("自动替换置信度阈值(%)")]
        [Description("文字识别置信度达到该值才会自动按优先级替换；艺术花字/变形字通常置信度偏低，低于该值时按「低置信度处理」执行。无文字（textless）图片识别为无文字后直接按优先级比较。默认 85。")]
        [MinValue(10)]
        [MaxValue(99)]
        [Required]
        public int ArtFontConfidence { get; set; } = 85;

        [DisplayName("本地 OCR 地址")]
        [Description("RapidOCR 服务地址，默认 http://127.0.0.1:18765。留空时不使用本地 OCR（可配合“仅大模型”模式）。")]
        public string SidecarBaseUrl { get; set; } = "http://127.0.0.1:18765";

        [DisplayName("本地 OCR 超时(秒)")]
        [Description("单张图片本地 OCR 请求超时，默认 15 秒。")]
        [MinValue(3)]
        [MaxValue(120)]
        [Required]
        public int OcrTimeoutSeconds { get; set; } = 15;

        [DisplayName("最大并发识别数")]
        [Description("同时进行的图片识别请求上限，默认 1。sidecar 本地 OCR 为单并发，调大可能导致 503 忙碌重试。")]
        [MinValue(1)]
        [MaxValue(4)]
        [Required]
        public int MaxConcurrentRequests { get; set; } = 1;

        [Browsable(false)] public List<EditorSelectOption> VlmProviderList { get; set; } = new();

        [DisplayName("大模型服务类型")]
        [Description("选择用哪种大模型来看图：本地 Ollama，或支持图片输入的 OpenAI 兼容接口；不需要大模型时选“不启用”。")]
        [Editor(typeof(EditorSelectSingle), typeof(EditorBase))]
        [SelectItemsSource(nameof(VlmProviderList))]
        public string VlmProvider { get; set; } = nameof(VlmProviderOption.None);

        [VisibleCondition(nameof(VlmProvider), ValueCondition.IsEqual, nameof(VlmProviderOption.Ollama))]
        [DisplayName("Ollama 地址")]
        [Description("本地 Ollama 服务地址，默认 http://127.0.0.1:11434。")]
        public string OllamaBaseUrl { get; set; } = "http://127.0.0.1:11434";

        [VisibleCondition(nameof(VlmProvider), ValueCondition.IsEqual, nameof(VlmProviderOption.Ollama))]
        [DisplayName("Ollama 模型")]
        [Description("需支持图片输入，例如 qwen3-vl:2b-instruct。纯 CPU 服务器建议先试 2B 版本，模型越大越慢。")]
        public string OllamaModel { get; set; } = "qwen3-vl:8b";

        [VisibleCondition(nameof(VlmProvider), ValueCondition.IsEqual, nameof(VlmProviderOption.OpenAiCompatible))]
        [DisplayName("OpenAI 兼容接口地址")]
        [Description("例如 https://api.example.com/v1 或网关地址；会自动补全 /chat/completions。")]
        public string OpenAiBaseUrl { get; set; } = string.Empty;

        [VisibleCondition(nameof(VlmProvider), ValueCondition.IsEqual, nameof(VlmProviderOption.OpenAiCompatible))]
        [DisplayName("OpenAI 兼容模型")]
        [Description("需支持图片输入（image_url / data URI）。")]
        public string OpenAiModel { get; set; } = string.Empty;

        [VisibleCondition(nameof(VlmProvider), ValueCondition.IsEqual, nameof(VlmProviderOption.OpenAiCompatible))]
        [DisplayName("OpenAI 兼容接口密钥")]
        [Description("作为 Authorization: Bearer 发送；留空则不发送。")]
        public string OpenAiApiKey { get; set; } = string.Empty;

        [VisibleCondition(nameof(VlmProvider), ValueCondition.IsNotEqual, nameof(VlmProviderOption.None))]
        [DisplayName("大模型超时(秒)")]
        [Description("单张图片大模型请求超时，默认 45 秒；纯 CPU 运行本地视觉模型时可适当调大（最大 240 秒）。")]
        [MinValue(5)]
        [MaxValue(240)]
        [Required]
        public int VlmTimeoutSeconds { get; set; } = 45;

        [VisibleCondition(nameof(VlmProvider), ValueCondition.IsNotEqual, nameof(VlmProviderOption.None))]
        [DisplayName("大模型提示词")]
        [Description("留空使用内置提示词（会自动附带从 NFO 读取的参考片名）。自定义时请让模型返回 JSON：{\"title\":\"...\",\"script\":\"zh-Hans|zh-Hant|en|ja|ko|latin|other|textless|unknown\",\"confidence\":0.0~1.0}。")]
        [EditMultiline(4)]
        public string VlmPrompt { get; set; } = string.Empty;

        public void Initialize() {
            RecognitionModeList.Clear();
            RecognitionModeList.Add(new EditorSelectOption {
                Value = nameof(RecognitionModeOption.LocalOnly),
                Name = "仅本地 OCR",
                IsEnabled = true
            });
            RecognitionModeList.Add(new EditorSelectOption {
                Value = nameof(RecognitionModeOption.LocalWithVlmFallback),
                Name = "本地 OCR + 大模型复核",
                IsEnabled = true
            });
            RecognitionModeList.Add(new EditorSelectOption {
                Value = nameof(RecognitionModeOption.VlmOnly),
                Name = "仅大模型",
                IsEnabled = true
            });

            ImageTypeList.Clear();
            foreach (var choice in ImageTypeChoices)
                ImageTypeList.Add(new EditorSelectOption {
                    Value = choice.Value,
                    Name = choice.Name,
                    IsEnabled = true
                });

            LowConfidenceActionList.Clear();
            LowConfidenceActionList.Add(new EditorSelectOption {
                Value = nameof(LowConfidenceActionOption.KeepOriginal),
                Name = "保留原图（仅记录日志）",
                IsEnabled = true
            });
            LowConfidenceActionList.Add(new EditorSelectOption {
                Value = nameof(LowConfidenceActionOption.ReplaceAsSuspectedTraditional),
                Name = "尝试换用更高优先级候选",
                IsEnabled = true
            });

            VlmProviderList.Clear();
            VlmProviderList.Add(new EditorSelectOption {
                Value = nameof(VlmProviderOption.None),
                Name = "不启用",
                IsEnabled = true
            });
            VlmProviderList.Add(new EditorSelectOption {
                Value = nameof(VlmProviderOption.Ollama),
                Name = "本地 Ollama",
                IsEnabled = true
            });
            VlmProviderList.Add(new EditorSelectOption {
                Value = nameof(VlmProviderOption.OpenAiCompatible),
                Name = "OpenAI 兼容接口",
                IsEnabled = true
            });

            Normalize();
        }

        /// <summary>
        ///     把反序列化/手工编辑得到的值收敛到合法范围，供界面和运行时共用。
        /// </summary>
        public void Normalize() {
            RecognitionMode = NormalizeEnumValue(RecognitionMode, RecognitionModeOption.LocalWithVlmFallback,
                nameof(RecognitionModeOption.LocalOnly), nameof(RecognitionModeOption.LocalWithVlmFallback),
                nameof(RecognitionModeOption.VlmOnly));
            LowConfidenceAction = NormalizeEnumValue(LowConfidenceAction, LowConfidenceActionOption.KeepOriginal,
                nameof(LowConfidenceActionOption.KeepOriginal),
                nameof(LowConfidenceActionOption.ReplaceAsSuspectedTraditional));
            VlmProvider = NormalizeEnumValue(VlmProvider, VlmProviderOption.None,
                nameof(VlmProviderOption.None), nameof(VlmProviderOption.Ollama),
                nameof(VlmProviderOption.OpenAiCompatible));

            ImageTypes = NormalizeImageTypes(ImageTypes, IncludeBackdrop);
            IncludeBackdrop = false;

            MaxCandidatesToCheck = Clamp(MaxCandidatesToCheck, 1, 12);
            TextConfidence = Clamp(TextConfidence, 10, 99);
            DecisionConfidence = Clamp(DecisionConfidence, 10, 99);
            ArtFontConfidence = Clamp(ArtFontConfidence, 10, 99);
            OcrTimeoutSeconds = Clamp(OcrTimeoutSeconds, 3, 120);
            MaxConcurrentRequests = Clamp(MaxConcurrentRequests, 1, 4);
            VlmTimeoutSeconds = Clamp(VlmTimeoutSeconds, 5, 240);

            SidecarBaseUrl = (SidecarBaseUrl ?? string.Empty).Trim();
            OllamaBaseUrl = (OllamaBaseUrl ?? string.Empty).Trim();
            OllamaModel = (OllamaModel ?? string.Empty).Trim();
            OpenAiBaseUrl = (OpenAiBaseUrl ?? string.Empty).Trim();
            OpenAiModel = (OpenAiModel ?? string.Empty).Trim();
            OpenAiApiKey = (OpenAiApiKey ?? string.Empty).Trim();
            VlmPrompt = VlmPrompt ?? string.Empty;
            if (string.IsNullOrWhiteSpace(PriorityOrder)) PriorityOrder = DefaultPriorityOrder;
        }

        /// <summary>解析当前勾选的图片类别；无有效项时回退为 Primary（旧配置则按 IncludeBackdrop 迁移）。</summary>
        public HashSet<ImageType> GetSelectedImageTypes() {
            var result = new HashSet<ImageType>();
            foreach (var token in (ImageTypes ?? string.Empty).Split(
                         new[] { ',', ';', '，', '；', ' ', '\t', '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries)) {
                if (Enum.TryParse<ImageType>(token.Trim(), true, out var imageType)) result.Add(imageType);
            }

            if (result.Count == 0) {
                if (string.IsNullOrWhiteSpace(ImageTypes) && IncludeBackdrop) {
                    result.Add(ImageType.Primary);
                    result.Add(ImageType.Backdrop);
                }
                else {
                    result.Add(ImageType.Primary);
                }
            }

            return result;
        }

        private static string NormalizeImageTypes(string raw, bool legacyIncludeBackdrop) {
            var allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var choice in ImageTypeChoices) allowed[choice.Value] = choice.Value;

            var selected = new List<string>();
            foreach (var token in (raw ?? string.Empty).Split(
                         new[] { ',', ';', '，', '；', ' ', '\t', '\r', '\n' },
                         StringSplitOptions.RemoveEmptyEntries)) {
                var value = token.Trim();
                if (!allowed.TryGetValue(value, out var canonical)) continue;
                if (!selected.Contains(canonical, StringComparer.OrdinalIgnoreCase)) selected.Add(canonical);
            }

            if (selected.Count == 0) {
                if (string.IsNullOrWhiteSpace(raw) && legacyIncludeBackdrop) return "Primary,Backdrop";
                return DefaultImageTypes;
            }

            return string.Join(",", selected);
        }

        private static string NormalizeEnumValue(string raw, Enum fallback, params string[] allowedValues) {
            if (string.IsNullOrWhiteSpace(raw)) return fallback.ToString();
            var trimmed = raw.Trim();
            foreach (var allowed in allowedValues)
                if (string.Equals(allowed, trimmed, StringComparison.OrdinalIgnoreCase))
                    return allowed;

            return fallback.ToString();
        }

        private static int Clamp(int value, int min, int max) {
            return value < min ? min : value > max ? max : value;
        }

        /// <summary>供元数据页构建嵌套编辑器时重置根容器，实际分组由 MetaDataOptions 完成。</summary>
        public override IEditObjectContainer CreateEditContainer() {
            return base.CreateEditContainer();
        }
    }
}
