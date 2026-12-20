using System;
using System.Collections.Generic;
using System.IO;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace Phonemic.Server;

public sealed record RecordingStatus(
    bool Running,
    bool Playing,
    double Seconds,
    string? File,
    string? Path,
    string? Format,
    string? Error,
    string? Message,
    string? LastPath,
    double BufferSeconds,
    double BufferCapacity,
    bool SystemAudio,
    string? LastClipPath = null);

/// <summary>
/// Records the phone microphone and optional PC loopback into a rolling buffer.
/// Buffer/status state is protected by one lock; slow MP3 encoding happens after
/// that lock is released so it cannot stall live audio capture.
/// </summary>
public sealed class RecordingEngine : IDisposable
{
    private const int BlockBytes = 48000 * 2;
    private const int MaxQueuedSamples = 48000 * 5;

    private static readonly Lazy<bool> Mp3EncoderAvailable = new(() =>
    {
        try
        {
            MediaFoundationApi.Startup();
            return true;
        }
        catch
        {
            return false;
        }
    });

    private readonly int _rate;
    private readonly int _capacitySeconds;
    private readonly object _sync = new();
    private readonly object _saveSync = new();
    private readonly object _replaySync = new();

    private readonly List<byte[]> _blocks = new();
    private readonly byte[] _tail = new byte[BlockBytes];
    private int _tailFill;
    private long _bufferedBytes;

    private readonly Queue<short> _mic = new();
    private readonly Queue<short> _sys = new();
    private byte _micCarry;
    private bool _hasMicCarry;
    private byte _sysCarry;
    private bool _hasSysCarry;
    private bool _systemEnabled;

    private WaveFileWriter? _writer;
    private string? _tempWav;
    private string? _target;
    private long _recordSamples;
    private bool _running;
    private string? _error;
    private string? _message;

    private WaveOutEvent? _replay;
    private AudioFileReader? _replayReader;
    private string? _replayTemp;
    private bool _playing;

    public string RecordingsDir { get; }
    public string ClipsDir { get; }
    public string? LastPath { get; private set; }
    public string? LastClipPath { get; private set; }
    public bool SystemEnabled { get { lock (_sync) return _systemEnabled; } }
    public event Action<string>? Log;

    public RecordingEngine(int rate, string dataFolder, int capacitySeconds = 600)
    {
        _rate = rate;
        _capacitySeconds = Math.Clamp(capacitySeconds, 10, 1800);
        RecordingsDir = Path.Combine(dataFolder, "recordings");
        ClipsDir = Path.Combine(dataFolder, "clips");
        foreach (var dir in new[] { RecordingsDir, ClipsDir })
        {
            try { Directory.CreateDirectory(dir); } catch { }
        }
    }

    public static bool Mp3Available => Mp3EncoderAvailable.Value;

    public void SetSystemEnabled(bool enabled)
    {
        lock (_sync)
        {
            _systemEnabled = enabled;
            if (!enabled)
            {
                _sys.Clear();
                _sysCarry = 0;
                _hasSysCarry = false;
            }
        }
    }

    // ------------------------------------------------------------------ feeds

    public void FeedMic(byte[] pcm)
    {
        if (pcm.Length == 0)
            return;
        lock (_sync)
        {
            Enqueue(_mic, pcm, ref _micCarry, ref _hasMicCarry);
            while (_mic.Count > MaxQueuedSamples)
                _mic.Dequeue();
            DrainLocked();
        }
    }

    public void FeedSystem(byte[] pcm)
    {
        if (pcm.Length == 0)
            return;
        lock (_sync)
        {
            if (!_systemEnabled)
                return;
            Enqueue(_sys, pcm, ref _sysCarry, ref _hasSysCarry);
            while (_sys.Count > MaxQueuedSamples)
                _sys.Dequeue();
            DrainLocked();
        }
    }

    private static void Enqueue(Queue<short> queue, byte[] pcm, ref byte carry, ref bool hasCarry)
    {
        var offset = 0;
        if (hasCarry)
        {
            queue.Enqueue((short)(carry | (pcm[0] << 8)));
            offset = 1;
            hasCarry = false;
        }
        for (; offset + 1 < pcm.Length; offset += 2)
            queue.Enqueue((short)(pcm[offset] | (pcm[offset + 1] << 8)));
        if (offset < pcm.Length)
        {
            carry = pcm[offset];
            hasCarry = true;
        }
    }

