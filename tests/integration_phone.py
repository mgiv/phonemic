#!/usr/bin/env python3
"""End-to-end smoke test for camera frames, call recording, and clip saving."""
from __future__ import annotations

import argparse
import asyncio
import io
import json
import math
import ssl
import struct
import time
from pathlib import Path

import aiohttp
from PIL import Image, ImageDraw


def jpeg_frame(index: int) -> bytes:
    image = Image.new("RGB", (320, 180), (18, 26, 38))
    draw = ImageDraw.Draw(image)
    draw.rectangle((20 + index * 4, 40, 140 + index * 4, 140), fill=(61, 220, 151))
    buffer = io.BytesIO()
    image.save(buffer, format="JPEG", quality=80)
    return buffer.getvalue()


def tone(seconds: float) -> bytes:
    count = int(48000 * seconds)
    data = bytearray(count * 2)
    for i in range(count):
        struct.pack_into("<h", data, i * 2, int(8000 * math.sin(2 * math.pi * 440 * i / 48000)))
    return bytes(data)


async def run(base: str) -> None:
    context = ssl.create_default_context()
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE
    ws_url = base.replace("https://", "wss://").replace("http://", "ws://") + "/ws"

    async with aiohttp.ClientSession() as session:
        async with session.ws_connect(ws_url, ssl=context) as ws:
            await ws.send_json({"type": "hello", "sampleRate": 48000})
            await ws.send_json({"type": "camera", "enabled": True})
            for index in range(12):
                await ws.send_bytes(jpeg_frame(index))
                await asyncio.sleep(0.05)

            async with session.get(base + "/api/camera/snapshot.jpg", ssl=context) as response:
                assert response.status == 200, await response.text()
                assert response.headers["Content-Type"] == "image/jpeg"
                assert len(await response.read()) > 100

            async with session.post(base + "/api/record/start", ssl=context) as response:
                started = await response.json()
                assert started.get("running"), started

            audio = tone(1.0)
            for offset in range(0, len(audio), 1920):
                await ws.send_bytes(audio[offset:offset + 1920])
                await asyncio.sleep(0.02)

            async with session.post(base + "/api/record/stop", ssl=context) as response:
                stopped = await response.json()
                assert not stopped.get("running"), stopped
                recording = Path(stopped["lastPath"])
                assert recording.is_file() and recording.stat().st_size > 1000, recording

            async with session.post(base + "/api/clip?seconds=0.25", ssl=context) as response:
                clip_status = await response.json()
                clip = Path(clip_status["lastClipPath"])
                assert clip.is_file() and clip.stat().st_size > 500, clip

            await ws.send_json({"type": "camera", "enabled": False})
            await asyncio.sleep(0.2)

        async with session.get(base + "/status", ssl=context) as response:
            status = await response.json()
        assert status["camera"]["frames_received"] >= 10, status["camera"]
        assert status["camera"]["enabled"] is False, status["camera"]
        assert status["recording"]["bufferSeconds"] > 0.8, status["recording"]

    print(json.dumps({
        "camera_frames": status["camera"]["frames_received"],
        "recording": str(recording),
        "clip": str(clip),
        "buffer_seconds": status["recording"]["bufferSeconds"],
    }, indent=2))


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", default="http://127.0.0.1:8876")
    args = parser.parse_args()
    asyncio.run(run(args.url.rstrip("/")))


if __name__ == "__main__":
    main()
