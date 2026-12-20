#!/usr/bin/env python3
"""Protocol smoke test: stream a 440 Hz tone to a running Phonemic server.

Useful for checking the server, the dashboard meters and the WebSocket path
without a phone. Does not exercise getUserMedia or the browser audio worklet.

    python tests/fake_phone.py --url https://localhost:8765 --seconds 20
"""
from __future__ import annotations

import argparse
import asyncio
import json
import math
import ssl
import struct
import time

import aiohttp


async def run(url: str, seconds: float, amplitude: int) -> None:
    ctx = ssl.create_default_context()
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE

    base = url.rstrip("/")
    ws_url = base.replace("https://", "wss://").replace("http://", "ws://") + "/ws"

    async with aiohttp.ClientSession() as session:
        async with session.ws_connect(ws_url, ssl=ctx) as ws:
            await ws.send_str(json.dumps({"type": "hello", "sampleRate": 48000}))
            print(f"connected {ws_url}", flush=True)

            started = time.time()
            sent = 0
            phase = 0
            while time.time() - started < seconds:
                samples = 960
                frame = bytearray(samples * 2)
                for i in range(samples):
                    value = int(amplitude * math.sin(2 * math.pi * 440 * (phase + i) / 48000))
                    struct.pack_into("<h", frame, i * 2, value)
                await ws.send_bytes(bytes(frame))
                phase += samples
                sent += samples
                await asyncio.sleep(0.02)

            async with session.get(base + "/status", ssl=ctx) as response:
                status = await response.json()
            print(json.dumps(status, indent=2), flush=True)
            print(f"sent {sent / 48000:.1f}s of tone", flush=True)

        await asyncio.sleep(0.6)
        async with session.get(base + "/status", ssl=ctx) as response:
            after = await response.json()
        print("after disconnect:", json.dumps(after.get("clients")), flush=True)


def main() -> None:
    parser = argparse.ArgumentParser(description="Send a test tone to a running Phonemic server")
    parser.add_argument("--url", default="https://localhost:8765")
    parser.add_argument("--seconds", type=float, default=20)
    parser.add_argument("--amplitude", type=int, default=10000)
    args = parser.parse_args()
    asyncio.run(run(args.url, args.seconds, args.amplitude))


if __name__ == "__main__":
    main()