    private void DrainLocked()
    {
        var total = Math.Max(_mic.Count, _systemEnabled ? _sys.Count : 0);
        if (total == 0)
            return;

        var mixed = new short[total];
        for (var i = 0; i < total; i++)
        {
            var mic = _mic.Count > 0 ? _mic.Dequeue() : (short)0;
            var sys = _systemEnabled && _sys.Count > 0 ? _sys.Dequeue() : (short)0;
            mixed[i] = AudioUtil.Mix(mic, sys);
        }

        var bytes = new byte[total * 2];
        Buffer.BlockCopy(mixed, 0, bytes, 0, bytes.Length);
        EmitLocked(bytes);
    }

    private void EmitLocked(byte[] pcm)
    {
        if (_running && _writer is not null)
        {
            try
            {
                _writer.Write(pcm, 0, pcm.Length);
                _recordSamples += pcm.Length / 2;
            }
            catch (Exception ex)
            {
                _running = false;
                SetErrorLocked(ex.Message);
                Log?.Invoke("[record] write failed: " + ex.Message);
            }
        }

        _bufferedBytes += pcm.Length;
        var offset = 0;
        while (offset < pcm.Length)
        {
            var take = Math.Min(BlockBytes - _tailFill, pcm.Length - offset);
            Buffer.BlockCopy(pcm, offset, _tail, _tailFill, take);
            _tailFill += take;
            offset += take;
            if (_tailFill != BlockBytes)
                continue;

            _blocks.Add((byte[])_tail.Clone());
            _tailFill = 0;
            Trim();
        }
    }

    private void Trim()
    {
        while (_blocks.Count > _capacitySeconds)
        {
            _bufferedBytes -= _blocks[0].Length;
            _blocks.RemoveAt(0);
        }
    }

    private byte[] Last(double seconds)
    {
        lock (_sync)
        {
            var wanted = (long)Math.Round(Math.Clamp(seconds, 0.1, _capacitySeconds) * _rate * 2);
            var length = (int)Math.Min(wanted, _bufferedBytes);
            if (length <= 0)
                return Array.Empty<byte>();

            var result = new byte[length];
            var remaining = length;
            var fromTail = Math.Min(remaining, _tailFill);
            if (fromTail > 0)
            {
                Buffer.BlockCopy(_tail, _tailFill - fromTail, result, remaining - fromTail, fromTail);
                remaining -= fromTail;
            }
            for (var i = _blocks.Count - 1; i >= 0 && remaining > 0; i--)
            {
                var block = _blocks[i];
                var take = Math.Min(remaining, block.Length);
                Buffer.BlockCopy(block, block.Length - take, result, remaining - take, take);
                remaining -= take;
            }
            return result;
        }
    }

    // --------------------------------------------------------------- recording

    public RecordingStatus Start()
    {
        lock (_sync)
        {
            if (_running)
                return StatusLocked();
            try
            {
                Directory.CreateDirectory(RecordingsDir);
                var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff");
                var extension = Mp3Available ? "mp3" : "wav";
                _target = Path.Combine(RecordingsDir, $"call-{stamp}.{extension}");
                _tempWav = _target + ".part.wav";
                _writer = new WaveFileWriter(_tempWav, new WaveFormat(_rate, 16, 1));
                _recordSamples = 0;
                _running = true;
                _error = null;
                _message = null;
                Log?.Invoke("[record] recording started");
            }
            catch (Exception ex)
            {
                SetErrorLocked(ex.Message);
                Log?.Invoke("[record] could not start: " + ex.Message);
            }
            return StatusLocked();
        }
    }

    public RecordingStatus Stop()
    {
        string? temp;
        string? target;
        WaveFileWriter? writer;
        lock (_sync)
        {
            if (!_running && _writer is null)
                return StatusLocked();
            _running = false;
            writer = _writer;
            _writer = null;
            temp = _tempWav;
            target = _target;
            _tempWav = null;
            _target = null;
        }

        string? disposeError = null;
        try
        {
            writer?.Dispose();
        }
        catch (Exception ex)
        {
            disposeError = ex.Message;
        }

        string? saved = null;
        string? saveError = disposeError;
        if (temp is not null && target is not null)
        {
            try
            {
                saved = Finish(temp, target);
            }
            catch (Exception ex)
            {
                saveError = ex.Message;
            }
        }

        lock (_sync)
        {
            _recordSamples = 0;
            if (saved is not null)
            {
                LastPath = saved;
                _error = null;
                _message = "Saved " + Path.GetFileName(saved);
                Log?.Invoke("[record] " + _message);
            }
            else if (saveError is not null)
            {
                SetErrorLocked(saveError);
                Log?.Invoke("[record] could not save: " + saveError);
            }
            return StatusLocked();
        }
    }

