using System.Buffers;

namespace KookRecorder.Core.Audio;

/// <summary>
/// Manages one participant's time-aligned audio track within a multitrack recording session.
/// Works seamlessly with either WavFileWriter or FfmpegStreamingSink (real-time compression).
/// Thread-safe: handles user disconnect/reconnect (SSRC change) seamlessly into the same file.
/// </summary>
public sealed class AlignedTrackWriter : IDisposable
{
    private readonly object _gate = new();
    private readonly IAudioTrackSink _sink;
    private readonly int _outputChannels;
    private readonly long _jitterToleranceSamples;
    private bool _disposed;

    public ulong UserId { get; }
    public string DisplayName { get; private set; }
    public string FilePath => _sink.FilePath;
    public string FileName => Path.GetFileName(_sink.FilePath);

    public long WrittenSamples { get; private set; }
    public long ActiveAudioSamples { get; private set; }
    public long PacketCount { get; private set; }
    public long SilenceGapCount { get; private set; }
    public long TotalBytesWritten => _sink.CurrentOutputFileBytes;

    public AlignedTrackWriter(
        ulong userId,
        string displayName,
        string filePath,
        int outputChannels = 2,
        int jitterToleranceMs = 100)
        : this(
            userId,
            displayName,
            new WavFileWriter(filePath, PcmFormat.SampleRate, outputChannels is 1 or 2 ? outputChannels : 2, PcmFormat.BitsPerSample),
            outputChannels,
            jitterToleranceMs)
    {
    }

    public AlignedTrackWriter(
        ulong userId,
        string displayName,
        IAudioTrackSink sink,
        int outputChannels = 2,
        int jitterToleranceMs = 100)
    {
        UserId = userId;
        DisplayName = displayName;
        _sink = sink;
        _outputChannels = outputChannels is 1 or 2 ? outputChannels : 2;
        _jitterToleranceSamples = (long)Math.Round(jitterToleranceMs / 1000.0 * PcmFormat.SampleRate);
    }

    public void UpdateDisplayName(string displayName)
    {
        if (!string.IsNullOrWhiteSpace(displayName))
            DisplayName = displayName;
    }

    /// <summary>
    /// Writes a 48 kHz 16-bit stereo PCM frame aligned to the session's monotonic elapsed timeline.
    /// </summary>
    public void WriteStereoFrame(ReadOnlySpan<byte> stereoPcm, double elapsedSeconds)
    {
        if (stereoPcm.IsEmpty)
            return;

        int frameSamples = stereoPcm.Length / PcmFormat.InputBytesPerFrame;
        if (frameSamples <= 0)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            long nowSamples = Math.Max(0, (long)Math.Round(elapsedSeconds * PcmFormat.SampleRate));
            long targetStartSamples = Math.Max(0, nowSamples - frameSamples);
            long gap = targetStartSamples - WrittenSamples;

            if (gap > _jitterToleranceSamples)
            {
                _sink.WriteSilenceFrames(gap);
                WrittenSamples += gap;
                SilenceGapCount++;
            }

            if (_outputChannels == 2)
            {
                _sink.WritePcm(stereoPcm[..(frameSamples * PcmFormat.InputBytesPerFrame)]);
            }
            else
            {
                int monoByteCount = frameSamples * PcmFormat.BytesPerSample;
                byte[] rented = ArrayPool<byte>.Shared.Rent(monoByteCount);
                try
                {
                    int written = PcmFormat.DownmixStereoToMono(stereoPcm, rented.AsSpan(0, monoByteCount));
                    _sink.WritePcm(rented.AsSpan(0, written));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }

            WrittenSamples += frameSamples;
            ActiveAudioSamples += frameSamples;
            PacketCount++;
        }
    }

    /// <summary>
    /// Pads trailing silence so every track in the session shares the exact same sample length,
    /// then completes and closes the underlying sink (WAV header or FFmpeg streaming encoder).
    /// </summary>
    public void FinalizeToSamples(long targetTotalSamples)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            try
            {
                if (targetTotalSamples > WrittenSamples)
                {
                    long trailing = targetTotalSamples - WrittenSamples;
                    _sink.WriteSilenceFrames(trailing);
                    WrittenSamples += trailing;
                }

                _sink.Complete();
            }
            finally
            {
                _disposed = true;
                _sink.Dispose();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _sink.Dispose();
        }
    }
}
