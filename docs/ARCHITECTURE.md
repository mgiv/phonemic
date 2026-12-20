# Phonemic architecture

One Windows process (`Phonemic.exe`, .NET 10 + Avalonia 12) owns the phone-facing
HTTPS/WebSocket server, audio path into VB-CABLE, rear-camera path into DirectShow,
call recording, and dashboard. `Program --serve` runs the same server headless.

```
[phone mic] ------------ PCM ----------> [Phonemic.exe] --WinMM--> CABLE Input
[phone rear camera] ---- JPEG ---------> [Phonemic.exe] --shared memory--> DirectShow filter
                                             |  ^
                                         loopback  |
                                             v  |
                                      [PC speakers / call partner]
```

## Projects and folders

| Path | What it is |
|---|---|
| `dashboard/` | Avalonia UI, headless server, audio, recorder, virtual camera, tray |
| `dashboard/Server/` | `PhonemicServer`, `AudioOutput`, `SystemAudioCapture`, `RecordingEngine`, `Pcm16Resampler`, `CameraPipeline`, `VirtualCamera`, `VirtualCameraRegistry` |
| `native/filter/` | Unity Capture-derived DirectShow source, renamed and built as `PhonemicFilter64.dll` |
| `static/` | Phone UI, mic worklet, rear-camera selection, PWA manifest, PNG icons |
| `tests/Phonemic.Tests/` | Resampler, recorder, clip, and JPEG decoder tests |
| `tests/integration_phone.py` | WebSocket camera + recording + clip smoke test |

Settings live at `%APPDATA%\Phonemic\settings.json`; recordings and clips at
`%USERPROFILE%\Documents\Phonemic\{recordings,clips}`.

## Audio pipeline

1. The phone captures mic audio, batches 960 float32 samples (20 ms) in an
   `AudioWorklet`, converts to int16, and sends binary WebSocket frames. Mute sends
   zero samples instead of stopping the timeline.
2. `hello {sampleRate}` selects a stateful `Pcm16Resampler`. It preserves fractional
   position and odd-byte carry across frames, normalizing once to 48 kHz mono.
3. The same normalized bytes go to `AudioOutput` and `RecordingEngine.FeedMic`, so
   recording works even with playback disabled.
4. `AudioOutput` uses a 600 ms drop-oldest `BufferedWaveProvider` and 90 ms
   `WaveOutEvent` into `CABLE Input`.
5. `SystemAudioCapture` converts WASAPI loopback to the same 48 kHz mono format.
6. `RecordingEngine` pairs queued mic/system samples, emitting either side solo
   when its partner is absent. Alignment is approximate, not sample-exact. Calls
   and clips are encoded outside the live buffer lock and published from partial
   files only after encoding succeeds.

## Camera pipeline

1. Camera mode is off on page load. Only **Enable rear camera** calls
   `getUserMedia`.
2. `static/camera.js` prefers a device whose label identifies a rear/back camera;
   otherwise it requests `facingMode: { exact: "environment" }`. The selected
   track's `facingMode` or label is checked after permission. Selfie, user-facing,
   or unverifiable selections are stopped with an error.
3. The phone center-crops to the chosen output, optionally mirrors, rotates to
   portrait when requested, encodes JPEG, and sends it over `/ws`.
4. `CameraPipeline` uses a two-frame bounded channel with drop-write behavior.
   JPEG decoding and RGBA conversion happen off the WebSocket thread; stale frames
   are discarded rather than delaying PCM.
5. `VirtualCamera` writes bottom-up RGBA into the named shared-memory protocol used
   by `native/filter`. The filter advertises **Phonemic Virtual Camera** through
   DirectShow and scales to the format requested by the PC app.
6. `VirtualCameraRegistry` creates/removes per-user COM and Video Input Device
   category entries when the server starts/stops.

## Phone protocol (`/ws`)

- `hello {sampleRate}` → `welcome {serverRate: 48000, camera: true}`.
- `camera {enabled}` → enables/disables the single camera owner. A second phone
  receives `cameraError` rather than stealing the stream.
- `ping` every 3 s → `pong`. A socket silent for 20 s is dropped.
- Binary frames beginning `FF D8 FF` are JPEG camera frames. Other binary frames
  are little-endian int16 mono PCM at the hello rate.

## HTTP surface

`GET /` · `GET /static/{**path}` · `GET /status` · `GET /api/info` ·
`GET /qr.png` · `GET /api/camera/snapshot.jpg` · `GET /ws` ·
`POST /api/record/start|stop` · `POST /api/clip?seconds=N` ·
`POST /api/replay?seconds=N` · `POST /api/replay/stop`

`?seconds` is 0–600. `/status` and `/api/info` contain `system_audio`, `recording`,
and `camera` blocks.

## Threading

- Kestrel WebSocket thread: protocol parsing, PCM resampling, recorder feed, and
  non-blocking camera queue submission.
- `CameraPipeline` worker: JPEG decode and RGBA conversion.
- `VirtualCamera` thread: newest-frame publication and standby frames.
- NAudio loopback thread: system PCM feed.
- `RecordingEngine._sync`: buffer, writer, and status. `_saveSync`: file encoding.
  `_replaySync`: playback resources.
- Avalonia UI timer (300 ms): in-process status and camera preview; no HTTP client.

## Icons and home-screen use

`static/apple-touch-icon.png` is a real opaque 180×180 PNG. The manifest also ships
192/192 and 512/512 PNGs, including a maskable purpose. iOS uses the explicit
`apple-touch-icon` link when adding the page to the Home Screen.

## Certificates

The self-signed `CN=Phonemic` pairing certificate with LAN IP SANs lives in
`Cert:\CurrentUser\My`, created by `install.ps1` or the PowerShell fallback on first
start. The phone warns once per certificate/browser trust state.

## Security

LAN-only, no auth. Anyone on the same Wi-Fi with the URL can stream audio/video into
the PC. Stop the server when done; never port-forward it.
