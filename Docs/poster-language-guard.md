# 图片语言优先级（PosterLanguageGuard）

刮削图片时识别当前图片的文字语言，按用户配置的「候选图片优先级顺序」从远程候选图片中挑选优先级更高的图片替换当前图片。默认顺序为「简体中文 → 媒体原语言 → 未标注简繁的中文 → 英语 → 未标注语言 → 其他语言 → 繁体中文」，因此既能把繁体海报换成简体，也能把英文/日文/无字图片换成优先级更高的候选。支持海报/主图、背景图、片名 Logo、横幅、缩略图等 Emby 全部图片类别（可多选）。

## 1. 工作流程

```
Emby 刮削 (ItemImageProvider.DownloadImage / DownloadBackdrops / 其它图片类型)
        │  provider.GetImageResponse(url) → Stream
        ▼
ProviderManager.SaveImage(stream)  ← Harmony Prefix 拦截（PosterLanguageGuard）
        │
        ├─ 0. 读取当前媒体的 .nfo：得到简体中文 title 与 originaltitle 作为参考片名
        ├─ 1. 读取原图字节（内存缓冲，失败/异常一律回退保存原图）
        ├─ 2. 识别当前图片（本地 OCR sidecar，必要时大模型复核），并用文字脚本映射当前语言桶：
        │       zh-Hans → Simplified；zh-Hant → Traditional；无文字 → NoLanguage
        │       en → English（媒体原语言为 en 时为 OriginalLanguage）
        │       ja / ko → 与媒体原语言一致时 OriginalLanguage，否则 Other
        │       拉丁字母（本地 OCR 只能识别到拉丁脚本）→ 媒体原语言是拉丁文字语言（英/法/德/西/葡/意等）时归 OriginalLanguage，否则归 English
        │       西里尔/阿拉伯/天城文/泰文/希伯来/希腊 → 与媒体原语言脚本族一致时 OriginalLanguage，否则 Other
        │       unknown → UnknownChinese（中文片名/艺术花字常用；低置信度按低置信度策略）
        │     当前图片已是优先级最高的语言桶（rank=0）→ 直接保留，不再请求候选
        ├─ 3. 决策 Decide()
        │     识别置信度 ≥ ArtFontConfidence → 尝试按优先级换图（无文字 textless 达到 DecisionConfidence 即直接比较）
        │     低于阈值或 unknown，且低置信度策略=尝试换用更高优先级候选 → 尝试换图
        │     否则 → 保留原图
        └─ 4. 换图：拉取该图片类别全部语言的候选 → 按 PriorityOrder 与理论最好名次排序
              预筛理论名次不可能优于当前图片的候选 → 逐张下载 + 识别 → 映射实际语言桶
              检查候选时记录“当前最优”的实际名次（命中 rank=0 最高优先级才提前停止），
              而不是遇到第一张“略优于原图”的候选就立刻返回；若没有明确更优候选，再按中文兜底 → 其它语言兜底返回
```

要点：

