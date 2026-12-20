using System;
using System.Collections.Generic;

namespace Phonemic.Server;

/// <summary>Stateful mono int16 resampler that preserves fractional position and odd-byte carry.</summary>
public sealed class Pcm16Resampler
{
    private readonly int _from;
    private readonly int _to;
    private int? _oddByte;
    private short _lastSample;
    private bool _hasHistory;
    private double _position;

    public Pcm16Resampler(int fromRate, int toRate)
    {
        if (fromRate is < 8000 or > 192000 || toRate is < 8000 or > 192000)
            throw new ArgumentOutOfRangeException(nameof(fromRate), "PCM rates must be between 8 kHz and 192 kHz.");
        _from = fromRate;
        _to = toRate;
    }

    public byte[] Process(ReadOnlySpan<byte> pcm)
    {
        if (pcm.IsEmpty)
            return Array.Empty<byte>();

        var samples = new List<short>((pcm.Length + 1) / 2);
        var offset = 0;
        if (_oddByte is int carried)
        {
            samples.Add((short)(carried | (pcm[0] << 8)));
            _oddByte = null;
            offset = 1;
        }
        for (; offset + 1 < pcm.Length; offset += 2)
            samples.Add((short)(pcm[offset] | (pcm[offset + 1] << 8)));
        if (offset < pcm.Length)
            _oddByte = pcm[offset];

        if (samples.Count == 0)
            return Array.Empty<byte>();

        if (_from == _to)
        {
            var same = new byte[samples.Count * 2];
            for (var i = 0; i < samples.Count; i++)
            {
                same[i * 2] = (byte)(samples[i] & 0xFF);
                same[i * 2 + 1] = (byte)((samples[i] >> 8) & 0xFF);
            }
            return same;
        }

        var ratio = (double)_from / _to;
        var output = new List<byte>(Math.Max(1, (int)(samples.Count / ratio) + 1) * 2);
        while (_position < samples.Count)
        {
            var index = (int)Math.Floor(_position);
            var fraction = _position - index;
            var left = index == 0
                ? (_hasHistory ? _lastSample : samples[0])
                : samples[index - 1];
            var right = samples[index];
            var value = (short)Math.Round(left + (right - left) * fraction);
            output.Add((byte)(value & 0xFF));
            output.Add((byte)((value >> 8) & 0xFF));
            _position += ratio;
        }

        _position -= samples.Count;
        _lastSample = samples[^1];
        _hasHistory = true;
        return output.ToArray();
    }
}
