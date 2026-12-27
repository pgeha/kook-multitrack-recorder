using System.Buffers.Binary;
using System.Diagnostics;

namespace KookRecorder.Core.Audio;

public interface ITimeSource
{
    double GetElapsedSeconds(long startTick);
    long GetTimestamp();
}

public sealed class StopwatchTimeSource : ITimeSource
{
    public static StopwatchTimeSource Instance { get; } = new();

    public long GetTimestamp() => Stopwatch.GetTimestamp();

    public double GetElapsedSeconds(long startTick) =>
        (Stopwatch.GetTimestamp() - startTick) / (double)Stopwatch.Frequency;
}

public static class PcmFormat
{
    /// <summary>
    /// Kook.Net WebRtcOpusDecodeStream always outputs 48 kHz, 16-bit, 2-channel interleaved PCM.
    /// </summary>
    public const int SampleRate = 48000;
    public const int BitsPerSample = 16;
    public const int InputChannels = 2;
    public const int BytesPerSample = BitsPerSample / 8;
    public const int InputBytesPerFrame = InputChannels * BytesPerSample; // 4 bytes

    public static int GetBytesPerFrame(int channels) => channels * BytesPerSample;

    /// <summary>
    /// Downmixes 16-bit little-endian stereo interleaved PCM to 16-bit mono PCM.
    /// Returns number of bytes written to <paramref name="monoOutput"/>.
    /// </summary>
    public static int DownmixStereoToMono(ReadOnlySpan<byte> stereoPcm, Span<byte> monoOutput)
    {
        int frameCount = stereoPcm.Length / InputBytesPerFrame;
        int outBytes = frameCount * BytesPerSample;
        if (monoOutput.Length < outBytes)
            throw new ArgumentException("Mono output buffer too small.", nameof(monoOutput));

        for (int i = 0; i < frameCount; i++)
        {
            int srcOffset = i * InputBytesPerFrame;
            short left = BinaryPrimitives.ReadInt16LittleEndian(stereoPcm.Slice(srcOffset, 2));
            short right = BinaryPrimitives.ReadInt16LittleEndian(stereoPcm.Slice(srcOffset + 2, 2));
            short mixed = (short)((left + right) >> 1);
            BinaryPrimitives.WriteInt16LittleEndian(monoOutput.Slice(i * 2, 2), mixed);
        }

        return outBytes;
    }

    /// <summary>
    /// Computes normalized meter level [0..1] and dBFS [-60..0] from 16-bit little-endian PCM.
    /// </summary>
    public static (double NormalizedLevel, double DbFs) CalculateMeterLevel(ReadOnlySpan<byte> pcm16)
    {
        int sampleCount = pcm16.Length / 2;
        if (sampleCount == 0)
            return (0.0, -60.0);

        double sumSquares = 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            short sample = BinaryPrimitives.ReadInt16LittleEndian(pcm16.Slice(i * 2, 2));
            double normalized = sample / 32768.0;
            sumSquares += normalized * normalized;
        }

        double rms = Math.Sqrt(sumSquares / sampleCount);
        if (rms <= 1e-6)
            return (0.0, -60.0);

        double db = 20.0 * Math.Log10(rms);
        double clampedDb = Math.Clamp(db, -60.0, 0.0);
        double meter = (clampedDb + 60.0) / 60.0;
        return (meter, clampedDb);
    }

    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "Unknown";

        char[] invalid = Path.GetInvalidFileNameChars();
        Span<char> buffer = stackalloc char[Math.Min(name.Length, 64)];
        int len = 0;
        foreach (char c in name.Trim())
        {
            if (len >= buffer.Length)
                break;
            buffer[len++] = Array.IndexOf(invalid, c) >= 0 || c == ' ' ? '_' : c;
        }

        string cleaned = new string(buffer[..len]).Trim('_', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "Unknown" : cleaned;
    }
}