- **挂点**：`Emby.Providers.Manager.ProviderManager.SaveImage(BaseItem, LibraryOptions, Stream, ReadOnlyMemory<char>, ImageType, int?, long[], IDirectoryService, bool, CancellationToken)`。自动刷新有两条路径：① `ItemImageProvider.DownloadImage` / `DownloadBackdrops` 直接调用并传 `updateImageCache=false`；② Emby 4.10 默认延迟缓存图片，刷新只记远程 URL，客户端首次取图时由 `LibraryManager.ConvertImageToLocal` 调用同一重载并传 `updateImageCache=true`。补丁额外给 `LibraryManager.ConvertImageToLocal` 挂前缀/后缀标记，因此能区分“自动延迟缓存”（仍做语言检测）与“手动选图/上传”（`RemoteImageService.DownloadRemoteImage`、`ImageService.PostItemImage`、`UpdateItemImageFromUrl`，传 `updateImageCache=true` 且不经过 `ConvertImageToLocal`，直接放行，**不再拦截替换用户手动选择的图片**）。
- **不再给 URL 重载打“跳过”标记**：之前用 AsyncLocal 在 `SaveImage(url ...)` 上置位跳过，结果该标记随 ExecutionContext 泄漏到整个刷新异步链，导致真正保存海报的 `SaveImage(stream)` 也被跳过（日志诊断为 `skipGuard=True`）。已移除 URL 重载的前缀/后缀。
- **防递归**：内部回存/替换时用线程级 `skipGuard` 放行，且只在调用 `SaveImage` 的那段同步代码内置位、返回 Task 后立即还原，不跨 await 保留。
- **候选池**：调用 `IProviderManager.GetAvailableRemoteImages(..., IncludeAllLanguages=true, ImageType=type)`，并在调用期间设置 `OriginalPoster.BypassOriginalLanguage`，避免原语言海报开关把候选池过滤成单一语言。
- **防循环/去重**：内部回存/替换由 `SkipGuard` 防止递归；候选去重只在单次换图流程内进行（`itemId|type|url` 不再做成进程级永久记录，避免后续刷新/手动选图时所有候选都被当成“已尝试”而跳过）。与原图字节哈希相同的候选直接跳过。
- **范围**：仅 Movie / Series / Season / Episode；默认只处理 `ImageType.Primary`，可在设置里多选要处理的图片类别（`ImageTypes`，如 `Primary,Backdrop,Logo,Banner`）；`generatedFromItemIds` 非空的动态生成图跳过。
- **Logo 亮色优先**（`PreferLightLogo`，默认开启，针对 `Logo` / `LogoLight` / `LogoLightColor`）：
  - 透明底 PNG Logo 先解析 alpha 和前景文字亮度，按文字明暗合成到对比底（白色/亮色文字合成到黑底，黑色文字合成到白底）再送 OCR，避免 sidecar 默认合到白底导致白色文字识别为 `unknown`。
  - 候选比较时语言优先级仍然优先；**语言优先级相同**时优先前景文字更亮的候选（白色 > 中性色 > 深色）；原图是深色/中性色 Logo 时，允许在不降低语言优先级的前提下换成同优先级的亮色 Logo。
  - 不透明 Logo 通过四周边缘估算底色、再统计与底色差异明显的文字像素亮度；非 PNG 或无法判断的 Logo 只跳过亮色比较，不影响语言优先级逻辑。
- **NFO 参考片名**：`PosterReferenceTitleResolver` 读取 `<title>` 与 `<originaltitle>`（找不到时回退 `item.Name` / `item.OriginalTitle`）。按 Emby 实际 `BaseItem.Path` 与媒体目录布局兼容以下位置：
  - **电影**：`item.Path` 通常是视频文件 → 同目录、与视频同名的 `<视频名>.nfo`；兼容 `movie.nfo`；若 `item.Path` 是目录（如 BDMV 文件夹电影），依次查找 `movie.nfo`、目录内视频同名 `.nfo`、首个 `.nfo`（跳过 `index.nfo`）。
  - **剧集（Series）**：`item.Path` 是剧集根目录 → 根目录 `tvshow.nfo` / `series.nfo`。
  - **季（Season）**：`item.Path` 是季目录 → `season.nfo`，缺失时回退到父目录 `tvshow.nfo`。
  - **单集（Episode）**：`item.Path` 是视频文件 → 同目录、同集视频同名 `.nfo`；缺失时依次回退到季目录 `season.nfo`、剧集根目录 `tvshow.nfo`。
  - `title` 始终按简体标准片名使用：
  - 存在简体中文片名时，传给本地 OCR 的 `hint` 强制为 `zh`（不再受媒体原语言为 `ko`/`ja` 影响；`hint=zh` 允许单字证据、只对 `hint=ko/ja` 做否决），大模型提示词也会附带该参考片名；
  - 模型识别出的标题与片名不一致或 OCR 置信度低时，用内置 OpenCC `TSCharacters` 简繁字表做比对（资源 `Resources/PosterLanguage/TSCharacters.txt`），命中时覆盖为简体/繁体并将置信度提升到 0.93（source 追加 `+title-match`）；只有 NFO 参考片名包含汉字且识别标题包含汉字时才做这项比对（如果 NFO 的 title 实际是英文/原语言片名，不会把英文海报误判为简体）；已明确识别为日文/韩文的标题也不会被中文片名比对覆盖；
  - `originaltitle` 作为辅助信息参与大模型提示词/日志，不直接作为简体判定标准（原语言片名可能是繁体或外文）。

