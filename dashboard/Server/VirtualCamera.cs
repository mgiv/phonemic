using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace Phonemic.Server;

/// <summary>Publishes top-down RGBA frames to the DirectShow filter's shared memory.</summary>
public sealed class VirtualCamera : IDisposable
{
    public const int HeaderSize = 32;
    public const int MaxImageBytes = 3840 * 2160 * 4 * 2;
    public const int MapSize = HeaderSize + MaxImageBytes;
    public const int DefaultWidth = 1280;
    public const int DefaultHeight = 720;
    private const double StandbyAfterSeconds = 2.0;

    private readonly object _sync = new();
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _want;
    private readonly EventWaitHandle _sent;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private readonly Thread _thread;
    private readonly byte[] _standby;
    private byte[]? _latest;
    private int _latestWidth;
    private int _latestHeight;
    private bool _stopped;
    private byte[]? _writeBuffer;

    private long _framesSent;
    private long _bytesSent;
    private double _lastSentAt;
    private double _consumerSeenAt;

    public VirtualCamera(int width = DefaultWidth, int height = DefaultHeight)
    {
        if (width is < 16 or > 3840 || height is < 16 or > 2160)
            throw new ArgumentOutOfRangeException(nameof(width), "Camera dimensions must be between 16x16 and 3840x2160.");

        Width = width;
        Height = height;
        _standby = new byte[width * height * 4];
        _mutex = new Mutex(false, "Phonemic_Mutx");
        _want = new EventWaitHandle(false, EventResetMode.AutoReset, "Phonemic_Want");
        _sent = new EventWaitHandle(false, EventResetMode.AutoReset, "Phonemic_Sent");
        _mapping = MemoryMappedFile.CreateOrOpen("Phonemic_Data", MapSize, MemoryMappedFileAccess.ReadWrite);
        _view = _mapping.CreateViewAccessor(0, MapSize, MemoryMappedFileAccess.ReadWrite);

        _view.Write(0, MaxImageBytes);
        _view.Write(4, 0);
        _view.Write(8, 0);
        _view.Write(12, 0);
        _view.Write(16, 0);
        _view.Write(20, 1); // linear resize
        _view.Write(24, 0); // no mirroring
        _view.Write(28, 1000);

        _thread = new Thread(Run) { IsBackground = true, Name = "PhonemicCameraFrames" };
        _thread.Start();
    }

    public int Width { get; }
    public int Height { get; }

    public void SubmitRgba(byte[] rgba, int width, int height)
    {
        if (rgba.Length != width * height * 4)
            throw new ArgumentException("RGBA frame size does not match its dimensions.");
        if (rgba.Length > MaxImageBytes)
            throw new ArgumentOutOfRangeException(nameof(rgba), "Frame is larger than the shared-memory limit.");

        lock (_sync)
        {
            if (_stopped)
                return;
            _latest = rgba;
            _latestWidth = width;
            _latestHeight = height;
            Monitor.Pulse(_sync);
        }
    }

    public CameraProducerStatus Status()
    {
        var now = DateTime.UtcNow.Ticks / (double)TimeSpan.TicksPerSecond;
        lock (_sync)
            return new CameraProducerStatus(
                Interlocked.Read(ref _framesSent),
                Interlocked.Read(ref _bytesSent),
                _lastSentAt == 0 ? null : now - _lastSentAt,
                _consumerSeenAt != 0 && now - _consumerSeenAt < 2.5,
                _latest is not null);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_stopped)
                return;
            _stopped = true;
            Monitor.PulseAll(_sync);
        }

        if (_thread.IsAlive)
            _thread.Join(TimeSpan.FromSeconds(3));

        _view.Dispose();
        _mapping.Dispose();
        _sent.Dispose();
        _want.Dispose();
        _mutex.Dispose();
    }

    private void Run()
    {
        var lastFrameAt = 0.0;
        var lastStandbyAt = 0.0;

        while (true)
        {
            byte[]? frame;
            int width;
            int height;
            lock (_sync)
            {
                if (_stopped)
                    return;
                if (_latest is null)
                    Monitor.Wait(_sync, TimeSpan.FromMilliseconds(250));
                if (_stopped)
                    return;
                frame = _latest;
                width = _latestWidth;
                height = _latestHeight;
                _latest = null;
            }

            var now = DateTime.UtcNow.Ticks / (double)TimeSpan.TicksPerSecond;
            if (frame is not null)
            {
                Write(frame, width, height);
                lastFrameAt = now;
                continue;
            }

            if (now - lastFrameAt < StandbyAfterSeconds || now - lastStandbyAt < 1.0)
                continue;

            Write(_standby, Width, Height);
            lastStandbyAt = now;
        }
    }

    private void Write(byte[] rgba, int width, int height)
    {
        // DirectShow's default RGB media types are bottom-up; browser frames are top-down.
        if (_writeBuffer?.Length != rgba.Length)
            _writeBuffer = new byte[rgba.Length];
        var bottomUp = _writeBuffer!;
        var stride = width * 4;
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(rgba, row * stride, bottomUp, (height - row - 1) * stride, stride);

        if (!_mutex.WaitOne(1000))
            return;
        try
        {
            _view.Write(4, width);
            _view.Write(8, height);
            _view.Write(12, width); // stride in pixels
            _view.Write(16, 0); // FORMAT_UINT8, RGBA
            _view.Write(20, 1);
            _view.Write(24, 0);
            _view.Write(28, 1000);
            _view.WriteArray(HeaderSize, bottomUp, 0, bottomUp.Length);
        }
        finally
        {
            _mutex.ReleaseMutex();
        }

        _sent.Set();
        Interlocked.Increment(ref _framesSent);
        Interlocked.Add(ref _bytesSent, bottomUp.Length);
        _lastSentAt = DateTime.UtcNow.Ticks / (double)TimeSpan.TicksPerSecond;
        if (_want.WaitOne(0))
            _consumerSeenAt = _lastSentAt;
    }
}

public sealed record CameraProducerStatus(long FramesSent, long BytesSent, double? LastSentAge, bool ConsumerActive, bool Pending);
