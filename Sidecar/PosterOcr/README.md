# PosterOcrSidecar（海报文字识别 sidecar）

MediaInfoKeeper 的「图片语言优先级」使用的本地 OCR 服务：RapidOCR（PP-OCRv6）+ OpenCC 简繁字表判定。
纯 CPU 运行，独立 docker compose 项目，Emby 容器重建不受影响。

## 运行

```bash
cd Sidecar/PosterOcr
cp .env.example .env   # 按需修改端口/线程；GEMINI_* 可不填（插件侧大模型复核不依赖它）
docker compose up -d --build
docker compose ps
curl -s http://127.0.0.1:18765/healthz
# {"status":"ok","local":"pp-ocrv6-small","cloud_configured":false,"protocol":1}
```

默认仅监听 `127.0.0.1:18765`。Emby 使用 `network_mode: host` 或与 sidecar 同一 docker 网络时可直接访问。

## 接口（protocol 1）

| 方法 | 路径 | 说明 |
| --- | --- | --- |
| GET | `/healthz` | 健康检查，返回本地引擎名、是否配置云端、协议版本 |
| POST | `/v1/classify?mode=local&text_confidence=0.70&decision_confidence=0.78&hint=zh` | 请求体为图片原始字节（≤ 8 MiB） |

响应：`{"script":"zh-Hans","confidence":0.93,"source":"local","title":"龙门飞甲"}`（`title` 为可选字段，本地模式返回 OCR 读到的标题原文，即使置信度低于阈值也返回，供插件与 NFO 片名比对）

- `script`：`unknown`、`textless`、`zh-Hans`、`zh-Hant`、`en`、`latin`、`ja`、`ko`、`cyrillic`、`arabic`、`devanagari`、`thai`、`hebrew`、`greek`
- `title`：可选；OCR 选出的主标题行拼接文本（不含图片数据），旧版插件会忽略未知字段
- `hint`：`[A-Za-z0-9_-]{0,32}`，媒体原语言提示（如 `zh`、`ja`、`en`）
- 本地 OCR 单并发槽位，等待超过 2 秒返回 `503 OCR service is busy`
- 插件只使用 `mode=local`；`local-cloud` / `cloud` 为 sidecar 自带的 Gemini 复核模式，插件侧的大模型复核由插件直接调用 Ollama / OpenAI 兼容接口完成，不依赖 `GEMINI_API_KEY`

插件侧调用与阈值说明见 `Docs/poster-language-guard.md`。