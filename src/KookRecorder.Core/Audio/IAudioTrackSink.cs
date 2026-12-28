namespace KookRecorder.Core.Audio;

/// <summary>
/// Abstraction for a per-user audio track sink (either uncompressed WAV or real-time FFmpeg streaming encoder).
/// </summary>
public interface IAudioTrackSink : IDisposable
{
    string FilePath { get; }
    long InputPcmBytesWritten { get; }
    long CurrentOutputFileBytes { get; }
    void WritePcm(ReadOnlySpan<byte> pcmBytes);
    void WriteSilenceFrames(long frameCount);
    void Complete();
}