## 2. 识别引擎协议

### 2.1 本地 OCR sidecar（RapidOCR PP-OCRv6 + OpenCC 简繁字表）

服务器上已有的部署位置：`/home/hwinzniej/ProgramFiles/PosterOcrSidecar`（独立 docker compose 项目 `mik-poster-ocr`，仅监听 `127.0.0.1:18765`；Emby 使用 `network_mode: host`，可直接访问 `127.0.0.1`）。仓库内同步了一份源码参考：`Sidecar/PosterOcr/`。

- `GET /healthz` → `{"status":"ok","local":"pp-ocrv6-small","cloud_configured":false,"protocol":1}`
- `POST /v1/classify?mode=local&text_confidence=0.70&decision_confidence=0.78&hint=zh`
  - 请求体：图片原始字节（JPEG / PNG / WebP，≤ 8 MiB）
  - 响应：`{"script":"zh-Hans","confidence":0.93,"source":"local","title":"龙门飞甲"}`；`title` 为可选字段（新版 sidecar 返回 OCR 读到的标题原文，即使置信度低于阈值也返回，供插件与 NFO 片名比对；旧版 sidecar 不返回该字段，插件仍可工作）
  - `script` 取值：`unknown`、`textless`、`zh-Hans`、`zh-Hant`、`en`、`latin`、`ja`、`ko`、`cyrillic`、`arabic`、`devanagari`、`thai`、`hebrew`、`greek`
  - `hint` 仅允许 `[A-Za-z0-9_-]{0,32}`，仅用于帮助中文简繁判定：sidecar 对 `hint=ja/ko` 的汉字标题会直接返回 `unknown`，而韩剧/日剧在 TMDB 上常配简体/繁体中文海报，因此插件只对中文语言标记（`zh*`/`cn`/`tw`/`hk`/`chs`/`cht` 等）或 **NFO 中有简体中文片名** 时传 `hint=zh`，否则再取媒体原语言标记；其它语言（如媒体原语言 `ko`）不带 `hint`，由 OCR 按图中字形判定简繁
  - **外文大字 + 中文小字双语标题**：`title_lines` 除了保留与主标题 prominence 相近的行，还会保留主标题附近（纵向距离 ≤ 0.20）、字高不低于主标题 40% 且 prominence 不低于主标题 32% 的可见汉字行；当主标题是外文脚本（拉丁/韩文/日文/西里尔等）而可见汉字行能明确判出简体或繁体时，优先采信汉字脚本（简繁冲突仍返回 `unknown`）。单行内同时含外文与 ≥2 个有简繁区分度的汉字时也优先判为简体/繁体；汉字太小或离主标题太远（如底部演职员表）仍忽略
  - 并发：sidecar 本地 OCR 槽位为单并发，等待超过 2 秒返回 `503 OCR service is busy`；插件侧有并发闸门 + 最多 3 次重试（300ms / 600ms 退避）
- 插件只使用 `mode=local`；sidecar 内置的 Gemini `local-cloud/cloud` 模式不启用，大模型回退由插件侧统一处理（Ollama / OpenAI 兼容接口）。

### 2.2 大模型识别（本地 OCR 复核 / 仅大模型模式）

