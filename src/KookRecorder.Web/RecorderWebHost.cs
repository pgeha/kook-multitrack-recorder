using System.Collections.Concurrent;
using System.IO.Compression;
using KookRecorder.Core.Audio;
using KookRecorder.Core.Config;
using KookRecorder.Core.Models;
using KookRecorder.Core.Services;

namespace KookRecorder.Web;

public sealed record RecordingFolderItem(
    string FolderName,
    DateTimeOffset LastModified,
    int FileCount,
    int SegmentCount,
    long TotalBytes,
    bool IsActive);

public sealed class RecorderWebHost : IHostedService, IAsyncDisposable
{
    private readonly KookVoiceRecorderService _service = new();
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly object _configLock = new();
    private readonly ILogger<RecorderWebHost> _logger;

    private AppConfig _config;
    private string? _activeRecordingFolderName;

    public string AppDataDir { get; }
    public string RecordingsDir { get; }
    public string? EnvBotToken { get; }
    public AudioExportFormat FixedExportFormat { get; }
    public bool FixedExportMono { get; }
    public bool IsFfmpegAvailable { get; }

    public RecorderWebHost(ILogger<RecorderWebHost> logger)
    {
        _logger = logger;

        bool inContainer = string.Equals(
            Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"),
            "true",
            StringComparison.OrdinalIgnoreCase);

        AppDataDir = Environment.GetEnvironmentVariable("APP_DATA_DIR") is { Length: > 0 } appDir
            ? appDir
            : (inContainer ? "/appdata" : Path.Combine(AppContext.BaseDirectory, "appdata"));

        RecordingsDir = Environment.GetEnvironmentVariable("RECORDINGS_DIR") is { Length: > 0 } recDir
            ? recDir
            : (inContainer ? "/recordings" : Path.Combine(AppContext.BaseDirectory, "recordings"));

        Directory.CreateDirectory(AppDataDir);
        Directory.CreateDirectory(RecordingsDir);

        EnvBotToken = Environment.GetEnvironmentVariable("KOOK_BOT_TOKEN")?.Trim();
        if (string.IsNullOrWhiteSpace(EnvBotToken))
            EnvBotToken = null;

        IsFfmpegAvailable = FlacExporter.IsFfmpegAvailable();

        string? envFmt = Environment.GetEnvironmentVariable("EXPORT_FORMAT")?.Trim();
        if (!string.IsNullOrWhiteSpace(envFmt) && Enum.TryParse<AudioExportFormat>(envFmt, ignoreCase: true, out var parsedFmt))
            FixedExportFormat = parsedFmt;
        else
            FixedExportFormat = IsFfmpegAvailable ? AudioExportFormat.Flac : AudioExportFormat.Wav;

        FixedExportMono = string.Equals(
            Environment.GetEnvironmentVariable("EXPORT_MONO"),
            "true",
            StringComparison.OrdinalIgnoreCase);

        _config = AppConfig.Load(AppDataDir);
        _config.OutputDirectory = RecordingsDir;

        _service.LogReceived += OnServiceLog;
        _service.RecordingAutoFinalized += _ => _activeRecordingFolderName = null;

        AppendLog($"[{DateTime.Now:HH:mm:ss}] KOOK 多分轨语音录制服务 (Docker/Web) 已初始化。");
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 数据目录: {AppDataDir} | 录音目录: {RecordingsDir} | 编码格式: {FixedExportFormat} ({(FixedExportMono ? "单声道" : "双声道")}, {(IsFfmpegAvailable && FixedExportFormat != AudioExportFormat.Wav ? "实时流式压缩" : "WAV")})");
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        string? tokenToConnect = EnvBotToken ?? (_config.AutoConnectOnStartup ? _config.GetDecryptedToken() : null);
        if (!string.IsNullOrWhiteSpace(tokenToConnect))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    AppendLog($"[{DateTime.Now:HH:mm:ss}] 检测到自动连接配置，正在后台自动登录 KOOK Bot...");
                    await _service.ConnectBotAsync(tokenToConnect).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppendLog($"[{DateTime.Now:HH:mm:ss}] 启动自动连接失败: {ex.Message}");
                }
            });
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 收到停机信号，正在安全保存录制并断开 KOOK Bot...");
        await _service.DisposeAsync().ConfigureAwait(false);
    }

    private void OnServiceLog(string line) => AppendLog(line);

    private void AppendLog(string line)
    {
        _logs.Enqueue(line);
        while (_logs.Count > 300 && _logs.TryDequeue(out _)) { }
        _logger.LogInformation("{Line}", line);
    }

    public void ClearLogs()
    {
        while (_logs.TryDequeue(out _)) { }
    }

    public object GetStatusSnapshot(bool includeLogs = true)
    {
        AppConfig cfg;
        lock (_configLock)
        {
            cfg = _config;
        }

        return new
        {
            isBotConnected = _service.IsBotConnected,
            botDisplayName = _service.BotDisplayName,
            hasSavedToken = !string.IsNullOrWhiteSpace(EnvBotToken) || !string.IsNullOrWhiteSpace(cfg.GetDecryptedToken()),
            tokenFromEnv = !string.IsNullOrWhiteSpace(EnvBotToken),
            autoConnectOnStartup = cfg.AutoConnectOnStartup,
            sliceDurationMinutes = cfg.SliceDurationMinutes,
            sliceOptions = FlacExporter.SliceDurationOptions.Select(o => new { minutes = o.Minutes, label = o.Label }),
            exportFormat = FixedExportFormat.ToString(),
            exportMono = FixedExportMono,
            ffmpegAvailable = IsFfmpegAvailable,
            appDataDir = AppDataDir,
            recordingsDir = RecordingsDir,
            isInVoiceChannel = _service.IsInVoiceChannel,
            currentGuildName = _service.CurrentGuildName,
            currentChannelName = _service.CurrentChannelName,
            lastGuildId = cfg.LastGuildId?.ToString(),
            lastChannelId = cfg.LastChannelId?.ToString(),
            isRecording = _service.IsRecording,
            isRealtimeStreaming = _service.IsRealtimeStreaming,
            recordingElapsedSeconds = _service.RecordingElapsedSeconds,
            isSlicingEnabled = _service.IsSlicingEnabled,
            currentSegmentIndex = _service.CurrentSegmentIndex,
            completedSegmentCount = _service.CompletedSegmentCount,
            currentSegmentElapsedSeconds = _service.CurrentSegmentElapsedSeconds,
            sliceDurationSeconds = _service.SliceDurationSeconds,
            recordingTrackCount = _service.RecordingTrackCount,
            recordingTotalBytes = _service.RecordingTotalBytes,
            tracks = _service.IsInVoiceChannel ? _service.GetLiveTrackSnapshots() : Array.Empty<TrackStatusSnapshot>(),
            logs = includeLogs ? _logs.ToArray() : null
        };
    }

    public void UpdateConfig(bool? autoConnectOnStartup, int? sliceDurationMinutes)
    {
        lock (_configLock)
        {
            if (autoConnectOnStartup.HasValue)
                _config.AutoConnectOnStartup = autoConnectOnStartup.Value;

            if (sliceDurationMinutes.HasValue && sliceDurationMinutes.Value is 0 or 30 or 60 or 120)
                _config.SliceDurationMinutes = sliceDurationMinutes.Value;

            _config.Save(AppDataDir);
        }
    }

    public async Task ConnectBotAsync(string? token, bool? rememberToken, bool? autoConnectOnStartup, CancellationToken ct)
    {
        string effectiveToken;
        lock (_configLock)
        {
            if (rememberToken.HasValue)
                _config.RememberToken = rememberToken.Value;
            if (autoConnectOnStartup.HasValue)
                _config.AutoConnectOnStartup = autoConnectOnStartup.Value;

            effectiveToken = !string.IsNullOrWhiteSpace(token)
                ? token.Trim()
                : (EnvBotToken ?? _config.GetDecryptedToken());

            if (string.IsNullOrWhiteSpace(effectiveToken))
                throw new InvalidOperationException("请填写 KOOK Bot Token（或通过环境变量 KOOK_BOT_TOKEN 提供）。");

            if (!string.IsNullOrWhiteSpace(token) && string.IsNullOrWhiteSpace(EnvBotToken))
            {
                _config.RememberToken = true;
                _config.SetToken(effectiveToken);
            }

            _config.Save(AppDataDir);
        }

        await _service.ConnectBotAsync(effectiveToken, ct).ConfigureAwait(false);
    }

    public Task DisconnectBotAsync() => _service.DisconnectBotAsync();

    public IReadOnlyList<GuildItem> GetGuilds() => _service.GetGuilds();

    public Task<IReadOnlyList<VoiceChannelItem>> GetVoiceChannelsAsync(ulong guildId) =>
        _service.GetVoiceChannelsAsync(guildId);

    public async Task JoinVoiceChannelAsync(ulong guildId, ulong channelId, CancellationToken ct)
    {
        lock (_configLock)
        {
            _config.LastGuildId = guildId;
            _config.LastChannelId = channelId;
            _config.Save(AppDataDir);
        }

        await _service.JoinVoiceChannelAsync(guildId, channelId, ct).ConfigureAwait(false);
    }

    public async Task LeaveVoiceChannelAsync()
    {
        await _service.LeaveVoiceChannelAsync().ConfigureAwait(false);
        _activeRecordingFolderName = null;
    }

    public void StartRecording()
    {
        int sliceMinutes;
        lock (_configLock)
        {
            sliceMinutes = _config.SliceDurationMinutes;
        }

        Directory.CreateDirectory(RecordingsDir);
        HashSet<string> before = Directory.GetDirectories(RecordingsDir).Select(Path.GetFileName).Where(n => n is not null).ToHashSet()!;

        _service.StartRecording(RecordingsDir, FixedExportMono, FixedExportFormat, keepOriginalWav: false, sliceDurationMinutes: sliceMinutes);

        string? created = Directory.GetDirectories(RecordingsDir)
            .Select(Path.GetFileName)
            .FirstOrDefault(n => n is not null && !before.Contains(n));
        _activeRecordingFolderName = created;
    }

    public async Task<RecordingSummary?> StopRecordingAsync(CancellationToken ct)
    {
        RecordingSummary? summary = await _service.StopRecordingAsync(ct).ConfigureAwait(false);
        _activeRecordingFolderName = null;
        return summary;
    }

    public IReadOnlyList<RecordingFolderItem> ListRecordings()
    {
        if (!Directory.Exists(RecordingsDir))
            return [];

        var results = new List<RecordingFolderItem>();
        foreach (string dir in Directory.GetDirectories(RecordingsDir))
        {
            var info = new DirectoryInfo(dir);
            FileInfo[] files = info.GetFiles("*", SearchOption.AllDirectories);
            int segmentCount = info.GetDirectories("part_*").Length;
            long totalBytes = files.Sum(f => f.Length);
            bool isActive = _service.IsRecording && string.Equals(info.Name, _activeRecordingFolderName, StringComparison.Ordinal);

            results.Add(new RecordingFolderItem(
                FolderName: info.Name,
                LastModified: info.LastWriteTime,
                FileCount: files.Length,
                SegmentCount: segmentCount > 0 ? segmentCount : 1,
                TotalBytes: totalBytes,
                IsActive: isActive));
        }

        return results.OrderByDescending(r => r.FolderName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public string ResolveSafeRecordingFolder(string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName) ||
            folderName.Contains("..", StringComparison.Ordinal) ||
            folderName.Contains('/') ||
            folderName.Contains('\\'))
        {
            throw new ArgumentException("非法的录音目录名称。");
        }

        string rootFull = Path.GetFullPath(RecordingsDir);
        string targetFull = Path.GetFullPath(Path.Combine(rootFull, folderName));
        if (!targetFull.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("路径越界访问被拒绝。");

        if (!Directory.Exists(targetFull))
            throw new DirectoryNotFoundException("指定的录音目录不存在。");

        return targetFull;
    }

    public void DeleteRecordingFolder(string folderName)
    {
        if (_service.IsRecording && string.Equals(folderName, _activeRecordingFolderName, StringComparison.Ordinal))
            throw new InvalidOperationException("不能删除正在录制中的会话目录。");

        string path = ResolveSafeRecordingFolder(folderName);
        Directory.Delete(path, recursive: true);
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 已删除录音目录: {folderName}");
    }

    public async Task<string> CreateSessionZipTempFileAsync(string folderName, CancellationToken ct)
    {
        string targetDir = ResolveSafeRecordingFolder(folderName);
        string tempZipPath = Path.Combine(Path.GetTempPath(), $"kook_rec_{Guid.NewGuid():N}.zip");

        await using (var fs = new FileStream(tempZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
        using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
        {
            foreach (string filePath in Directory.EnumerateFiles(targetDir, "*", SearchOption.AllDirectories))
            {
                string entryName = Path.GetRelativePath(targetDir, filePath).Replace('\\', '/');
                ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
                await using Stream entryStream = entry.Open();
                await using var fileStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
                await fileStream.CopyToAsync(entryStream, ct).ConfigureAwait(false);
            }
        }

        return tempZipPath;
    }

    public ValueTask DisposeAsync() => _service.DisposeAsync();
}
