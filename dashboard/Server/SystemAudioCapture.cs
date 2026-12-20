using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Phonemic.Server;

/// <summary>A render endpoint that loopback capture can tap.</summary>
public sealed record RenderEndpoint(string Id, string Name);

/// <summary>
/// WASAPI loopback of whatever this PC is playing (call partner, game, music),
/// converted to 48 kHz mono int16 so it mixes 1:1 with the phone stream.
/// Runs on NAudio's capture thread; normalized chunks arrive via <see cref="Chunk"/>.
/// </summary>
public sealed class SystemAudioCapture : IDisposable
{
    private WasapiLoopbackCapture? _capture;
    private MMDevice? _device;
    private bool _disposed;

    public event Action<byte[]>? Chunk;

    public bool Enabled => _capture is not null;
    public string DeviceName { get; private set; } = "No system audio";
    public long Received { get; private set; }

    /// <summary>The active render endpoints loopback can tap, default first.</summary>
    public static List<RenderEndpoint> Devices()
    {
        var endpoints = new List<RenderEndpoint>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(device.FriendlyName))
                        endpoints.Add(new RenderEndpoint(device.ID, device.FriendlyName));
                }
                catch
                {
                    // One unreadable endpoint must not hide the rest.
                }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch
        {
            // No render endpoints is a valid state: loopback just stays off.
        }
        return endpoints;
    }

    /// <summary>Start tapping an endpoint by id, or the system default when unknown.</summary>
    public void Start(string? deviceId)
    {
        if (_capture is not null)
            return;

        _device = Find(deviceId);
        _capture = _device is null
            ? new WasapiLoopbackCapture()
            : new WasapiLoopbackCapture(_device);
        _capture.DataAvailable += OnDataAvailable;

        try
        {
            _capture.StartRecording();
        }
        catch
        {
            _capture.Dispose();
            _capture = null;
            _device?.Dispose();
            _device = null;
            throw;
        }

        DeviceName = _device?.FriendlyName ?? "Default output";
    }

    private static MMDevice? Find(string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
            return null;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                if (device.ID == deviceId)
                    return device; // ownership passes to the capture; disposed with it.
                device.Dispose();
            }
        }
        catch
        {
            // Fall through to the default device.
        }
        return null;
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0 || _capture is null)
            return;

        try
        {
            var format = _capture.WaveFormat;
            float[] mono;
            if (format.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                var floats = new float[e.BytesRecorded / 4];
                Buffer.BlockCopy(e.Buffer, 0, floats, 0, e.BytesRecorded);
                mono = AudioUtil.ToMono(floats, Math.Max(1, format.Channels));
            }
            else if (format.Encoding == WaveFormatEncoding.Pcm && format.BitsPerSample == 16)
            {
                mono = Pcm16ToMono(e.Buffer, e.BytesRecorded, Math.Max(1, format.Channels));
            }
            else
            {
                return; // Unknown mix format: skip rather than record garbage.
            }

            if (format.SampleRate != AudioUtil.TargetRate)
                mono = AudioUtil.ResampleFloat(mono, format.SampleRate, AudioUtil.TargetRate);
            if (mono.Length == 0)
                return;

            Received++;
            Chunk?.Invoke(AudioUtil.FloatToInt16(mono));
        }
        catch
        {
            // A bad chunk must not kill the capture thread.
        }
    }

    private static float[] Pcm16ToMono(byte[] buffer, int bytes, int channels)
    {
        var count = bytes / 2;
        var frames = count / channels;
        var mono = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            var sum = 0;
            for (var c = 0; c < channels; c++)
            {
                var i = (f * channels + c) * 2;
                sum += (short)(buffer[i] | (buffer[i + 1] << 8));
            }
            mono[f] = sum / (float)channels / 32768f;
        }
        return mono;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            _capture?.StopRecording();
        }
        catch
        {
            // Shutting down anyway.
        }
        _capture?.Dispose();
        _capture = null;
        _device?.Dispose();
        _device = null;
    }
}
