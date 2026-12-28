using System.Collections.Concurrent;
using System.Text.Json;
using KookRecorder.Core.Models;

namespace KookRecorder.Core.Audio;

/// <summary>
/// Coordinates all participant tracks for one synchronized multitrack recording session.
/// Supports real-time FFmpeg streaming compression (FLAC / OGG Opus / M4A) with zero temp WAV buildup,
/// as well as classic WAV recording (and post-export when KeepOriginalWav is requested).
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
    public int SegmentIndex { get; }
    public int OutputChannels { get; }
    public AudioExportFormat ConfiguredExportFormat { get; }
    public bool KeepOriginalWav { get; }
    public bool IsRealtimeStreaming { get; }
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
        int outputChannels = 2,
        ITimeSource? timeSource = null,
        string? explicitSessionDirectory = null,
        int segmentIndex = 1,
        AudioExportFormat exportFormat = AudioExportFormat.Wav,
        bool keepOriginalWav = false)
    {
        _timeSource = timeSource ?? StopwatchTimeSource.Instance;
        GuildName = guildName;
        ChannelName = channelName;
        ChannelId = channelId;
        SegmentIndex = segmentIndex;
        OutputChannels = outputChannels is 1 or 2 ? outputChannels : 2;
        ConfiguredExportFormat = exportFormat;
        KeepOriginalWav = keepOriginalWav;
        IsRealtimeStreaming = exportFormat != AudioExportFormat.Wav
            && !keepOriginalWav
            && FlacExporter.IsFfmpegAvailable();

        StartedAtUtc = DateTimeOffset.Now;
        _startTick = _timeSource.GetTimestamp();

        if (!string.IsNullOrWhiteSpace(explicitSessionDirectory))
        {
            SessionDirectory = explicitSessionDirectory;
        }
        else
        {
            string safeChannel = PcmFormat.SanitizeFileName(channelName);
            string folderName = $"{StartedAtUtc:yyyy-MM-dd_HH-mm-ss}_{safeChannel}";
            SessionDirectory = Path.Combine(rootOutputDirectory, folderName);
        }

        Directory.CreateDirectory(SessionDirectory);
    }

    public AlignedTrackWriter GetOrCreateTrack(ulong userId, string displayName)
    {
        return _tracks.GetOrAdd(userId, id =>
        {
            string safeName = PcmFormat.SanitizeFileName(displayName);
            if (IsRealtimeStreaming)
            {
                string ext = FlacExporter.GetFileExtension(ConfiguredExportFormat);
                string filePath = Path.Combine(SessionDirectory, $"{safeName}_{id}{ext}");
                IAudioTrackSink sink = new FfmpegStreamingSink(filePath, ConfiguredExportFormat, PcmFormat.SampleRate, OutputChannels);
                return new AlignedTrackWriter(id, displayName, sink, OutputChannels);
            }
            else
            {
                string filePath = Path.Combine(SessionDirectory, $"{safeName}_{id}.wav");
                return new AlignedTrackWriter(id, displayName, filePath, OutputChannels);
            }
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
        AudioExportFormat? exportFormat = null,
        bool? keepOriginalWav = null,
        Action<string>? onLog = null,
        IReadOnlyList<string>? sessionLogs = null,
        CancellationToken cancellationToken = default)
    {
        AudioExportFormat targetFormat = exportFormat ?? ConfiguredExportFormat;
        bool keepWav = keepOriginalWav ?? KeepOriginalWav;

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
        }

        // Finalize all tracks (pad trailing silence & flush WAV header or FFmpeg EOF pipe)
        if (writers.Count > 0)
        {
            await Task.WhenAll(writers.Select(w => Task.Run(() => w.FinalizeToSamples(finalSamples), cancellationToken)))
                .ConfigureAwait(false);
        }

        var trackMetas = new List<TrackMetadata>(writers.Count);
        AudioExportFormat actualFormat;

        if (IsRealtimeStreaming)
        {
            // Already encoded directly to targetFormat in real time!
            actualFormat = ConfiguredExportFormat;
        }
        else
        {
            bool needsPostTranscode = targetFormat != AudioExportFormat.Wav;
            bool canTranscode = needsPostTranscode && FlacExporter.IsFfmpegAvailable();
            actualFormat = canTranscode ? targetFormat : AudioExportFormat.Wav;

            if (needsPostTranscode && !canTranscode)
                onLog?.Invoke("未检测到本地 FFmpeg，已自动回退保留无损 WAV 文件。");

            if (canTranscode)
            {
                foreach (AlignedTrackWriter writer in writers)
                {
                    try
                    {
                        onLog?.Invoke($"正在转码导出 ({targetFormat}): {writer.FileName} ...");
                        string exportedPath = await FlacExporter
                            .ExportFromWavAsync(writer.FilePath, targetFormat, keepWav, cancellationToken)
                            .ConfigureAwait(false);
                        trackMetas.Add(BuildTrackMeta(writer, exportedPath));
                    }
                    catch (Exception ex)
                    {
                        onLog?.Invoke($"转码失败 ({writer.FileName})，已保留原 WAV: {ex.Message}");
                        trackMetas.Add(BuildTrackMeta(writer, writer.FilePath));
                    }
                }
            }
        }

        if (trackMetas.Count == 0 && writers.Count > 0)
        {
            foreach (AlignedTrackWriter writer in writers)
                trackMetas.Add(BuildTrackMeta(writer, writer.FilePath));
        }

        long totalExportBytes = trackMetas.Sum(t => t.FileSizeBytes);

        var metadata = new SessionMetadata
        {
            SessionDirectory = SessionDirectory,
            GuildName = GuildName,
            ChannelName = ChannelName,
            ChannelId = ChannelId,
            SegmentIndex = SegmentIndex,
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

    private static TrackMetadata BuildTrackMeta(AlignedTrackWriter writer, string finalPath) => new()
    {
        UserId = writer.UserId,
        DisplayName = writer.DisplayName,
        FileName = Path.GetFileName(finalPath),
        FileSizeBytes = File.Exists(finalPath) ? new FileInfo(finalPath).Length : 0,
        TotalSamples = writer.WrittenSamples,
        ActiveAudioSeconds = Math.Round(writer.ActiveAudioSamples / (double)PcmFormat.SampleRate, 3),
        PacketCount = writer.PacketCount,
        SilenceGapCount = writer.SilenceGapCount
    };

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
