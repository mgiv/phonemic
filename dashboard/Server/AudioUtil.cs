using System;

namespace Phonemic.Server;

/// <summary>Shared PCM math for the phone stream, the loopback stream and the meters.</summary>
public static class AudioUtil
{
    public const int TargetRate = 48000;

    /// <summary>Linear-interpolation resample of mono int16 PCM.</summary>
    public static byte[] ResampleInt16(byte[] pcm, int from, int to)
    {
        if (from == to)
            return pcm;

        var count = pcm.Length / 2;
        if (count < 2)
            return pcm;

        var source = new short[count];
        Buffer.BlockCopy(pcm, 0, source, 0, count * 2);

        var length = Math.Max(1, (int)(count * (double)to / from));
        var output = new byte[length * 2];
        var ratio = (count - 1.0) / Math.Max(1, length - 1);
        for (var i = 0; i < length; i++)
        {
            var position = i * ratio;
            var left = (int)Math.Floor(position);
            var right = Math.Min(left + 1, count - 1);
            var fraction = position - left;
            var value = (short)(source[left] * (1 - fraction) + source[right] * fraction);
            output[i * 2] = (byte)(value & 0xFF);
            output[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        return output;
    }

    /// <summary>0..1 peak of int16 PCM.</summary>
    public static double PeakOf(byte[] pcm)
    {
        var peak = 0;
        for (var i = 0; i + 1 < pcm.Length; i += 2)
        {
            var sample = Math.Abs((short)(pcm[i] | (pcm[i + 1] << 8)));
            if (sample > peak)
                peak = sample;
        }
        return peak / 32768.0;
    }

    /// <summary>Average interleaved float32 channels down to mono.</summary>
    public static float[] ToMono(float[] interleaved, int channels)
    {
        if (channels <= 1)
            return interleaved;

        var frames = interleaved.Length / channels;
        var mono = new float[frames];
        for (var f = 0; f < frames; f++)
        {
            var sum = 0f;
            for (var c = 0; c < channels; c++)
                sum += interleaved[f * channels + c];
            mono[f] = sum / channels;
        }
        return mono;
    }

    /// <summary>Linear-interpolation resample of mono float32.</summary>
    public static float[] ResampleFloat(float[] samples, int from, int to)
    {
        if (from == to || samples.Length < 2)
            return samples;

        var length = Math.Max(1, (int)(samples.Length * (double)to / from));
        var output = new float[length];
        var ratio = (samples.Length - 1.0) / Math.Max(1, length - 1);
        for (var i = 0; i < length; i++)
        {
            var position = i * ratio;
            var left = (int)Math.Floor(position);
            var right = Math.Min(left + 1, samples.Length - 1);
            var fraction = position - left;
            output[i] = (float)(samples[left] * (1 - fraction) + samples[right] * fraction);
        }
        return output;
    }

    /// <summary>Mono float32 in -1..1 to int16 PCM bytes.</summary>
    public static byte[] FloatToInt16(float[] samples)
    {
        var output = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++)
        {
            var s = Math.Clamp(samples[i], -1f, 1f);
            var value = (short)(s < 0 ? s * 0x8000 : s * 0x7FFF);
            output[i * 2] = (byte)(value & 0xFF);
            output[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        return output;
    }

    /// <summary>Mix one mic sample with one system sample; the sum is clamped.</summary>
    public static short Mix(short mic, short system)
    {
        return (short)Math.Clamp(mic + system, short.MinValue, short.MaxValue);
    }
}