- `RecognitionMode=LocalOnly`：不调用大模型，设置页隐藏“大模型识别”区域。
- `RecognitionMode=LocalWithVlmFallback`：本地 OCR 结果非 decisive（`unknown` 或置信度低于 `DecisionConfidence`，典型是艺术花字）时调用大模型复核。
- `RecognitionMode=VlmOnly`：跳过本地 OCR，直接用大模型识别；设置页隐藏“本地 OCR 服务”区域。

接口：

- **Ollama**：`POST {OllamaBaseUrl}/api/chat`，`stream:false, format:"json"`，`messages[0].images=[base64]`
- **OpenAI 兼容**：`POST {OpenAiBaseUrl}/chat/completions`，`messages[0].content=[{type:text},{type:image_url,image_url:url=data:image/jpeg;base64,...}]`，`Authorization: Bearer {OpenAiApiKey}`；若网关因非流式报错且响应体包含 `stream` 字样，自动改用 `stream:true` 并以 SSE 解析
- 模型需返回 JSON：`{"title":"...","script":"zh-Hans|zh-Hant|en|ja|ko|latin|other|textless|unknown","confidence":0.0~1.0}`
- 默认提示词要求只读海报主标题、仅在有明确简繁差异字形时才回答 `zh-Hans` / `zh-Hant`、不确定则 `unknown`；若 NFO 中有参考片名会附加到提示词中帮助定位主标题（要求模型按图中实际字形判断并原样返回 title）；可在设置中自定义提示词

## 3. 判定与阈值

| 设置项 | 默认值 | 说明 |
| --- | --- | --- |
| `TextConfidence` | 70 (%) | 传给 sidecar 的 `text_confidence`：OCR 文本行置信度低于该值的行不参与判定 |
| `DecisionConfidence` | 78 (%) | 判定置信度下限：低于该值视为“不确定”，触发大模型复核（若启用） |
| `ArtFontConfidence` | 85 (%) | **自动替换置信度阈值**：识别置信度 ≥ 该值才自动按语言优先级尝试换图；低于该值或 `unknown` 时按「低置信度处理」执行。无文字（textless）图片不受该阈值限制，识别为无文字且置信度 ≥ `DecisionConfidence` 即按语言桶比较 |
| `LowConfidenceAction` | `KeepOriginal` | `KeepOriginal`：保留原图仅记日志；`ReplaceAsSuspectedTraditional`（界面显示“尝试换用更高优先级候选”）：仍按当前图片的语言桶寻找更高优先级候选 |

## 4. 候选优先级与回退顺序

`PriorityOrder`：逗号/分号/`-`/`>`/空格分隔，从高到低。可用 token（大小写不敏感）：

| token | 含义 | 语言标记示例 |
| --- | --- | --- |
| `Simplified`（简体 / 简体中文） | 简体中文 | `zh-CN`、`zh-SG`、`zh-Hans`、`chs` |
| `Traditional`（繁体 / 繁体中文） | 繁体中文 | `zh-TW`、`zh-HK`、`zh-MO`、`zh-Hant`、`cht` |
| `UnknownChinese`（中文 / 未标注简繁的中文） | 只标了 `zh` / `zho` / `chi` / `yue` 的中文 | `zh`、`zho`、`chi`、`yue` |
| `OriginalLanguage`（原语言） | 与媒体原语言相同的非中文候选（按主语言子标签匹配，如媒体 `ja` 匹配候选 `ja` / `ja-JP`） | `ja`、`ko` 等（由媒体原语言决定） |
| `English`（英语） | 英语 | `en`、`en-US` |
| `NoLanguage`（未标注语言） | 候选没有语言标记 / 图片识别为无文字 | 空 |
| `Other`（其他语言） | 以上都不属于 | `ko`、`fr` 等 |

默认顺序：`Simplified,OriginalLanguage,UnknownChinese,English,NoLanguage,Other,Traditional`，即优先简体中文；没有简体中文候选时回落到媒体原语言图片，再按其它语言、最后繁体中文兜底。
未出现在配置里的桶会按默认顺序追加到末尾，未知 token 忽略，因此不会丢候选。中文候选/图片始终优先按简繁归入 `Simplified` / `Traditional` / `UnknownChinese`，不会因为媒体原语言是中文而覆盖简繁分桶。