    /// <summary>Transcode through a partial file, then atomically publish the finished recording.</summary>
    private string Finish(string tempWav, string target)
    {
        lock (_saveSync)
        {
            if (target.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                var partial = target + ".part.mp3";
                try
                {
                    File.Delete(partial);
                    using (var reader = new WaveFileReader(tempWav))
                        MediaFoundationEncoder.EncodeToMp3(reader, partial, 160_000);
                    File.Delete(tempWav);
                    File.Move(partial, target, overwrite: true);
                    return target;
                }
                catch (Exception ex)
                {
                    Log?.Invoke("[record] MP3 encode failed, keeping WAV: " + ex.Message);
                    try { File.Delete(partial); } catch { }
                    var wav = Path.ChangeExtension(target, ".wav");
                    File.Move(tempWav, wav, overwrite: true);
                    return wav;
                }
            }

            File.Move(tempWav, target, overwrite: true);
            return target;
        }
    }

    public RecordingStatus SaveClip(double seconds)
    {
        var data = Last(seconds);
        if (data.Length == 0)
            throw new ArgumentException("No audio captured yet.");

        string? saved = null;
        string? error = null;
        lock (_saveSync)
        {
            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss-fff");
            var target = Path.Combine(ClipsDir, $"clip-{stamp}.{(Mp3Available ? "mp3" : "wav")}");
            var temp = target + ".part.wav";
            try
            {
                Directory.CreateDirectory(ClipsDir);
                using (var writer = new WaveFileWriter(temp, new WaveFormat(_rate, 16, 1)))
                    writer.Write(data, 0, data.Length);
                saved = Finish(temp, target);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                try { File.Delete(temp); } catch { }
            }
        }

        lock (_sync)
        {
            if (saved is not null)
            {
                LastPath = saved;
                LastClipPath = saved;
                _error = null;
                _message = "Saved " + Path.GetFileName(saved);
                Log?.Invoke("[clip] " + _message);
            }
            else
            {
                SetErrorLocked(error ?? "Could not save clip.");
            }
            return StatusLocked();
        }
    }

    // ----------------------------------------------------------------- replay

    public RecordingStatus Replay(double seconds)
    {
        var data = Last(seconds);
        if (data.Length == 0)
            throw new ArgumentException("No audio captured yet.");

        lock (_replaySync)
        {
            StopReplayCore();
            var temp = Path.Combine(Path.GetTempPath(), $"phonemic-replay-{Environment.ProcessId}-{Guid.NewGuid():N}.wav");
            try
            {
                using (var writer = new WaveFileWriter(temp, new WaveFormat(_rate, 16, 1)))
                    writer.Write(data, 0, data.Length);

                _replayTemp = temp;
                _replayReader = new AudioFileReader(temp);
                _replay = new WaveOutEvent { DesiredLatency = 120 };
                _replay.Init(_replayReader);
                _replay.PlaybackStopped += OnReplayStopped;
                _replay.Play();
                _playing = true;
                return Status();
            }
            catch
            {
                StopReplayCore();
                throw;
            }
        }
    }

    private void OnReplayStopped(object? sender, StoppedEventArgs e)
    {
        lock (_replaySync)
        {
            if (ReferenceEquals(sender, _replay))
            {
                if (e.Exception is not null)
                    Log?.Invoke("[replay] playback failed: " + e.Exception.Message);
                StopReplayCore();
            }
        }
    }

    public RecordingStatus StopReplay()
    {
        lock (_replaySync)
        {
            StopReplayCore();
            return Status();
        }
    }

    private void StopReplayCore()
    {
        _playing = false;
        var replay = _replay;
        _replay = null;
        if (replay is not null)
        {
            replay.PlaybackStopped -= OnReplayStopped;
            try { replay.Stop(); } catch { }
            try { replay.Dispose(); } catch { }
        }

        try { _replayReader?.Dispose(); } catch { }
        _replayReader = null;
        if (_replayTemp is not null)
        {
            try { File.Delete(_replayTemp); } catch { }
            _replayTemp = null;
        }
    }

    // ------------------------------------------------------------------ status

    public RecordingStatus Status()
    {
        lock (_sync)
            return StatusLocked();
    }

    private RecordingStatus StatusLocked()
    {
        var fileName = _target is not null
            ? Path.GetFileName(_target)
            : LastPath is not null
                ? Path.GetFileName(LastPath)
                : null;
        return new RecordingStatus(
            _running,
            _playing,
            _running ? _recordSamples / (double)_rate : 0,
            fileName,
            _target,
            _target is null ? null : Path.GetExtension(_target).TrimStart('.').ToLowerInvariant(),
            _error,
            _message,
            LastPath,
            Math.Round(_bufferedBytes / (double)(_rate * 2), 1),
            _capacitySeconds,
            _systemEnabled,
            LastClipPath);
    }

    private void SetErrorLocked(string message) => _error = message;

    public void Dispose()
    {
        StopReplay();
        Stop();
    }
}
