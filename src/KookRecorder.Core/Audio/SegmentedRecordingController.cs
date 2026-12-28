using System.Collections.Concurrent;
using System.Text.Json;
using KookRecorder.Core.Models;

namespace KookRecorder.Core.Audio;

/// <summary>
/// Manages continuous multitrack recording with optional automatic time-based slicing
/// (e.g., 30 min / 60 min / 120 min). Rotates segments atomically so incoming audio frames
/// are never dropped while finished slices are finalized and transcoded in the background.
/// </summary>
public sealed class SegmentedRecordingController : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ITimeSource _timeSource;
    private readonly long _recordingStartTick;
    private readonly DateTimeOffset _startedAt;
    private readonly string _guildName;
    private readonly string _channelName;
    private readonly ulong _channelId;
    private readonly int _outputChannels;
    private readonly AudioExportFormat _exportFormat;
    private readonly bool _keepOriginalWav;
    private readonly TimeSpan? _sliceDuration;
    private readonly Action<string>? _onLog;
    private readonly Func<IReadOnlyList<string>>? _getLogsSnapshot;

    private readonly object _stateLock = new();
    private readonly List<Task> _backgroundFinalizations = [];
    private readonly ConcurrentBag<SessionMetadata> _completedSegments = [];
    private readonly CancellationTokenSource _timerCts = new();
    private readonly Task? _rotationMonitorTask;

    private volatile MultitrackSession? _currentSegment;
    private int _currentSegmentIndex = 1;
    private int _completedSegmentCount;
    private bool _stopped;
    private bool _disposed;

    public string OutputDirectory { get; }
    public bool IsSlicingEnabled => _sliceDuration.HasValue;
    public bool IsRealtimeStreaming => _currentSegment?.IsRealtimeStreaming ?? false;
    public int SliceDurationMinutes => _sliceDuration.HasValue ? (int)Math.Round(_sliceDuration.Value.TotalMinutes) : 0;
    public double SliceDurationSeconds => _sliceDuration?.TotalSeconds ?? 0.0;
    public int CurrentSegmentIndex => Volatile.Read(ref _currentSegmentIndex);
    public int CompletedSegmentCount => Volatile.Read(ref _completedSegmentCount);
    public double TotalElapsedSeconds => _timeSource.GetElapsedSeconds(_recordingStartTick);
    public double CurrentSegmentElapsedSeconds => _currentSegment?.ElapsedSeconds ?? 0.0;
    public int CurrentSegmentTrackCount => _currentSegment?.TrackCount ?? 0;
    public long CurrentSegmentBytesWritten => _currentSegment?.TotalBytesWritten ?? 0;

    public event Action<SessionMetadata>? SegmentSaved;

    public SegmentedRecordingController(
        string rootOutputDirectory,
        string guildName,
        string channelName,
        ulong channelId,
        int outputChannels,
        AudioExportFormat exportFormat,
        bool keepOriginalWav,
        TimeSpan? sliceDuration,
        ITimeSource? timeSource = null,
        Action<string>? onLog = null,
        Func<IReadOnlyList<string>>? getLogsSnapshot = null,
        bool enableBackgroundTimer = true)
    {
        _timeSource = timeSource ?? StopwatchTimeSource.Instance;
        _guildName = guildName;
        _channelName = channelName;
        _channelId = channelId;
        _outputChannels = outputChannels is 1 or 2 ? outputChannels : 2;
        _exportFormat = exportFormat;
        _keepOriginalWav = keepOriginalWav;
        _sliceDuration = sliceDuration is { TotalSeconds: > 0 } ? sliceDuration : null;
        _onLog = onLog;
        _getLogsSnapshot = getLogsSnapshot;

        _startedAt = DateTimeOffset.Now;
        _recordingStartTick = _timeSource.GetTimestamp();

        string safeChannel = PcmFormat.SanitizeFileName(channelName);
        OutputDirectory = Path.Combine(rootOutputDirectory, $"{_startedAt:yyyy-MM-dd_HH-mm-ss}_{safeChannel}");
        Directory.CreateDirectory(OutputDirectory);

        _currentSegment = CreateSegmentSession(1);

        if (_sliceDuration.HasValue && enableBackgroundTimer)
        {
            _rotationMonitorTask = Task.Run(() => MonitorSliceRotationAsync(_timerCts.Token));
        }
    }

    private MultitrackSession CreateSegmentSession(int segmentIndex)
    {
        string segmentDir = _sliceDuration.HasValue
            ? Path.Combine(OutputDirectory, $"part_{segmentIndex:D3}_{DateTimeOffset.Now:HH-mm-ss}")
            : OutputDirectory;

        return new MultitrackSession(
            rootOutputDirectory: OutputDirectory,
            guildName: _guildName,
            channelName: _channelName,
            channelId: _channelId,
            outputChannels: _outputChannels,
            timeSource: _timeSource,
            explicitSessionDirectory: segmentDir,
            segmentIndex: segmentIndex,
            exportFormat: _exportFormat,
            keepOriginalWav: _keepOriginalWav);
    }

    public bool TryGetCurrentTrackStats(ulong userId, out double activeSeconds, out long totalBytes)
    {
        MultitrackSession? current = _currentSegment;
        if (current is not null)
            return current.TryGetTrackStats(userId, out activeSeconds, out totalBytes);

        activeSeconds = 0;
        totalBytes = 0;
        return false;
    }

    public void WriteUserFrame(ulong userId, string displayName, ReadOnlySpan<byte> stereoPcm)
    {
        if (_stopped)
            return;

        if (_sliceDuration.HasValue)
            CheckAndRotateIfDue();

        MultitrackSession? seg = _currentSegment;
        seg?.WriteUserFrame(userId, displayName, stereoPcm);
    }

    /// <summary>
    /// Checks whether the active segment has reached the configured slice duration and atomically
    /// rotates to the next segment without blocking incoming audio.
    /// </summary>
    public bool CheckAndRotateIfDue()
    {
        if (!_sliceDuration.HasValue || _stopped)
            return false;

        MultitrackSession? current = _currentSegment;
        if (current is null || current.ElapsedSeconds < _sliceDuration.Value.TotalSeconds)
            return false;

        MultitrackSession? finishedSegment = null;
        int finishedIndex = 0;
        int nextIndex = 0;

        lock (_stateLock)
        {
            if (_stopped || _currentSegment is null)
                return false;

            if (_currentSegment.ElapsedSeconds < _sliceDuration.Value.TotalSeconds)
                return false;

            finishedSegment = _currentSegment;
            finishedIndex = _currentSegmentIndex;
            nextIndex = finishedIndex + 1;

            MultitrackSession nextSegment = CreateSegmentSession(nextIndex);
            _currentSegment = nextSegment;
            Volatile.Write(ref _currentSegmentIndex, nextIndex);

            Task finalizeTask = Task.Run(() => FinalizeCompletedSliceAsync(finishedSegment, finishedIndex));
            _backgroundFinalizations.Add(finalizeTask);
        }

        _onLog?.Invoke($"切片时间已到，已无缝切换至第 {nextIndex} 段；第 {finishedIndex} 段正在后台对齐保存...");
        return true;
    }

    private async Task MonitorSliceRotationAsync(CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                CheckAndRotateIfDue();
            }
        }
        catch (OperationCanceledException)
        {
            // Normal stop
        }
    }

    private async Task FinalizeCompletedSliceAsync(MultitrackSession segment, int segmentIndex)
    {
        try
        {
            if (segment.TrackCount == 0)
            {
                segment.Dispose();
                TryDeleteDirectoryIfEmpty(segment.SessionDirectory);
                _onLog?.Invoke($"第 {segmentIndex} 段无人发言，已跳过空切片保存。");
                return;
            }

            IReadOnlyList<string>? logs = _getLogsSnapshot?.Invoke();
            SessionMetadata meta = await segment
                .StopAndFinalizeAsync(_exportFormat, _keepOriginalWav, _onLog, logs)
                .ConfigureAwait(false);

            _completedSegments.Add(meta);
            Interlocked.Increment(ref _completedSegmentCount);
            string sizeStr = FormatBytes(meta.TotalExportBytes);
            _onLog?.Invoke($"第 {segmentIndex} 段已安全落盘：{Path.GetFileName(meta.SessionDirectory)}（{meta.Tracks.Count} 轨，{meta.ExportFormat}，{sizeStr}，时长 {meta.DurationSeconds:F1}s）");
            SegmentSaved?.Invoke(meta);
        }
        catch (Exception ex)
        {
            _onLog?.Invoke($"第 {segmentIndex} 段后台保存失败: {ex.Message}");
            segment.Dispose();
        }
    }

    public async Task<RecordingSummary> StopAndFinalizeAllAsync(CancellationToken cancellationToken = default)
    {
        MultitrackSession? finalSegment;
        int finalIndex;
        List<Task> pendingTasks;

        lock (_stateLock)
        {
            if (_stopped)
                throw new InvalidOperationException("Recording controller has already been stopped.");

            _stopped = true;
            _timerCts.Cancel();

            finalSegment = _currentSegment;
            _currentSegment = null;
            finalIndex = _currentSegmentIndex;
            pendingTasks = [.. _backgroundFinalizations];
        }

        if (_rotationMonitorTask is not null)
        {
            try { await _rotationMonitorTask.ConfigureAwait(false); } catch { }
        }

        if (finalSegment is not null)
        {
            if (IsSlicingEnabled && finalSegment.TrackCount == 0 && _completedSegments.Count > 0)
            {
                finalSegment.Dispose();
                TryDeleteDirectoryIfEmpty(finalSegment.SessionDirectory);
                _onLog?.Invoke($"最后一段（第 {finalIndex} 段）无人发言，已自动忽略空切片。");
            }
            else
            {
                IReadOnlyList<string>? logs = _getLogsSnapshot?.Invoke();
                SessionMetadata finalMeta = await finalSegment
                    .StopAndFinalizeAsync(_exportFormat, _keepOriginalWav, _onLog, logs, cancellationToken)
                    .ConfigureAwait(false);
                _completedSegments.Add(finalMeta);
                Interlocked.Increment(ref _completedSegmentCount);
            }
        }

        if (pendingTasks.Count > 0)
        {
            _onLog?.Invoke($"正在等待 {pendingTasks.Count} 个后台切片完成压缩导出...");
            await Task.WhenAll(pendingTasks).ConfigureAwait(false);
        }

        List<SessionMetadata> orderedSegments = _completedSegments
            .OrderBy(s => s.SegmentIndex)
            .ToList();

        var summary = new RecordingSummary
        {
            OutputDirectory = OutputDirectory,
            GuildName = _guildName,
            ChannelName = _channelName,
            ChannelId = _channelId,
            SliceDurationMinutes = SliceDurationMinutes,
            ExportFormat = orderedSegments.FirstOrDefault()?.ExportFormat ?? _exportFormat.ToString(),
            StartedAt = _startedAt,
            EndedAt = DateTimeOffset.Now,
            TotalDurationSeconds = Math.Round(TotalElapsedSeconds, 3),
            TotalExportBytes = orderedSegments.Sum(s => s.TotalExportBytes),
            SavedSegmentCount = orderedSegments.Count,
            Segments = orderedSegments
        };

        if (IsSlicingEnabled)
        {
            string summaryPath = Path.Combine(OutputDirectory, "recording_summary.json");
            string json = JsonSerializer.Serialize(summary, JsonOptions);
            await File.WriteAllTextAsync(summaryPath, json, cancellationToken).ConfigureAwait(false);
        }

        return summary;
    }

    private static void TryDeleteDirectoryIfEmpty(string dir)
    {
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch
        {
            // Non-fatal
        }
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / (1024.0 * 1024.0):F2} MB"
            : $"{bytes / 1024.0:F1} KB";

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _stopped = true;
        try { _timerCts.Cancel(); } catch { }
        _timerCts.Dispose();
        _currentSegment?.Dispose();
        _currentSegment = null;
    }
}
