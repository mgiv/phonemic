using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using QRCoder;

namespace Phonemic.Server;

public sealed record ServerOptions(
    int Port, bool Https, bool PlayAudio, string? Device, bool RecordSystemAudio, string? SystemDevice,
    bool Camera = true);

/// <summary>
/// The whole Phonemic server, hosted inside the dashboard process: HTTPS + WebSocket for
/// the phone page, PCM playback, and the recording API. No child process, no Python.
/// </summary>
public sealed class PhonemicServer : IAsyncDisposable
{
    public const string AppName = "Phonemic";
    public const string Version = "2.2.0";

    private static readonly Dictionary<string, byte[]> Assets = LoadAssets();

    private readonly ServerOptions _options;
    private readonly string _dataFolder;
    private WebApplication? _app;
    private int _clients;
    private WebSocket? _cameraOwner;
    private readonly object _cameraSync = new();

    public PhonemicServer(ServerOptions options, string dataFolder)
    {
        _options = options;
        _dataFolder = dataFolder;
    }

    public bool Running => _app is not null;
    public int Clients => Volatile.Read(ref _clients);
    public int Port => _options.Port;
    public bool Https => _options.Https;
    public string Scheme => _options.Https ? "https" : "http";
    public DateTimeOffset StartedAt { get; private set; }
    public string[] LanIps { get; private set; } = Array.Empty<string>();
    public string[] Urls { get; private set; } = Array.Empty<string>();
    public string LocalUrl => $"{Scheme}://localhost:{Port}/";
    public AudioOutput? Audio { get; private set; }
    public SystemAudioCapture? SystemAudio { get; private set; }
    public RecordingEngine? Recorder { get; private set; }
    public CameraPipeline? Camera { get; private set; }
    public VirtualCamera? VirtualCamera { get; private set; }
    public bool CameraRegistered { get; private set; }
    public byte[]? CameraSnapshot => Camera?.Snapshot();
    public double Uptime => Running ? (DateTimeOffset.UtcNow - StartedAt).TotalSeconds : 0;

    public event Action<string>? Log;

