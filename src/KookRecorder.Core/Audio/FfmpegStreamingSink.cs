using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using KookRecorder.Core.Models;

namespace KookRecorder.Core.Audio;

/// <summary>
/// Real-time streaming audio encoder backed by a single-threaded (-threads 1) FFmpeg process.
/// Decouples incoming WebRTC PCM writes from disk/pipe I/O using a bounded channel so low-core
/// servers (1-2 vCPU) sustain smooth, low-CPU (~1-3%), low-disk-I/O recording without temp WAV files.
/// </summary>
public sealed class FfmpegStreamingSink : IAudioTrackSink
{
    private readonly record struct PcmChunk(byte[] Buffer, int Length, bool Pooled);

    private const int SilenceChunkBytes = 32768;
    private static readonly byte[] SharedSilenceBuffer = new byte[SilenceChunkBytes];

    private readonly Process _process;
    private readonly Channel<PcmChunk> _channel;
    private readonly Task _pumpTask;
    private readonly StringBuilder _stderr = new();
    private readonly object _stderrLock = new();
    private readonly int _bytesPerFrame;

    private long _inputPcmBytesWritten;
    private long _cachedOutputBytes;
    private long _lastFileStatTick;
    private bool _completed;
    private bool _disposed;

    public string FilePath { get; }
    public AudioExportFormat Format { get; }
    public long InputPcmBytesWritten => Volatile.Read(ref _inputPcmBytesWritten);

    public long CurrentOutputFileBytes
    {
        get
        {
            long now = Stopwatch.GetTimestamp();
            long elapsedMs = (now - Volatile.Read(ref _lastFileStatTick)) * 1000 / Stopwatch.Frequency;
            if (elapsedMs >= 500 || _completed)
            {
                try
                {
                    if (File.Exists(FilePath))
                        Volatile.Write(ref _cachedOutputBytes, new FileInfo(FilePath).Length);
                }
                catch
                {
                    // Non-fatal while file is actively written
                }
                Volatile.Write(ref _lastFileStatTick, now);
            }

            return Volatile.Read(ref _cachedOutputBytes);
        }
    }