**当前图片的语言桶**由识别脚本映射：`zh-Hans → Simplified`、`zh-Hant → Traditional`、`textless → NoLanguage`、`en → English/OriginalLanguage`、`ja/ko → OriginalLanguage（原语言匹配时）或 Other`、`unknown → UnknownChinese`；“其他语言”按文字脚本族判断：拉丁字母脚本在媒体原语言为拉丁文字语言（英/法/德/西/葡/意等）时归 `OriginalLanguage`（否则按 `English`），西里尔/阿拉伯/天城文/泰文/希伯来/希腊脚本与媒体原语言脚本族一致时归 `OriginalLanguage`，否则归 `Other`。本地 OCR 只识别文字脚本、无法区分英/法/德等具体语种；候选图片若带有明确语言标注，会优先按候选标注语言归类。`OriginalLanguage` 匹配按主语言子标签并兼容 ISO 639-2/3 代码（如 `jpn`→`ja`、`ger`/`deu`→`de`），媒体 `ja` 匹配 `ja`/`ja-JP`。

候选识别时的 `hint` 使用**候选自身的语言标注**：中文标记（`zh*`/`cn`/`tw`/`hk`/`chs`/`cht` 等）统一传 `zh`；其它标记（`ko`/`ja`/`en`/`xx` 等）原样传递。这样外文花字海报（OCR 读不出文字）会得到 `unknown` 而被跳过，不会因为 `textless` 被当成无字好图选上。

候选排序：先按**理论最好名次**（`PotentialRankOf`，中文标注候选按可能识别为简体计算），再按标注语言桶顺序，最后按 `Width×Height` 降序 → `CommunityRating` 降序 → `VoteCount` 降序 → `ProviderName`。这样 TMDB 上统一标为 `zh` 的简体中文海报会排在韩语/日语等原语言候选之前，不会还没轮到就被原语言海报截胡。

候选筛选：下载前先按候选语言标注计算理论最好名次（中文候选按可能实际识别为简体计算，任意候选按可能识别为无文字计算），理论名次不优于当前图片的直接跳过，不占用 `MaxCandidatesToCheck` 次数。逐张下载（优先用候选所属 provider 的 `GetImageResponse`，失败再用 Emby HttpClient 直连），字节哈希与原图相同则跳过；识别结果（同样先经过 NFO 片名比对）映射为实际语言桶，**实际名次严格高于当前图片**才进入候选比较：
- `zh-Hans` → `Simplified`
- `zh-Hant` → `Traditional`（默认顺序下不会优于其它桶，通常跳过；若自定义顺序把 Traditional 放前面则按配置）
- `en` / `ja` / `ko` / `textless` / `latin` / `cyrillic` / `arabic` 等其它脚本 → 按上表映射为对应桶后比较名次
- `unknown` → 若候选语言标注为中文（`zh*`/`cn`/`zho` 等，TMDB 简繁海报都标 `zh`）：按候选语言标注分桶（如 `zh` → `UnknownChinese`、`zh-CN` → `Simplified`），作为中文兜底候选；其它语言标注的 `unknown` 仅在开启 `AllowUnknownCandidate`、原图语言已明确识别、且语言标注名次更高时作为最后兜底候选

在 `MaxCandidatesToCheck` 范围内选择**名次最高的有效候选**：明确识别出文字的候选优先（取实际名次最小者，命中 rank=0 立即停止）；没有明确候选时再返回中文兜底候选；最后才考虑 `AllowUnknownCandidate` 的非中文 unknown 兜底。**原图本身也是 `unknown`（识别不出文字）时，不允许用同样 `unknown` 的非中文候选仅凭语言标注去替换原图**，避免 OCR 失败的中文海报因为韩语/日语原语言标注被误换成外文海报。