    public async Task StartAsync()
    {
        if (_app is not null)
            return;

        LanIps = LanAddresses.All();
        Urls = LanIps.Select(ip => $"{Scheme}://{ip}:{Port}/").ToArray();

        if (_options.PlayAudio)
        {
            try
            {
                Audio = new AudioOutput(48000);
                Audio.Start(_options.Device);
                Log?.Invoke($"[audio] playback to {Audio.DeviceName}");
            }
            catch (Exception ex)
            {
                Log?.Invoke("[audio] playback disabled: " + ex.Message);
                Audio = null;
            }
        }
        else
        {
            Log?.Invoke("[audio] playback disabled in settings");
        }

        Recorder = new RecordingEngine(48000, _dataFolder);
        Recorder.Log += message => Log?.Invoke(message);
        Log?.Invoke($"[record] saving calls to {Recorder.RecordingsDir}");

        if (_options.RecordSystemAudio)
        {
            try
            {
                var loopback = new SystemAudioCapture();
                var recorder = Recorder;
                loopback.Chunk += chunk => recorder.FeedSystem(chunk);
                loopback.Start(_options.SystemDevice);
                SystemAudio = loopback;
                Recorder.SetSystemEnabled(true);
                Log?.Invoke($"[record] mixing in PC audio from {loopback.DeviceName}");
            }
            catch (Exception ex)
            {
                Log?.Invoke("[record] PC audio unavailable, recording mic only: " + ex.Message);
                Recorder.SetSystemEnabled(false);
            }
        }

        if (_options.Camera)
        {
            try
            {
                VirtualCameraRegistry.Register();
                CameraRegistered = true;
                VirtualCamera = new VirtualCamera();
                Camera = new CameraPipeline(VirtualCamera);
                Log?.Invoke($"[camera] {VirtualCameraRegistry.FriendlyName} ready; enable it on the phone");
            }
            catch (Exception ex)
            {
                Log?.Invoke("[camera] unavailable: " + ex.Message);
                Camera?.Dispose();
                Camera = null;
                VirtualCamera?.Dispose();
                VirtualCamera = null;
                if (CameraRegistered)
                {
                    VirtualCameraRegistry.Unregister();
                    CameraRegistered = false;
                }
            }
        }

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = Environments.Production,
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;
            options.ListenAnyIP(Port, listen =>
            {
                if (_options.Https)
                    listen.UseHttps(CertificateFactory.Load(LanIps, line => Log?.Invoke(line)));
            });
        });

        var app = builder.Build();
        app.UseWebSockets();
        Map(app);

        try
        {
            await app.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await app.DisposeAsync().ConfigureAwait(false);
            Audio?.Dispose();
            Audio = null;
            SystemAudio?.Dispose();
            SystemAudio = null;
            Recorder?.Dispose();
            Recorder = null;
            Camera?.Dispose();
            Camera = null;
            VirtualCamera?.Dispose();
            VirtualCamera = null;
            if (CameraRegistered)
            {
                VirtualCameraRegistry.Unregister();
                CameraRegistered = false;
            }
            throw new InvalidOperationException(BindMessage(ex), ex);
        }

        _app = app;
        StartedAt = DateTimeOffset.UtcNow;
        Log?.Invoke($"[server] {Scheme}://0.0.0.0:{Port}/");
        Log?.Invoke($"[server] phone URL {Urls.FirstOrDefault()}");
    }

    private string BindMessage(Exception ex)
    {
        var raw = ex.GetBaseException().Message;
        return raw.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
            ? $"Port {Port} is already in use. Pick another port."
            : $"Could not start the server: {raw}";
    }

    private void Map(WebApplication app)
    {
        app.MapGet("/", (HttpContext context) => SendAsset(context, "index.html", "text/html; charset=utf-8"));

        foreach (var (route, asset) in new[]
                 {
                     ("/apple-touch-icon.png", "apple-touch-icon.png"),
                     ("/apple-touch-icon-152.png", "icon-152.png"),
                     ("/apple-touch-icon-167.png", "icon-167.png"),
                     ("/apple-touch-icon-precomposed.png", "apple-touch-icon.png"),
                 })
        {
            app.MapGet(route, (HttpContext context) => SendAsset(context, asset, "image/png"));
        }

        app.MapGet("/static/{**path}", (HttpContext context, string path) =>
        {
            var name = path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
            return Assets.ContainsKey(name)
                ? SendAsset(context, name, ContentType(name))
                : Results.NotFound();
        });

        app.MapGet("/status", () => Results.Json(StatusPayload()));
        app.MapGet("/api/info", (HttpContext context) => Results.Json(InfoPayload()));

        app.MapGet("/qr.png", (HttpContext context) =>
        {
            var raw = context.Request.Query["url"].ToString();
            var url = raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? raw
                : Urls.FirstOrDefault() ?? LocalUrl;
            return Results.File(QrPng(url), "image/png");
        });

        app.Map("/ws", HandleWebSocket);

        app.MapGet("/api/camera/snapshot.jpg", (HttpContext context) =>
        {
            var jpeg = CameraSnapshot;
            return jpeg is null ? Results.NotFound() : Results.File(jpeg, "image/jpeg");
        });

        app.MapPost("/api/record/start", () => RecordEndpoint(() => Recorder!.Start()));
        app.MapPost("/api/record/stop", () => RecordEndpoint(() => Recorder!.Stop()));
        app.MapPost("/api/clip", (HttpContext context) =>
            RecordEndpoint(() => Recorder!.SaveClip(Seconds(context))));
        app.MapPost("/api/replay", (HttpContext context) =>
            RecordEndpoint(() => Recorder!.Replay(Seconds(context))));
        app.MapPost("/api/replay/stop", () =>
        {
            if (Recorder is null)
                return Results.BadRequest("Call recording is unavailable.");
            return Results.Json(Recorder.StopReplay());
        });
    }

    private IResult RecordEndpoint(Func<RecordingStatus> action)
    {
        if (Recorder is null)
            return Results.BadRequest("Call recording is unavailable.");
        try
        {
            return Results.Json(action());
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(ex.Message);
        }
        catch (Exception ex)
        {
            return Results.BadRequest(ex.Message);
        }
    }

    private static double Seconds(HttpContext context)
    {
        var raw = context.Request.Query["seconds"].ToString();
        if (string.IsNullOrWhiteSpace(raw))
            return 30;

        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var value))
            throw new ArgumentException("seconds must be a number");
        if (value <= 0 || value > 600)
            throw new ArgumentException("seconds must be between 0 and 600");
        return value;
    }

    private async Task HandleWebSocket(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        Interlocked.Increment(ref _clients);
        Log?.Invoke($"[ws] phone connected ({Clients} active)");

        var frame = new byte[32 * 1024];
        var rate = AudioUtil.TargetRate;
        Pcm16Resampler? resampler = null;
        var cameraEnabled = false;

        try
        {
            while (socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    // The page pings every 3 s, so this much silence means the link
                    // is dead even when TCP has not noticed. Aborting here keeps the
                    // client count honest and lets the phone's retry loop run.
                    using var quiet = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    try
                    {
                        result = await socket.ReceiveAsync(frame, quiet.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        Log?.Invoke("[ws] no data for 20 s; dropping the phone socket");
                        socket.Abort();
                        return;
                    }
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    message.Write(frame, 0, result.Count);
                    if (message.Length > 4 * 1024 * 1024)
                        break;
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    var data = message.ToArray();
                    if (IsJpeg(data))
                    {
                        if (cameraEnabled && ReferenceEquals(_cameraOwner, socket))
                            Camera?.Submit(data);
                        continue;
                    }

                    // Normalize once: playback and the recorder share the same 48 kHz
                    // mono frames, so recording works even with playback switched off.
                    var pcm = resampler?.Process(data) ?? data;
                    if (pcm.Length == 0)
                        continue;
                    Audio?.Play(pcm);
                    Recorder?.FeedMic(pcm);
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    var text = Encoding.UTF8.GetString(message.ToArray());
                    var (newRate, cameraCommand) = await HandleText(socket, text, rate);
                    if (newRate != rate)
                    {
                        rate = newRate;
                        resampler = rate == AudioUtil.TargetRate ? null : new Pcm16Resampler(rate, AudioUtil.TargetRate);
                    }
                    if (cameraCommand is bool enabled)
                    {
                        if (enabled)
                        {
                            string? cameraError = null;
                            lock (_cameraSync)
                            {
                                if (Camera is null)
                                    cameraError = "Virtual camera is unavailable on this PC.";
                                else if (_cameraOwner is not null && !ReferenceEquals(_cameraOwner, socket))
                                    cameraError = "Another phone is already using the camera.";
                                else
                                {
                                    _cameraOwner = socket;
                                    cameraEnabled = true;
                                    Camera.SetActive(true);
                                }
                            }
                            if (cameraError is not null)
                                await Send(socket, new { type = "cameraError", message = cameraError });
                            else
                                Log?.Invoke("[camera] enabled by phone");
                        }
                        else
                        {
                            lock (_cameraSync)
                            {
                                if (ReferenceEquals(_cameraOwner, socket))
                                {
                                    _cameraOwner = null;
                                    cameraEnabled = false;
                                    Camera?.SetActive(false);
                                }
                            }
                            if (!cameraEnabled)
                                Log?.Invoke("[camera] disabled by phone");
                        }
                    }
                }
            }
        }
        catch (WebSocketException)
        {
            // Phone dropped off Wi-Fi; not an error worth a stack trace.
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log?.Invoke("[ws] " + ex.Message);
        }
        finally
        {
            lock (_cameraSync)
            {
                if (ReferenceEquals(_cameraOwner, socket))
                {
                    _cameraOwner = null;
                    Camera?.SetActive(false);
                }
            }
            Interlocked.Decrement(ref _clients);
            Log?.Invoke("[ws] phone disconnected");
        }
    }

    private static bool IsJpeg(byte[] data) => data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    private static async Task<(int Rate, bool? Camera)> HandleText(WebSocket socket, string text, int rate)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (!root.TryGetProperty("type", out var type))
                return (rate, null);

            switch (type.GetString())
            {
                case "hello":
                    if (root.TryGetProperty("sampleRate", out var sampleRate) &&
                        sampleRate.TryGetInt32(out var value) && value is >= 8000 and <= 192000)
                        rate = value;
                    await Send(socket, new { type = "welcome", serverRate = 48000, camera = true });
                    break;
                case "ping":
                    await Send(socket, new { type = "pong" });
                    break;
                case "camera":
                    if (root.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        return (rate, enabled.GetBoolean());
                    break;
            }
        }
        catch (JsonException)
        {
            // Ignore malformed control frames.
        }
        return (rate, null);
    }

    private static Task Send(WebSocket socket, object payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
        return socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    // ---------------------------------------------------------------- payloads

    private object StatusPayload() => new
    {
        ok = true,
        server = new { app = AppName, version = Version },
        clients = Clients,
        uptime = Math.Round(Uptime, 1),
        audio = Audio is null
            ? (object)new { enabled = false }
            : new
            {
                enabled = true,
                sample_rate = Audio.SampleRate,
                device = Audio.DeviceIndex,
                device_name = Audio.DeviceName,
                peak = Math.Round(Audio.Peak, 3),
                received = Audio.Received,
                played = Audio.Received - Audio.Dropped,
                dropped = Audio.Dropped,
                queued = Audio.QueuedMilliseconds,
            },
                    system_audio = SystemAudio is null
                ? (object)new { enabled = false }
                : new { enabled = true, device = SystemAudio.DeviceName, received = SystemAudio.Received },
            recording = Recorder?.Status(),
            camera = CameraPayload(),
            time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
    };

    private object InfoPayload() => new
    {
        app = AppName,
        version = Version,
        https = Https,
        port = Port,
        lan_ips = LanIps,
        urls = Urls,
        phone_url = Urls.FirstOrDefault() ?? LocalUrl,
        local_url = LocalUrl,
        started_at = StartedAt.ToUnixTimeMilliseconds() / 1000.0,
        uptime = Math.Round(Uptime, 1),
        audio = Audio is null
            ? (object)new { enabled = false }
            : new
            {
                enabled = true,
                sample_rate = Audio.SampleRate,
                device = Audio.DeviceIndex,
                device_name = Audio.DeviceName,
            },
                    system_audio = SystemAudio is null
                ? (object)new { enabled = false }
                : new { enabled = true, device = SystemAudio.DeviceName, received = SystemAudio.Received },
            recording = Recorder?.Status(),
            camera = CameraPayload(),
        };

    private object CameraPayload()
    {
        var status = Camera?.Status(CameraRegistered) ?? new CameraStatus(false, false, VirtualCameraRegistry.FriendlyName, 0, 0, 0, 0, 0, null);
        return new
        {
            available = Camera is not null,
            enabled = status.Enabled,
            registered = status.Registered,
            name = status.Name,
            fps = Math.Round(status.Fps, 1),
            width = status.Width,
            height = status.Height,
            frames_received = status.FramesReceived,
            last_frame_age = status.LastFrameAge,
            producer = VirtualCamera?.Status(),
        };
    }

    /// <summary>Pairing code for a phone URL, rendered in process (the dashboard uses it too).</summary>
    public static byte[] QrPng(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        return new PngByteQRCode(data).GetGraphic(8);
    }

    private static IResult SendAsset(HttpContext context, string name, string contentType)
    {
        if (!Assets.TryGetValue(name, out var bytes))
            return Results.NotFound();

        context.Response.Headers.CacheControl = "no-store";
        return Results.File(bytes, contentType);
    }

    private static string ContentType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "application/javascript; charset=utf-8",
        ".json" or ".webmanifest" => "application/manifest+json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };

    private static Dictionary<string, byte[]> LoadAssets()
    {
        var assembly = typeof(PhonemicServer).Assembly;
        var assets = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        const string prefix = "Phonemic.static.";

        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal))
                continue;

            using var stream = assembly.GetManifestResourceStream(name);
            if (stream is null)
                continue;
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var relative = name[prefix.Length..].Replace('\\', '/').TrimStart('/').ToLowerInvariant();
            assets[relative] = buffer.ToArray();
        }

        return assets;
    }

    public async Task StopAsync()
    {
        var app = _app;
        _app = null;

        if (app is not null)
        {
            try
            {
                await app.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                // Shutting down anyway.
            }
            await app.DisposeAsync().ConfigureAwait(false);
        }

        Audio?.Dispose();
        Audio = null;
        if (SystemAudio is not null)
        {
            Recorder?.SetSystemEnabled(false);
            SystemAudio.Dispose();
            SystemAudio = null;
        }
        Recorder?.Dispose();
        Recorder = null;
        lock (_cameraSync)
            _cameraOwner = null;
        Camera?.Dispose();
        Camera = null;
        VirtualCamera?.Dispose();
        VirtualCamera = null;
        if (CameraRegistered)
        {
            VirtualCameraRegistry.Unregister();
            CameraRegistered = false;
        }
        Volatile.Write(ref _clients, 0);
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
