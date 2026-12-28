using System.Buffers.Binary;

namespace KookRecorder.Core.Audio;

/// <summary>
/// Streaming standard 44-byte RIFF/WAVE PCM writer with zero-allocation silence padding.
/// </summary>
public sealed class WavFileWriter : IAudioTrackSink
{
    private const int HeaderSize = 44;
    private static readonly byte[] ZeroBuffer = new byte[32768];

    private readonly FileStream _stream;
    private readonly int _sampleRate;
    private readonly short _channels;
    private readonly short _bitsPerSample;
    private readonly int _bytesPerFrame;
    private readonly long _checkpointIntervalBytes;
    private long _dataBytesWritten;
    private long _lastCheckpointBytes;
    private bool _finalized;
    private bool _disposed;

    public string FilePath { get; }
    public long DataBytesWritten => _dataBytesWritten;
    public long InputPcmBytesWritten => _dataBytesWritten;
    public long CurrentOutputFileBytes => HeaderSize + _dataBytesWritten;
    public long FramesWritten => _dataBytesWritten / _bytesPerFrame;

    public WavFileWriter(string filePath, int sampleRate = PcmFormat.SampleRate, int channels = PcmFormat.InputChannels, int bitsPerSample = PcmFormat.BitsPerSample)
    {
        FilePath = filePath;
        _sampleRate = sampleRate;
        _channels = (short)channels;
        _bitsPerSample = (short)bitsPerSample;
        _bytesPerFrame = channels * (bitsPerSample / 8);
        // Periodically checkpoint WAV header (~every 15s of audio) so even unexpected power loss leaves playable WAVs
        _checkpointIntervalBytes = (long)sampleRate * _bytesPerFrame * 15;

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _stream = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 65536);
        // Reserve 44 bytes for RIFF header
        _stream.Write(ZeroBuffer, 0, HeaderSize);
    }

    public void WritePcm(ReadOnlySpan<byte> pcmBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finalized)
            throw new InvalidOperationException("WAV file has already been finalized.");
        if (pcmBytes.IsEmpty)
            return;

        _stream.Write(pcmBytes);
        _dataBytesWritten += pcmBytes.Length;
        MaybeCheckpointHeader();
    }

    public void WriteSilenceFrames(long frameCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finalized)
            throw new InvalidOperationException("WAV file has already been finalized.");
        if (frameCount <= 0)
            return;

        long remainingBytes = frameCount * _bytesPerFrame;
        while (remainingBytes > 0)
        {
            int chunk = (int)Math.Min(remainingBytes, ZeroBuffer.Length);
            // Keep writes aligned to frame size
            chunk -= chunk % _bytesPerFrame;
            if (chunk <= 0)
                chunk = (int)remainingBytes;

            _stream.Write(ZeroBuffer, 0, chunk);
            _dataBytesWritten += chunk;
            remainingBytes -= chunk;
        }
    }

    public void Complete() => FinalizeHeader();

    public void FinalizeHeader()
    {
        if (_finalized || _disposed)
            return;

        _finalized = true;
        WriteHeaderAndFlush(seekBackToEnd: false);
    }

    private void MaybeCheckpointHeader()
    {
        if (_dataBytesWritten - _lastCheckpointBytes < _checkpointIntervalBytes)
            return;

        WriteHeaderAndFlush(seekBackToEnd: true);
        _lastCheckpointBytes = _dataBytesWritten;
    }

    private void WriteHeaderAndFlush(bool seekBackToEnd)
    {
        _stream.Flush();

        uint dataChunkSize = (uint)Math.Min(_dataBytesWritten, uint.MaxValue - HeaderSize);
        uint riffChunkSize = dataChunkSize + (HeaderSize - 8);
        int byteRate = _sampleRate * _bytesPerFrame;
        short blockAlign = (short)_bytesPerFrame;

        Span<byte> header = stackalloc byte[HeaderSize];
        // "RIFF"
        header[0] = (byte)'R'; header[1] = (byte)'I'; header[2] = (byte)'F'; header[3] = (byte)'F';
        BinaryPrimitives.WriteUInt32LittleEndian(header[4..8], riffChunkSize);
        // "WAVE"
        header[8] = (byte)'W'; header[9] = (byte)'A'; header[10] = (byte)'V'; header[11] = (byte)'E';
        // "fmt "
        header[12] = (byte)'f'; header[13] = (byte)'m'; header[14] = (byte)'t'; header[15] = (byte)' ';
        BinaryPrimitives.WriteUInt32LittleEndian(header[16..20], 16); // PCM subchunk size
        BinaryPrimitives.WriteUInt16LittleEndian(header[20..22], 1);  // AudioFormat = 1 (PCM)
        BinaryPrimitives.WriteUInt16LittleEndian(header[22..24], (ushort)_channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header[24..28], (uint)_sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header[28..32], (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header[32..34], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header[34..36], (ushort)_bitsPerSample);
        // "data"
        header[36] = (byte)'d'; header[37] = (byte)'a'; header[38] = (byte)'t'; header[39] = (byte)'a';
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..44], dataChunkSize);

        _stream.Seek(0, SeekOrigin.Begin);
        _stream.Write(header);
        if (seekBackToEnd)
            _stream.Seek(0, SeekOrigin.End);
        _stream.Flush();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            FinalizeHeader();
        }
        finally
        {
            _disposed = true;
            _stream.Dispose();
        }
    }
}
