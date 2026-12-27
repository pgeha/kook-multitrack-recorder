using System.Collections.Concurrent;
using System.Text.Json;
using KookRecorder.Core.Models;

namespace KookRecorder.Core.Audio;

/// <summary>
/// Coordinates all participant tracks for one synchronized multitrack recording session.
/// </summary>
public sealed class MultitrackSession : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly ITimeSource _timeSource;
    private readonly long _startTick;
    private readonly ConcurrentDictionary<ulong, AlignedTrackWriter> _tracks = new();
    private readonly object _finalizeLock = new();
    private bool _stopped;

    public string SessionDirectory { get; }
    public string GuildName { get; }
    public string ChannelName { get; }
    public ulong ChannelId { get; }
    public int OutputChannels { get; }
    public DateTimeOffset StartedAtUtc { get; }

    public double ElapsedSeconds => _timeSource.GetElapsedSeconds(_startTick);
    public int TrackCount => _tracks.Count;

    public long TotalBytesWritten
    {
        get
        {
            long sum = 0;
            foreach (var track in _tracks.Values)
                sum += track.TotalBytesWritten;
            return sum;
        }
    }

    public MultitrackSession(
        string rootOutputDirectory,
        string guildName,
        string channelName,
        ulong channelId,
        int outputChannels = 1,
        ITimeSource? timeSource = null)
    {
        _timeSource = timeSource ?? StopwatchTimeSource.Instance;
        GuildName = guildName;
        ChannelName = channelName;
        ChannelId = channelId;
        OutputChannels = outputChannels is 1 or 2 ? outputChannels : 1;
        StartedAtUtc = DateTimeOffset.Now;
        _startTick = _timeSource.GetTimestamp();

        string safeChannel = PcmFormat.SanitizeFileName(channelName);
        string folderName = $"{StartedAtUtc:yyyy-MM-dd_HH-mm-ss}_{safeChannel}";
        SessionDirectory = Path.Combine(rootOutputDirectory, folderName);
        Directory.CreateDirectory(SessionDirectory);
    }

    public AlignedTrackWriter GetOrCreateTrack(ulong userId, string displayName)
    {
        return _tracks.GetOrAdd(userId, id =>
        {
            string safeName = PcmFormat.SanitizeFileName(displayName);
            string filePath = Path.Combine(SessionDirectory, $"{safeName}_{id}.wav");
            return new AlignedTrackWriter(id, displayName, filePath, OutputChannels);
        });
    }

    public bool TryGetTrackStats(ulong userId, out double activeSeconds, out long totalBytes)
    {
        if (_tracks.TryGetValue(userId, out AlignedTrackWriter? writer))
        {
            activeSeconds = writer.ActiveAudioSamples / (double)PcmFormat.SampleRate;
            totalBytes = writer.TotalBytesWritten;
            return true;
        }

        activeSeconds = 0;
        totalBytes = 0;
        return false;
    }

    public void WriteUserFrame(ulong userId, string displayName, ReadOnlySpan<byte> stereoPcm)
    {
        if (_stopped)
            return;

        double elapsed = _timeSource.GetElapsedSeconds(_startTick);
        AlignedTrackWriter track = GetOrCreateTrack(userId, displayName);
        track.UpdateDisplayName(displayName);
        track.WriteStereoFrame(stereoPcm, elapsed);
    }

    public async Task<SessionMetadata> StopAndFinalizeAsync(
        AudioExportFormat exportFormat = AudioExportFormat.Wav,
        bool keepOriginalWav = false,
        Action<string>? onLog = null,
        IReadOnlyList<string>? sessionLogs = null,
        CancellationToken cancellationToken = default)
    {
        long finalSamples;
        DateTimeOffset endedAt;
        List<AlignedTrackWriter> writers;

        lock (_finalizeLock)
        {
            if (_stopped)
                throw new InvalidOperationException("Session is already stopped.");
            _stopped = true;

            endedAt = DateTimeOffset.Now;
            long elapsedSamples = Math.Max(0, (long)Math.Round(_timeSource.GetElapsedSeconds(_startTick) * PcmFormat.SampleRate));
            writers = _tracks.Values.OrderBy(t => t.UserId).ToList();

            long maxWritten = writers.Count > 0 ? writers.Max(w => w.WrittenSamples) : 0;
            finalSamples = Math.Max(elapsedSamples, maxWritten);

            foreach (AlignedTrackWriter writer in writers)
                writer.FinalizeToSamples(finalSamples);
        }

        var trackMetas = new List<TrackMetadata>(writers.Count);
        bool needsTranscode = exportFormat != AudioExportFormat.Wav;
        bool canTranscode = needsTranscode && FlacExporter.IsFfmpegAvailable();
        AudioExportFormat actualFormat = canTranscode ? exportFormat : AudioExportFormat.Wav;

        if (needsTranscode && !canTranscode)
            onLog?.Invoke("未检测到本地 FFmpeg，已自动回退保留无损 WAV 文件。");

        long totalExportBytes = 0;
        foreach (AlignedTrackWriter writer in writers)
        {
            string finalFilePath = writer.FilePath;
            if (canTranscode)
            {
                try
                {
                    onLog?.Invoke($"正在压缩导出 ({exportFormat}): {writer.FileName} ...");
                    finalFilePath = await FlacExporter
                        .ExportFromWavAsync(writer.FilePath, exportFormat, keepOriginalWav, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    onLog?.Invoke($"转码失败 ({writer.FileName})，已保留原 WAV: {ex.Message}");
                    finalFilePath = writer.FilePath;
                }
            }

            long fileSize = File.Exists(finalFilePath) ? new FileInfo(finalFilePath).Length : 0;
            totalExportBytes += fileSize;

            trackMetas.Add(new TrackMetadata
            {
                UserId = writer.UserId,
                DisplayName = writer.DisplayName,
                FileName = Path.GetFileName(finalFilePath),
                FileSizeBytes = fileSize,
                TotalSamples = writer.WrittenSamples,
                ActiveAudioSeconds = Math.Round(writer.ActiveAudioSamples / (double)PcmFormat.SampleRate, 3),
                PacketCount = writer.PacketCount,
                SilenceGapCount = writer.SilenceGapCount
            });
        }

        var metadata = new SessionMetadata
        {
            SessionDirectory = SessionDirectory,
            GuildName = GuildName,
            ChannelName = ChannelName,
            ChannelId = ChannelId,
            ExportFormat = actualFormat.ToString(),
            SampleRate = PcmFormat.SampleRate,
            Channels = OutputChannels,
            BitsPerSample = PcmFormat.BitsPerSample,
            StartedAt = StartedAtUtc,
            EndedAt = endedAt,
            DurationSeconds = Math.Round(finalSamples / (double)PcmFormat.SampleRate, 3),
            TotalSamplesPerTrack = finalSamples,
            TotalExportBytes = totalExportBytes,
            Tracks = trackMetas
        };

        string metaPath = Path.Combine(SessionDirectory, "session_meta.json");
        string json = JsonSerializer.Serialize(metadata, JsonOptions);
        await File.WriteAllTextAsync(metaPath, json, cancellationToken).ConfigureAwait(false);

        if (sessionLogs is { Count: > 0 })
        {
            string logPath = Path.Combine(SessionDirectory, "session.log");
            await File.WriteAllLinesAsync(logPath, sessionLogs, cancellationToken).ConfigureAwait(false);
        }

        return metadata;
    }

    public void Dispose()
    {
        lock (_finalizeLock)
        {
            _stopped = true;
            foreach (AlignedTrackWriter writer in _tracks.Values)
                writer.Dispose();
        }
    }
}
