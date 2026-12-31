import asyncio
import io
import json
import unittest
from unittest.mock import AsyncMock, patch

import httpx
from fastapi import HTTPException
from PIL import Image

from app import DEFAULT_MODEL, Gemini, ResultCache, app
from classifier import UNKNOWN


def jpeg():
    output = io.BytesIO()
    Image.new("RGB", (96, 128), "white").save(output, "JPEG")
    return output.getvalue()


class ApiTests(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.client = httpx.AsyncClient(transport=httpx.ASGITransport(app), base_url="http://test")
        self.addAsyncCleanup(self.client.aclose)
        app.state.cache = ResultCache(4)
        app.state.local_slot = asyncio.Lock()
        app.state.cloud_slot = asyncio.Lock()
        app.state.engine = object()
        app.state.gemini = AsyncMock(spec=Gemini)
        app.state.gemini.key = ""

    async def classify(self, mode="local", **parameters):
        return await self.client.post("/v1/classify", content=jpeg(), params={"mode": mode, **parameters})

    async def test_local_mode_caches_classification_without_contacting_cloud(self):
        with patch("app.local_classify", return_value=("zh-Hans", 0.94, "龙门飞甲")) as classify:
            for _ in range(2):
                response = await self.classify(hint="zh")
                self.assertEqual(response.json(), {
                    "script": "zh-Hans", "confidence": 0.94, "source": "local", "title": "龙门飞甲"
                })
            classify.assert_called_once()
        app.state.gemini.classify.assert_not_awaited()

    async def test_hybrid_retries_failed_cloud_without_caching_failure(self):
        app.state.gemini.classify.side_effect = [HTTPException(503), ("zh-Hant", 0.95)]
        with patch("app.local_classify", return_value=UNKNOWN):
            first = await self.classify("local-cloud", hint="zh")
            second = await self.classify("local-cloud", hint="zh")
        self.assertEqual(first.json(), {"script": "unknown", "confidence": 0.0, "source": "local"})
        self.assertEqual(second.json(), {"script": "zh-Hant", "confidence": 0.95, "source": "gemini"})
        self.assertEqual(app.state.gemini.classify.await_count, 2)

    async def test_cloud_mode_does_not_run_local_and_returns_error_if_unavailable(self):
        app.state.gemini.classify.side_effect = HTTPException(503)
        with patch("app.local_classify") as classify:
            response = await self.classify("cloud")
            classify.assert_not_called()
        self.assertEqual(response.status_code, 503)

    async def test_rejects_invalid_image_and_parameters(self):
        response = await self.client.post("/v1/classify", content=b"not an image")
        self.assertEqual(response.status_code, 400)
        response = await self.client.post("/v1/classify", content=b"")
        self.assertEqual(response.status_code, 400)
        self.assertEqual((await self.classify(text_confidence=1)).status_code, 422)
        self.assertEqual((await self.classify(hint="http://test.example")).status_code, 422)


class GeminiTests(unittest.IsolatedAsyncioTestCase):
    async def test_image_schema_and_transcription_validation(self):
        with patch.dict("os.environ", {"GEMINI_API_KEY": "test-key", "GEMINI_MODEL": ""}):
            gemini = Gemini()
        await gemini.client.aclose()
        scripts = iter(["zh-Hant", "zh-Hans"])

        def respond(request):
            self.assertEqual(request.url.host, "generativelanguage.googleapis.com")
            self.assertEqual(request.url.path, f"/v1beta/models/{DEFAULT_MODEL}:generateContent")
            self.assertEqual(request.headers["x-goog-api-key"], "test-key")
            self.assertNotIn("test-key", str(request.url))
            body = json.loads(request.content)
            self.assertEqual(body["contents"][0]["parts"][1]["inlineData"]["mimeType"], "image/jpeg")
            self.assertEqual(body["generationConfig"]["responseMimeType"], "application/json")
            self.assertIn("confidence", body["generationConfig"]["responseJsonSchema"]["required"])
            result = {"title": "龍門飛甲", "script": next(scripts), "confidence": 0.99}
            return httpx.Response(200, json={"candidates": [{"finishReason": "STOP", "content": {
                "parts": [{"text": json.dumps(result)}],
            }}]})

        async with httpx.AsyncClient(transport=httpx.MockTransport(respond)) as gemini.client:
            image = Image.new("RGB", (96, 128), "white")
            self.assertEqual(await gemini.classify(image, "zh", 0.7), ("zh-Hant", 0.96))
            self.assertEqual(await gemini.classify(image, "zh", 0.7), UNKNOWN)
