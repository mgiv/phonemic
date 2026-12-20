using System;
using System.Collections.Generic;
using NAudio.Wave;

namespace Phonemic.Server;

public sealed record OutputDevice(int Index, string Name, int Channels);

/// <summary>
/// Plays the phone's 48 kHz mono int16 PCM into an output device (VB-CABLE's
/// "CABLE Input" when it exists, otherwise the default output). Playback only:
/// the recorder is fed separately by the server, so recording works with the
/// sound switched off.
/// </summary>
public sealed class AudioOutput : IDisposable
{
    private readonly object _sync = new();
    private WaveOutEvent? _out;
    private BufferedWaveProvider? _buffer;
    private double _peak;
    private DateTime _peakAt = DateTime.UtcNow;

    public AudioOutput(int sampleRate) => SampleRate = sampleRate;

    public int SampleRate { get; }
    public int DeviceIndex { get; private set; } = -1;
    public string DeviceName { get; private set; } = "No playback";

    public long Received { get; private set; }
    public long Dropped { get; private set; }
    public int QueuedMilliseconds => _buffer is null ? 0 : (int)(_buffer.BufferedBytes / 2.0 / SampleRate * 1000);

    /// <summary>Peak with a quarter-second half-life, so the meter falls when the phone goes quiet.</summary>
    public double Peak
    {
        get
        {
            lock (_sync)
                return DecayedPeakLocked(DateTime.UtcNow);
        }
    }

    /// <summary>Output devices in the order Windows reports them.</summary>
    public static List<OutputDevice> Devices() => WinMmDevices.All();

    public void Start(string? deviceFilter)
    {
        DeviceIndex = Resolve(deviceFilter);
        var format = new WaveFormat(SampleRate, 16, 1);

        _buffer = new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromMilliseconds(600),
            DiscardOnBufferOverflow = true,
        };

        _out = new WaveOutEvent
        {
            DeviceNumber = DeviceIndex,
            DesiredLatency = 90,
            NumberOfBuffers = 3,
        };
        _out.Init(_buffer);
        _out.Play();

        DeviceName = DeviceIndex >= 0
            ? Devices().Find(d => d.Index == DeviceIndex)?.Name ?? $"Device {DeviceIndex}"
            : "Default output";
    }

    /// <summary>VB-CABLE exposes a stereo pair and 16-channel endpoints; apps listen on the stereo one.</summary>
    private static int Resolve(string? filter)
    {
        var devices = Devices();
        if (devices.Count == 0)
            return -1;

        static int Pick(List<OutputDevice> list, string needle)
        {
            var matches = list.FindAll(d => d.Name.Contains(needle, StringComparison.OrdinalIgnoreCase));
            if (matches.Count == 0)
                return -1;
            var stereo = matches.Find(d => d.Channels <= 2);
            return (stereo ?? matches[0]).Index;
        }

        if (!string.IsNullOrWhiteSpace(filter))
        {
            var trimmed = filter.Trim();
            if (int.TryParse(trimmed, out var index) && devices.Exists(d => d.Index == index))
                return index;

            var byName = Pick(devices, trimmed);
            if (byName >= 0)
                return byName;
        }

        var cable = Pick(devices, "cable input");
        if (cable >= 0)
            return cable;
        cable = Pick(devices, "cable");
        return cable >= 0 ? cable : -1;
    }

    /// <summary>Already-normalized 48 kHz mono int16 from the server.</summary>
    public void Play(byte[] pcm)
    {
        Received++;
        if (pcm.Length == 0)
            return;

        lock (_sync)
        {
            var now = DateTime.UtcNow;
            _peak = Math.Max(DecayedPeakLocked(now), AudioUtil.PeakOf(pcm));
            _peakAt = now;

            if (_buffer is null)
                return;
            if (_buffer.BufferedBytes + pcm.Length > _buffer.BufferLength)
                Dropped++;
            _buffer.AddSamples(pcm, 0, pcm.Length);
        }
    }

    private double DecayedPeakLocked(DateTime now)
    {
        var age = (now - _peakAt).TotalSeconds;
        return age <= 0 ? _peak : _peak * Math.Pow(0.5, age / 0.25);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            try
            {
                _out?.Stop();
                _out?.Dispose();
            }
            catch
            {
                // Shutting down anyway.
            }
            _out = null;
            _buffer = null;
        }
    }
}
