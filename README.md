# Phonemic 🎙️ 📷 → 🖥️

Use your **phone as a wireless microphone and optional rear camera** for your PC over Wi-Fi.

```
[phone mic]  --(ws /ws, int16 PCM)--> [Phonemic.exe] --(WinMM)--> [CABLE Input]
[phone rear camera] --(ws /ws, JPEG)--> [Phonemic.exe] --(DirectShow)--> Phonemic Virtual Camera
```

Everything is C# on .NET 10: the server, audio path, virtual camera, call recording,
and dashboard are one process. There is no Python server and no child process.

## 1. Setup (PC, Windows)

1. Install **VB-CABLE** (free virtual audio driver): https://vb-audio.com/Cable/
   - Download → unzip → right-click `VBCABLE_Setup_x64.exe` → Run as admin → Reboot.
   - After reboot you have `CABLE Input` (playback) + `CABLE Output` (recording).
2. Build and install:

```bat
powershell -ExecutionPolicy Bypass -File dashboard\install.ps1
```

This publishes a self-contained build to `dashboard\dist\Phonemic`, includes the
DirectShow virtual-camera filter, creates the pairing certificate, and adds
**Phonemic** to the current user's Start Menu. The filter is registered per user;
no administrator rights are needed at runtime.

### Updating an existing install

1. Quit Phonemic from the tray menu (closing the window only hides it).
2. Run `dashboard\install.ps1` again. It republishes `dashboard\dist\Phonemic`
   and refreshes the **Phonemic** Start Menu shortcut to that build.
3. Launch **Phonemic** from the Start Menu and confirm the new version is running.

See `docs/RELEASE_CHECKLIST.md` for the full update checklist.

## 2. Use

1. Open **Phonemic** and click **Start server**.
2. Scan the QR code with your phone on the same Wi-Fi.
3. Accept the self-signed certificate warning once (Advanced → Proceed).
4. Tap **Start microphone** and allow mic access.
5. Optionally tap **Enable rear camera**. Camera access is off until you tap this.
   Phonemic requests `facingMode: environment` or an identified rear device and
   verifies the selected track before streaming. It never falls back to the selfie camera.
6. In the receiving PC app choose:
   - Microphone: **`CABLE Output (VB-Audio Virtual Cable)`**
   - Camera: **`Phonemic Virtual Camera`**

The phone can stream microphone, camera, or both. The screen wake lock is requested
only while a stream is active; the preference is remembered. On iPhone, use Safari
and **Add to Home Screen** for the supplied 180×180 Apple touch icon.

Clicking X hides the app to the notification area and keeps the server running.
Settings live behind the gear: port, HTTPS, audio playback, output device,
system-audio capture, virtual camera, tray behaviour, and data folders.

## 3. Features

- **Phone page** (`static/`): compact responsive UI, `AudioContext(48 kHz)` →
  `AudioWorklet` (960 samples/20 ms) → int16 PCM. Mute sends silence so the call
  recording timeline does not freeze.
- **Rear camera**: landscape or portrait output, center-cropped and rotated on the
  phone before JPEG encoding. A bounded decode queue drops stale frames instead
  of blocking audio. PC apps can select portrait DirectShow formats or receive a
  letterboxed portrait frame in a landscape format.
- **Connection recovery**: heartbeat every 3 s, five reconnect attempts with
  backoff, and a 20 s server timeout for half-open links.
- **Audio**: one stateful conversion to 48 kHz mono, shared by playback and the
  recorder. Peak metering decays when the phone goes quiet.
- **System audio**: WASAPI loopback of the selected PC output, mixed with the mic.
- **Call recording**: 10-minute rolling buffer, MP3 through Media Foundation with
  WAV fallback, atomic file publication, clip save, and replay. Slow encoding runs
  outside the live-audio lock.
- **Dashboard**: Avalonia 12 reads in-process state on a UI timer and shows the
  latest camera frame.

Data: `%USERPROFILE%\Documents\Phonemic\{recordings,clips}`. Settings:
`%APPDATA%\Phonemic\settings.json`.

## 4. Endpoints

`GET /` phone UI · `GET /static/{path}` assets · `GET /status` JSON stats ·
`GET /api/info` metadata · `GET /qr.png` pairing QR · `GET /ws` WebSocket ·
`GET /api/camera/snapshot.jpg` latest camera frame ·
`POST /api/record/start|stop` · `POST /api/clip?seconds=N` ·
`POST /api/replay?seconds=N` · `POST /api/replay/stop`

The default port is **8765**. `?seconds` must be between 0 and 600.
`/status` and `/api/info` include `system_audio`, `recording`, and `camera` blocks.

## 5. Tests

```bat
dotnet test tests\Phonemic.Tests\Phonemic.Tests.csproj -c Release
node tests\camera_test.js
```

Headless server and end-to-end camera/recording test:

```bat
dashboard\dist\Phonemic\Phonemic.exe --serve --http --port 8876 --no-audio --no-system-audio
python tests\integration_phone.py --url http://127.0.0.1:8876
```

`--no-audio`, `--no-system-audio`, and `--no-camera` are headless-test overrides.

## 6. Troubleshooting

| Symptom | Fix |
|---|---|
| No mic/camera prompt | Use HTTPS (or localhost) and accept the certificate warning. |
| Camera says no rear camera | The browser did not expose or verify an outward-facing lens. Phonemic deliberately does not open the selfie camera. |
| iPhone Home Screen icon shows a letter | Reload the HTTPS page, remove the old Home Screen shortcut, and add it again. Phonemic serves versioned Apple touch icons at `/apple-touch-icon.png`. |
| Virtual camera missing from an app | It exists only while Phonemic runs with camera enabled in Settings. Refresh the app's camera list or restart the app. |
| Clips only have my voice | Enable **Record this PC's sound too** and select the output the call plays through. |
| Phone stops mid-call | Check Wi-Fi and keep the page open; the page retries five times. |
| Choppy video | Lower output size, frame rate, or JPEG quality on the phone. |
| Recording will not save | Run at normal (Medium) integrity; Low-integrity environments block Documents and certificate writes. |

## 7. Security note

LAN-only tool, no auth. Anyone on your Wi-Fi with the URL can stream into your PC.
Stop the server when done; never port-forward it to the internet.