    public FfmpegStreamingSink(
        string filePath,
        AudioExportFormat format,
        int sampleRate = PcmFormat.SampleRate,
        int channels = PcmFormat.InputChannels)
    {
        if (format == AudioExportFormat.Wav)
            throw new ArgumentException("Use WavFileWriter for uncompressed WAV.", nameof(format));

        FilePath = filePath;
        Format = format;
        _bytesPerFrame = channels * PcmFormat.BytesPerSample;

        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        // Keep CPU & memory footprint tiny on 1-2 vCPU servers
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-threads");
        psi.ArgumentList.Add("1");

        // Raw PCM input via stdin pipe
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("s16le");
        psi.ArgumentList.Add("-ar");
        psi.ArgumentList.Add(sampleRate.ToString());
        psi.ArgumentList.Add("-ac");
        psi.ArgumentList.Add(channels.ToString());
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("pipe:0");

        switch (format)
        {
            case AudioExportFormat.Flac:
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("flac");
                psi.ArgumentList.Add("-compression_level");
                psi.ArgumentList.Add("5"); // 800x realtime, only 0.3% larger than level 8
                psi.ArgumentList.Add("-flush_packets");
                psi.ArgumentList.Add("1");
                break;

            case AudioExportFormat.OggOpus128:
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("libopus");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("128k");
                psi.ArgumentList.Add("-vbr");
                psi.ArgumentList.Add("on");
                psi.ArgumentList.Add("-compression_level");
                psi.ArgumentList.Add("5");
                psi.ArgumentList.Add("-application");
                psi.ArgumentList.Add("audio");
                psi.ArgumentList.Add("-flush_packets");
                psi.ArgumentList.Add("1");
                break;

            case AudioExportFormat.M4aAac192:
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                // Fragmented MP4 ensures crash/power-loss safety while streaming
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+frag_keyframe+empty_moov");
                psi.ArgumentList.Add("-flush_packets");
                psi.ArgumentList.Add("1");
                break;

            default:
                throw new NotSupportedException($"Unsupported streaming format: {format}");
        }

        psi.ArgumentList.Add(filePath);

        _process = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 FFmpeg 实时压缩进程。");

        // Always drain stderr asynchronously to prevent pipe deadlocks
        _process.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrEmpty(e.Data))
                return;
            lock (_stderrLock)
            {
                if (_stderr.Length < 4096)
                    _stderr.AppendLine(e.Data);
            }
        };
        _process.BeginErrorReadLine();

        // Bounded queue (~512 chunks = ~30s burst buffer) prevents OOM while decoupling RTP thread from disk I/O
        _channel = Channel.CreateBounded<PcmChunk>(new BoundedChannelOptions(512)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        _pumpTask = Task.Run(PumpToFfmpegAsync);
    }

    public void WritePcm(ReadOnlySpan<byte> pcmBytes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed || pcmBytes.IsEmpty)
            return;

        byte[] rented = ArrayPool<byte>.Shared.Rent(pcmBytes.Length);
        pcmBytes.CopyTo(rented);
        EnqueueChunk(new PcmChunk(rented, pcmBytes.Length, Pooled: true));
        Interlocked.Add(ref _inputPcmBytesWritten, pcmBytes.Length);
    }

    public void WriteSilenceFrames(long frameCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_completed || frameCount <= 0)
            return;

        long remainingBytes = frameCount * _bytesPerFrame;
        while (remainingBytes > 0)
        {
            int chunk = (int)Math.Min(remainingBytes, SilenceChunkBytes);
            chunk -= chunk % _bytesPerFrame;
            if (chunk <= 0)
                chunk = (int)remainingBytes;

            EnqueueChunk(new PcmChunk(SharedSilenceBuffer, chunk, Pooled: false));
            Interlocked.Add(ref _inputPcmBytesWritten, chunk);
            remainingBytes -= chunk;
        }
    }

    private void EnqueueChunk(PcmChunk chunk)
    {
        if (!_channel.Writer.TryWrite(chunk))
        {
            // Backpressure wait only if disk stalled for >30s
            if (!_channel.Writer.WaitToWriteAsync().AsTask().GetAwaiter().GetResult() ||
                !_channel.Writer.TryWrite(chunk))
            {
                if (chunk.Pooled)
                    ArrayPool<byte>.Shared.Return(chunk.Buffer);
            }
        }
    }

    private async Task PumpToFfmpegAsync()
    {
        Stream stdin = _process.StandardInput.BaseStream;
        try
        {
            await foreach (PcmChunk chunk in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    await stdin.WriteAsync(chunk.Buffer.AsMemory(0, chunk.Length)).ConfigureAwait(false);
                }
                finally
                {
                    if (chunk.Pooled)
                        ArrayPool<byte>.Shared.Return(chunk.Buffer);
                }
            }

            await stdin.FlushAsync().ConfigureAwait(false);
        }
        catch
        {
            // Process exited or pipe broken; drain remaining pooled buffers cleanly
            while (_channel.Reader.TryRead(out PcmChunk leftover))
            {
                if (leftover.Pooled)
                    ArrayPool<byte>.Shared.Return(leftover.Buffer);
            }
        }
        finally
        {
            try { _process.StandardInput.Close(); } catch { }
        }
    }

    public void Complete()
    {
        if (_completed || _disposed)
            return;

        _completed = true;
        _channel.Writer.TryComplete();

        try
        {
            _pumpTask.GetAwaiter().GetResult();
        }
        catch
        {
            // Ignore pump errors during shutdown
        }

        if (!_process.WaitForExit(15000))
        {
            try { _process.Kill(entireProcessTree: true); } catch { }
            throw new TimeoutException($"FFmpeg 实时压缩进程在结束时超时 ({Path.GetFileName(FilePath)})。");
        }

        if (_process.ExitCode != 0)
        {
            string err;
            lock (_stderrLock) { err = _stderr.ToString().Trim(); }
            throw new InvalidOperationException($"FFmpeg 实时压缩退出异常 (ExitCode={_process.ExitCode}): {err}");
        }

        if (File.Exists(FilePath))
            Volatile.Write(ref _cachedOutputBytes, new FileInfo(FilePath).Length);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        try
        {
            if (!_completed)
                Complete();
        }
        catch
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            catch { }
        }
        finally
        {
            _disposed = true;
            _process.Dispose();
        }
    }
}
