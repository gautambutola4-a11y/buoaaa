namespace Buoaaa.Core;

/// <summary>A source of 16 kHz, 16-bit, mono sound.</summary>
public interface IMicrophone : IDisposable
{
    /// <summary>Starts sending frames of <see cref="Pcm.FrameMs"/> each, on a worker thread.</summary>
    void Start(Action<byte[]> onFrame);
    void Stop();
}

/// <summary>Plays 24 kHz, 16-bit, mono speech as it arrives.</summary>
public interface ISpeechOutput
{
    double Level { get; }
    bool Playing { get; }
    void Start();
    void Play(byte[] pcm);
    void Flush();
    void Stop();
}

/// <summary>Small helpers for raw 16-bit mono sound.</summary>
public static class Pcm
{
    public const int Rate = 16000, FrameMs = 40, FrameBytes = Rate * 2 * FrameMs / 1000;

    /// <summary>Loudness from 0 to 1.</summary>
    public static double Level(ReadOnlySpan<byte> b)
    {
        double s = 0; int n = b.Length / 2;
        for (int i = 0; i < n; i++) { double v = BitConverter.ToInt16(b.Slice(i * 2, 2)) / 32768.0; s += v * v; }
        return n == 0 ? 0 : Math.Sqrt(s / n);
    }

    public static byte[] ToWav(byte[] pcm, int rate = Rate)
    {
        var ms = new MemoryStream(); var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVEfmt "u8);
        w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
        return ms.ToArray();
    }

    /// <summary>Takes the sound out of a 16-bit WAV file and converts it to 16 kHz mono.</summary>
    public static byte[] FromWav(byte[] wav)
    {
        if (wav == null || wav.Length < 44) return [];
        int channels = 1, rate = Rate, at = 12; byte[] data = [];
        while (at + 8 <= wav.Length)
        {
            string id = System.Text.Encoding.ASCII.GetString(wav, at, 4);
            int size = BitConverter.ToInt32(wav, at + 4), start = at + 8;
            if (size < 0 || start + size > wav.Length) size = wav.Length - start;
            if (id == "fmt ") { channels = BitConverter.ToInt16(wav, start + 2); rate = BitConverter.ToInt32(wav, start + 4); if (BitConverter.ToInt16(wav, start + 14) != 16) return []; }
            else if (id == "data") { data = wav[start..(start + size)]; break; }
            at = start + size + (size & 1);
        }
        int frames = data.Length / 2 / channels;
        if (channels == 1 && rate == Rate) return data;

        int count = (int)((long)frames * Rate / rate);
        var result = new byte[count * 2];
        for (int i = 0; i < count; i++)
        {
            double p = (double)i * rate / Rate; int k = (int)p; double f = p - k;
            double v = Sample(k) * (1 - f) + Sample(Math.Min(frames - 1, k + 1)) * f;
            BitConverter.TryWriteBytes(result.AsSpan(i * 2), (short)v);
        }
        return result;

        double Sample(int frame)
        {
            double s = 0;
            for (int c = 0; c < channels; c++) s += BitConverter.ToInt16(data, (frame * channels + c) * 2);
            return s / channels;
        }
    }
}
