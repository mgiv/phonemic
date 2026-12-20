using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using NAudio.Wave;
using Phonemic.Server;
using Xunit;

namespace Phonemic.Tests;

public sealed class Pcm16ResamplerTests
{
    [Fact]
    public void PreservesDurationAcrossManyFrames()
    {
        var resampler = new Pcm16Resampler(44100, 48000);
        var output = new List<byte>();
        var inputSamples = 0;
        for (var frame = 0; frame < 100; frame++)
        {
            var pcm = new byte[441 * 2];
            for (var i = 0; i < 441; i++)
            {
                var value = (short)(frame * 441 + i);
                pcm[i * 2] = (byte)(value & 0xFF);
                pcm[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
            }
            output.AddRange(resampler.Process(pcm));
            inputSamples += 441;
        }

        var expected = inputSamples * 48000.0 / 44100;
        Assert.InRange(output.Count / 2.0, expected - 2, expected + 2);
    }

    [Fact]
    public void CarriesOddByteIntoNextFrame()
    {
        var resampler = new Pcm16Resampler(48000, 48000);
        var first = resampler.Process(new byte[] { 1, 0, 2 });
        var second = resampler.Process(new byte[] { 0, 3, 0 });
        Assert.Equal(new byte[] { 1, 0 }, first);
        Assert.Equal(new byte[] { 2, 0, 3, 0 }, second);
    }
}

public sealed class RecordingEngineTests
{
    [Fact]
    public void RecordsAndSavesClipWithExpectedDuration()
    {
        var folder = Path.Combine(Path.GetTempPath(), "phonemic-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var recorder = new RecordingEngine(48000, folder);
            recorder.Start();
            recorder.FeedMic(Tone(48000, 1.0));
            var stopped = recorder.Stop();
            Assert.NotNull(stopped.LastPath);
            Assert.True(File.Exists(stopped.LastPath));
            Assert.InRange(Duration(stopped.LastPath!), 0.85, 1.15);

            recorder.FeedMic(Tone(48000, 2.0));
            var clip = recorder.SaveClip(0.5);
            Assert.NotNull(clip.LastClipPath);
            Assert.True(File.Exists(clip.LastClipPath));
            Assert.InRange(Duration(clip.LastClipPath!), 0.35, 0.65);
            Assert.Equal(clip.LastClipPath, clip.LastPath);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void MixesMicAndSystemAndReturnsNewestBufferSamples()
    {
        var folder = Path.Combine(Path.GetTempPath(), "phonemic-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var recorder = new RecordingEngine(48000, folder);
            recorder.SetSystemEnabled(true);
            recorder.FeedMic(Constant(1000, 48000));
            recorder.FeedSystem(Constant(2000, 48000));
            recorder.FeedMic(Constant(3000, 48000));

            var last = LastBytes(recorder, 1.0);
            Assert.Equal(96000, last.Length);
            Assert.Equal(3000, BitConverter.ToInt16(last, 0));
            Assert.Equal(3000, BitConverter.ToInt16(last, last.Length - 2));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static byte[] Tone(int samples, double seconds)
    {
        var count = (int)(samples * seconds);
        var data = new byte[count * 2];
        for (var i = 0; i < count; i++)
        {
            var value = (short)(10000 * Math.Sin(2 * Math.PI * 440 * i / samples));
            data[i * 2] = (byte)(value & 0xFF);
            data[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        return data;
    }

    private static byte[] Constant(short value, int count)
    {
        var data = new byte[count * 2];
        for (var i = 0; i < count; i++)
        {
            data[i * 2] = (byte)(value & 0xFF);
            data[i * 2 + 1] = (byte)((value >> 8) & 0xFF);
        }
        return data;
    }

    private static byte[] LastBytes(RecordingEngine recorder, double seconds)
    {
        var method = typeof(RecordingEngine).GetMethod("Last", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (byte[])method.Invoke(recorder, new object[] { seconds })!;
    }

    private static double Duration(string path)
    {
        using var reader = new AudioFileReader(path);
        return reader.TotalTime.TotalSeconds;
    }
}

public sealed class CameraDecoderTests
{
    [Fact]
    public void DecodesJpegToTopDownRgba()
    {
        using var bitmap = new SkiaSharp.SKBitmap(32, 32);
        using (var canvas = new SkiaSharp.SKCanvas(bitmap))
        {
            canvas.Clear(SkiaSharp.SKColors.Red);
            canvas.DrawRect(16, 0, 16, 32, new SkiaSharp.SKPaint { Color = SkiaSharp.SKColors.Blue });
        }
        using var encoded = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 90);
        var rgba = CameraPipeline.DecodeJpeg(encoded.ToArray(), out var width, out var height);
        Assert.Equal(32, width);
        Assert.Equal(32, height);
        Assert.Equal(32 * 32 * 4, rgba.Length);
        Assert.True(rgba[0] > 200 && rgba[1] < 60 && rgba[2] < 60);
        Assert.True(rgba[(16 * 32 + 16) * 4 + 2] > 120 && rgba[(16 * 32 + 16) * 4] < 100,
            $"pixel={rgba[(16 * 32 + 16) * 4]},{rgba[(16 * 32 + 16) * 4 + 1]},{rgba[(16 * 32 + 16) * 4 + 2]}");
        Assert.Equal(255, rgba[3]);
    }

    [Fact]
    public void RejectsInvalidJpeg()
    {
        Assert.Throws<InvalidDataException>(() => CameraPipeline.DecodeJpeg(new byte[] { 1, 2, 3 }, out _, out _));
    }
}