最多检查 `MaxCandidatesToCheck`（默认 5）张候选。

## 5. 设置项总览（插件 → 元数据 标签页 → 图片语言优先级）

设置页已从独立“海报简繁”页签迁移到“元数据”页签底部（配置 JSON 从顶层 `PosterLanguage` 自动迁移到 `MetaData.PosterLanguage`，旧配置无需手动修改）。旧字段 `IncludeBackdrop=true` 会自动迁移为 `ImageTypes="Primary,Backdrop"`。

- 启用开关：`EnablePosterLanguageGuard`；关闭时隐藏下方所有区域
- 基础设置：`RecognitionMode`（`LocalOnly` 仅本地 OCR / `LocalWithVlmFallback` 本地 OCR + 大模型复核 / `VlmOnly` 仅大模型）、`ImageTypes`（多选：Primary/Backdrop/Logo/Art/Banner/Thumb/Disc/Box/BoxRear/Screenshot/Menu/Chapter/Thumbnail/LogoLight/LogoLightColor，默认 `Primary`）、`PreferLightLogo`（Logo 优先亮色/白色文字，默认开启）、`PriorityOrder`、`MaxCandidatesToCheck`、`AllowUnknownCandidate`（界面文案“识别不出文字时，也换用候选图片（兜底）”）、`LowConfidenceAction`、`TextConfidence`、`DecisionConfidence`、`ArtFontConfidence`
- 本地 OCR 服务（`VlmOnly` 模式隐藏）：`SidecarBaseUrl`（默认 `http://127.0.0.1:18765`）、`OcrTimeoutSeconds`、`MaxConcurrentRequests`
- 大模型识别（`LocalOnly` 模式隐藏）：`VlmProvider`（`None` / `Ollama` / `OpenAiCompatible`）、`OllamaBaseUrl`、`OllamaModel`、`OpenAiBaseUrl`、`OpenAiModel`、`OpenAiApiKey`、`VlmTimeoutSeconds`、`VlmPrompt`；Ollama/OpenAI 字段随服务类型自动显示或隐藏

## 6. 日志

统一前缀 `海报简繁检测：`，Info 级别记录每次判定（item、imageType、script、confidence、source、当前语言桶/名次、动作、替换候选），Debug 级别记录被跳过的候选与回退原因；sidecar 不可用等传输错误 5 分钟内最多 Warn 一次，避免刷屏。

## 7. 部署步骤

1. sidecar（服务器已完成）：`/home/hwinzniej/ProgramFiles/PosterOcrSidecar` 下 `docker compose up -d --build`，确认 `curl http://127.0.0.1:18765/healthz` 返回 `status=ok`。若要让**本地 OCR 文字**也参与 NFO 片名比对（低置信度时按 OCR 读到的标题判断），需把最新版 `Sidecar/PosterOcr/app.py`、`classifier.py` 部署并重建 sidecar（响应新增可选 `title` 字段）；不更新时旧 sidecar 仍可正常工作，只是标题比对仅对 local 结果的 `title` 为空、由大模型返回的 `title` 生效。
2. 升级插件：`dotnet build MediaInfoKeeper.csproj -f net8.0 --no-restore`，将 `Build/bin/.../MediaInfoKeeper.dll` 放入 Emby 插件目录（`/home/hwinzniej/ProgramFiles/Emby/plugins/`）并重启 Emby。
3. 插件设置 → 元数据 → 图片语言优先级：勾选「启用图片语言优先级」，选择「检测的图片类别」；按识别模式填写本地 OCR 地址或大模型服务（Ollama 填 `http://127.0.0.1:11434` 与模型名，或填 OpenAI 兼容接口）。
4. 对一部旧片执行「刷新元数据 → 替换所有图片」即可验证：Emby 日志中出现 `海报简繁检测：` 记录，并带有“当前语言桶/rank”；若命中了 NFO 片名比对，判定来源会带 `+title-match`。
