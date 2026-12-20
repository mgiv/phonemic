using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using SkiaSharp;

namespace Phonemic.Server;

/// <summary>Decodes the newest phone JPEG off the WebSocket thread and feeds the virtual camera.</summary>
public sealed class CameraPipeline : IDisposable
{
    private readonly Channel<byte[]> _frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly VirtualCamera _camera;
    private readonly Task _worker;
    private readonly object _sync = new();
    private int _active;
    private byte[]? _latestJpeg;
    private int _width;
    private int _height;
    private long _framesReceived;
    private long _bytesReceived;
    private double _lastFrameAt;
    private readonly Queue<double> _frameTimes = new();

    public CameraPipeline(VirtualCamera camera)
    {
        _camera = camera;
        _worker = Task.Run(Process);
    }

    public void SetActive(bool active)
    {
        Interlocked.Exchange(ref _active, active ? 1 : 0);
        if (active)
            return;

        while (_frames.Reader.TryRead(out _))
        {
        }
    }

    public void Submit(byte[] jpeg)
    {
        if (Volatile.Read(ref _active) == 0)
            return;
        _frames.Writer.TryWrite(jpeg);
    }

    public byte[]? Snapshot()
    {
        lock (_sync)
            return _latestJpeg;
    }

    public CameraStatus Status(bool registered)
    {
        var now = DateTime.UtcNow.Ticks / (double)TimeSpan.TicksPerSecond;
        lock (_sync)
        {
            while (_frameTimes.Count > 0 && now - _frameTimes.Peek() > 2.0)
                _frameTimes.Dequeue();
            var fps = _frameTimes.Count >= 2
                ? (_frameTimes.Count - 1) / Math.Max(0.05, _frameTimes.Last() - _frameTimes.First())
                : 0;
            return new CameraStatus(
                Volatile.Read(ref _active) != 0,
                registered,
                VirtualCameraRegistry.FriendlyName,
                fps,
                _width,
                _height,
                _framesReceived,
                _bytesReceived,
                _lastFrameAt == 0 ? null : now - _lastFrameAt);
        }
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _active, 0);
        _frames.Writer.TryComplete();
        try
        {
            _worker.Wait(TimeSpan.FromSeconds(3));
        }
        catch (AggregateException)
        {
            // Shutting down anyway.
        }
    }

    private async Task Process()
    {
        await foreach (var jpeg in _frames.Reader.ReadAllAsync())
        {
            if (Volatile.Read(ref _active) == 0)
                continue;
            try
            {
                var rgba = DecodeJpeg(jpeg, out var width, out var height);
                if (Volatile.Read(ref _active) == 0)
                    continue;
                _camera.SubmitRgba(rgba, width, height);
                var now = DateTime.UtcNow.Ticks / (double)TimeSpan.TicksPerSecond;
                lock (_sync)
                {
                    _latestJpeg = jpeg;
                    _width = width;
                    _height = height;
                    _framesReceived++;
                    _bytesReceived += jpeg.Length;
                    _lastFrameAt = now;
                    _frameTimes.Enqueue(now);
                }
            }
            catch
            {
                // A malformed or unsupported frame is skipped without killing the stream.
            }
        }
    }

    public static byte[] DecodeJpeg(byte[] jpeg, out int width, out int height)
    {
        width = 0;
        height = 0;
        SKBitmap? bitmap;
        try
        {
            bitmap = SKBitmap.Decode(jpeg);
        }
        catch
        {
            throw new InvalidDataException("Invalid JPEG frame.");
        }
        using (bitmap)
        {
            if (bitmap is null)
                throw new InvalidDataException("Invalid JPEG frame.");

            width = bitmap.Width;
            height = bitmap.Height;
            if (width is < 2 or > 3840 || height is < 2 or > 2160 || width * height * 4L > VirtualCamera.MaxImageBytes)
                throw new InvalidDataException("Camera frame dimensions are out of range.");

            if (bitmap.ColorType is not (SKColorType.Bgra8888 or SKColorType.Rgba8888))
                throw new InvalidDataException("Unsupported camera pixel format.");

            var pixels = bitmap.GetPixelSpan();
            var rgba = new byte[pixels.Length];
            var bgra = bitmap.ColorType == SKColorType.Bgra8888;
            for (var i = 0; i < pixels.Length; i += 4)
            {
                if (bgra)
                {
                    rgba[i] = pixels[i + 2];
                    rgba[i + 1] = pixels[i + 1];
                    rgba[i + 2] = pixels[i];
                }
                else
                {
                    rgba[i] = pixels[i];
                    rgba[i + 1] = pixels[i + 1];
                    rgba[i + 2] = pixels[i + 2];
                }
                rgba[i + 3] = 255;
            }
            return rgba;
        }
    }
}

public sealed record CameraStatus(
    bool Enabled,
    bool Registered,
    string Name,
    double Fps,
    int Width,
    int Height,
    long FramesReceived,
    long BytesReceived,
    double? LastFrameAge);
