using System.Collections.Concurrent;
using Kook;
using Kook.Audio;
using Kook.Audio.WebRtc;
using Kook.Net;
using Kook.WebSocket;
using KookRecorder.Core.Audio;
using KookRecorder.Core.Models;

namespace KookRecorder.Core.Services;

/// <summary>
/// Manages KOOK Bot gateway login, WebRTC voice channel connection, real-time audio stream pumping,
/// live participant VU monitoring, and synchronized multitrack WAV/FLAC recording.
/// </summary>
public sealed class KookVoiceRecorderService : IAsyncDisposable
{
    private sealed class PeerRuntimeState
    {
        public ulong UserId { get; init; }
        public string DisplayName { get; set; } = string.Empty;
        public uint? CurrentSsrc { get; set; }
        public bool HasAudioStream { get; set; }
        public bool IsMicMuted { get; set; }
        public double MeterLevel { get; set; }
        public double DbFs { get; set; } = -60.0;
        public DateTimeOffset LastAudioUtc { get; set; } = DateTimeOffset.MinValue;
        public long ReceivedFrames { get; set; }
    }

    private sealed class StreamPumpHandle : IDisposable
    {
        public ulong UserId { get; }
        public CancellationTokenSource Cts { get; }
        public Task PumpTask { get; set; } = Task.CompletedTask;

        public StreamPumpHandle(ulong userId)
        {
            UserId = userId;
            Cts = new CancellationTokenSource();
        }

        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            Cts.Dispose();
        }
    }

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<ulong, PeerRuntimeState> _peers = new();
    private readonly ConcurrentDictionary<uint, StreamPumpHandle> _streamPumps = new();
    private readonly ConcurrentQueue<string> _recentLogs = new();

    private KookSocketClient? _kookClient;
    private IWebRtcAudioClient? _audioClient;
    private SocketVoiceChannel? _currentChannel;
    private volatile SegmentedRecordingController? _recordingController;

    public bool IsBotConnected => _kookClient?.ConnectionState == ConnectionState.Connected;
    public bool IsInVoiceChannel => _audioClient is not null && _currentChannel is not null;
    public bool IsRecording => _recordingController is not null;
    public string BotDisplayName => _kookClient?.CurrentUser is { } u ? $"{u.Username}#{u.IdentifyNumber}" : string.Empty;
    public ulong? BotUserId => _kookClient?.CurrentUser?.Id;
    public string? CurrentGuildName => _currentChannel?.Guild?.Name;
    public string? CurrentChannelName => _currentChannel?.Name;
    public double RecordingElapsedSeconds => _recordingController?.TotalElapsedSeconds ?? 0.0;
    public double CurrentSegmentElapsedSeconds => _recordingController?.CurrentSegmentElapsedSeconds ?? 0.0;
    public double SliceDurationSeconds => _recordingController?.SliceDurationSeconds ?? 0.0;
    public bool IsSlicingEnabled => _recordingController?.IsSlicingEnabled ?? false;
    public bool IsRealtimeStreaming => _recordingController?.IsRealtimeStreaming ?? false;
    public int CurrentSegmentIndex => _recordingController?.CurrentSegmentIndex ?? 0;
    public int CompletedSegmentCount => _recordingController?.CompletedSegmentCount ?? 0;
    public long RecordingTotalBytes => _recordingController?.CurrentSegmentBytesWritten ?? 0;
    public int RecordingTrackCount => _recordingController?.CurrentSegmentTrackCount ?? 0;

    public event Action<string>? LogReceived;
    public event Action? StateChanged;
    public event Action<RecordingSummary>? RecordingAutoFinalized;
    public event Action<SessionMetadata>? SegmentSaved;

    private void Log(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        _recentLogs.Enqueue(line);
        while (_recentLogs.Count > 500 && _recentLogs.TryDequeue(out _)) { }
        LogReceived?.Invoke(line);
    }

    private IReadOnlyList<string> SnapshotLogs() => _recentLogs.ToArray();

    private void NotifyStateChanged() => StateChanged?.Invoke();

    public async Task ConnectBotAsync(string botToken, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(botToken))
            throw new ArgumentException("请输入 KOOK Bot Token。", nameof(botToken));

        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DisconnectBotInternalAsync().ConfigureAwait(false);

            var config = new KookSocketConfig
            {
                AlwaysDownloadUsers = true,
                AlwaysDownloadVoiceStates = true,
                LogLevel = LogSeverity.Info
            };

            var client = new KookSocketClient(config);
            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            client.Log += msg =>
            {
                if (msg.Severity <= LogSeverity.Info)
                    Log($"[KOOK/{msg.Severity}] {msg.Source}: {msg.Message}{(msg.Exception is not null ? $" ({msg.Exception.Message})" : "")}");
                return Task.CompletedTask;
            };

            client.Ready += () =>
            {
                readyTcs.TrySetResult();
                return Task.CompletedTask;
            };

            client.Disconnected += ex =>
            {
                Log($"Bot 网关连接已断开: {ex?.Message ?? "正常断开"}");
                NotifyStateChanged();
                return Task.CompletedTask;
            };

            _kookClient = client;
            Log("正在登录 KOOK Bot 网关...");
            await client.LoginAsync(TokenType.Bot, botToken.Trim()).ConfigureAwait(false);
            await client.StartAsync().ConfigureAwait(false);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(20));

            Task completed = await Task.WhenAny(readyTcs.Task, Task.Delay(Timeout.Infinite, timeoutCts.Token)).ConfigureAwait(false);
            if (completed != readyTcs.Task)
            {
                await DisconnectBotInternalAsync().ConfigureAwait(false);
                throw new TimeoutException("连接 KOOK 网关超时（20秒），请检查 Token 是否正确以及网络连接。");
            }

            Log($"Bot 已就绪：{BotDisplayName}，共加入 {client.Guilds.Count} 个服务器。");
            NotifyStateChanged();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task DisconnectBotAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisconnectBotInternalAsync().ConfigureAwait(false);
            NotifyStateChanged();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task DisconnectBotInternalAsync()
    {
        await LeaveVoiceChannelInternalAsync().ConfigureAwait(false);

        KookSocketClient? client = _kookClient;
        _kookClient = null;
        if (client is not null)
        {
            try
            {
                await client.StopAsync().ConfigureAwait(false);
                await client.LogoutAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore shutdown errors
            }
            client.Dispose();
        }
    }

    public IReadOnlyList<GuildItem> GetGuilds()
    {
        KookSocketClient? client = _kookClient;
        if (client is null)
            return [];

        return client.Guilds
            .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new GuildItem(g.Id, g.Name, g.VoiceChannels.Count))
            .ToList();
    }

    public async Task<IReadOnlyList<VoiceChannelItem>> GetVoiceChannelsAsync(ulong guildId)
    {
        KookSocketClient? client = _kookClient;
        SocketGuild? guild = client?.GetGuild(guildId);
        if (guild is null)
            return [];

        try
        {
            await guild.DownloadUsersAsync().ConfigureAwait(false);
        }
        catch
        {
            // Non-fatal if cache already populated
        }

        var list = new List<VoiceChannelItem>();
        foreach (SocketVoiceChannel vc in guild.VoiceChannels.OrderBy(c => c.Position))
        {
            int count = vc.ConnectedUsers.Count;
            try
            {
                var online = await vc.GetConnectedUsersAsync(CacheMode.AllowDownload).ConfigureAwait(false);
                count = online.Count;
            }
            catch
            {
                // Fallback to cached count
            }

            list.Add(new VoiceChannelItem(vc.Id, guild.Id, vc.Name, count));
        }

        return list;
    }

    public async Task JoinVoiceChannelAsync(ulong guildId, ulong channelId, CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            KookSocketClient client = _kookClient
                ?? throw new InvalidOperationException("请先连接 KOOK Bot。");

            SocketGuild guild = client.GetGuild(guildId)
                ?? throw new InvalidOperationException($"未找到服务器 (ID={guildId})。");

            SocketVoiceChannel voiceChannel = guild.GetVoiceChannel(channelId)
                ?? throw new InvalidOperationException($"未找到语音频道 (ID={channelId})。");

            await LeaveVoiceChannelInternalAsync().ConfigureAwait(false);

            Log($"正在通过 WebRTC 通道加入语音频道 [{guild.Name} / {voiceChannel.Name}] ...");

            // Pre-populate channel members so names are ready immediately
            try
            {
                IReadOnlyCollection<SocketGuildUser> onlineUsers = await voiceChannel
                    .GetConnectedUsersAsync(CacheMode.AllowDownload)
                    .ConfigureAwait(false);
                foreach (SocketGuildUser user in onlineUsers)
                {
                    if (user.Id == BotUserId)
                        continue;
                    UpsertPeer(user.Id, user.DisplayName);
                }
            }
            catch (Exception ex)
            {
                Log($"拉取频道初始成员列表失败（不影响录音）: {ex.Message}");
            }

            IWebRtcAudioClient audioClient;
            try
            {
                audioClient = await voiceChannel.ConnectWebRtcAsync(rtc =>
                {
                    rtc.StreamCreated += (ssrc, stream) => OnStreamCreatedAsync(rtc, guild, ssrc, stream);
                    rtc.StreamDestroyed += OnStreamDestroyedAsync;
                    rtc.PeerJoined += peer => OnPeerJoinedAsync(guild, peer);
                    rtc.PeerLeft += OnPeerLeftAsync;
                    rtc.PeerMicrophoneMuteChanged += OnPeerMicMuteChangedAsync;
                    rtc.ServerDisconnected += OnServerDisconnectedAsync;
                    rtc.Disconnected += OnAudioDisconnectedAsync;
                }).ConfigureAwait(false);
            }
            catch (HttpException httpEx) when ((int)httpEx.HttpCode == 403)
            {
                _peers.Clear();
                throw new InvalidOperationException(
                    "Bot 获取语音网关令牌被拒绝 (HTTP 403)。请在 KOOK 服务器中为该 Bot 分配一个角色（具备连接语音频道权限）后重试！",
                    httpEx);
            }
            catch (HttpException httpEx)
            {
                _peers.Clear();
                throw new InvalidOperationException(
                    $"加入语音频道失败 (HTTP {(int)httpEx.HttpCode}): {httpEx.Reason ?? httpEx.Message}",
                    httpEx);
            }
            catch (TimeoutException timeoutEx)
            {
                _peers.Clear();
                throw new TimeoutException(
                    "WebRTC 语音频道连接超时（15秒），请检查本地网络 UDP 连通性或代理设置。",
                    timeoutEx);
            }

            _audioClient = audioClient;
            _currentChannel = voiceChannel;

            // Ensure any streams already present before assignment are pumped
            foreach (KeyValuePair<uint, AudioInStream> kv in audioClient.GetStreams())
                await OnStreamCreatedAsync(audioClient, guild, kv.Key, kv.Value).ConfigureAwait(false);

            Log($"已成功加入语音频道 [{voiceChannel.Name}]，实时音频监听已开启。");
            NotifyStateChanged();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task LeaveVoiceChannelAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await LeaveVoiceChannelInternalAsync().ConfigureAwait(false);
            NotifyStateChanged();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private async Task LeaveVoiceChannelInternalAsync()
    {
        // Auto-save any active recording first so no audio is lost
        SegmentedRecordingController? running = Interlocked.Exchange(ref _recordingController, null);
        if (running is not null)
        {
            Log("退出频道前正在自动保存当前录制会话...");
            try
            {
                RecordingSummary summary = await running
                    .StopAndFinalizeAllAsync()
                    .ConfigureAwait(false);
                Log($"录制已自动保存：{summary.OutputDirectory}（共 {summary.SavedSegmentCount} 段，总时长 {summary.TotalDurationSeconds:F1}s，总大小 {summary.TotalExportBytes / 1024.0:F1} KB）");
                RecordingAutoFinalized?.Invoke(summary);
            }
            catch (Exception ex)
            {
                Log($"自动保存录制失败: {ex.Message}");
            }
            finally
            {
                running.Dispose();
            }
        }

        // Stop all stream reader loops
        foreach (uint ssrc in _streamPumps.Keys.ToArray())
        {
            if (_streamPumps.TryRemove(ssrc, out StreamPumpHandle? handle))
                handle.Dispose();
        }

        IWebRtcAudioClient? audio = _audioClient;
        _audioClient = null;
        _currentChannel = null;
        _peers.Clear();

        if (audio is not null)
        {
            try
            {
                await audio.StopAsync().ConfigureAwait(false);
            }
            catch
            {
                // Ignore stop errors
            }
            audio.Dispose();
            Log("已退出语音频道并释放 WebRTC 资源。");
        }
    }

    public void StartRecording(string outputDirectory, bool exportMono, AudioExportFormat exportFormat, bool keepOriginalWav, int sliceDurationMinutes = 60)
    {
        if (!IsInVoiceChannel || _currentChannel is null)
            throw new InvalidOperationException("请先加入一个语音频道再开始录音。");
        if (_recordingController is not null)
            throw new InvalidOperationException("当前已经在录制中。");

        int channels = exportMono ? 1 : 2;
        TimeSpan? sliceSpan = sliceDurationMinutes > 0 ? TimeSpan.FromMinutes(sliceDurationMinutes) : null;

        var controller = new SegmentedRecordingController(
            rootOutputDirectory: outputDirectory,
            guildName: _currentChannel.Guild.Name,
            channelName: _currentChannel.Name,
            channelId: _currentChannel.Id,
            outputChannels: channels,
            exportFormat: exportFormat,
            keepOriginalWav: keepOriginalWav,
            sliceDuration: sliceSpan,
            onLog: Log,
            getLogsSnapshot: SnapshotLogs);

        controller.SegmentSaved += meta => SegmentSaved?.Invoke(meta);
        _recordingController = controller;

        string sliceLabel = sliceSpan.HasValue ? $"每 {sliceDurationMinutes} 分钟自动切片" : "不分片";
        string modeLabel = controller.IsRealtimeStreaming ? $"{exportFormat} 实时流式压缩" : $"{exportFormat} (WAV 落盘)";
        Log($"开始分轨录音 → {controller.OutputDirectory}（48kHz / 16-bit / {(channels == 1 ? "单声道" : "双声道")} / {modeLabel} / {sliceLabel}）");
        NotifyStateChanged();
    }

    public async Task<RecordingSummary?> StopRecordingAsync(CancellationToken cancellationToken = default)
    {
        SegmentedRecordingController? controller = Interlocked.Exchange(ref _recordingController, null);
        if (controller is null)
            return null;

        Log("正在停止录音、对齐音轨并等待所有切片完成保存...");
        try
        {
            RecordingSummary summary = await controller
                .StopAndFinalizeAllAsync(cancellationToken)
                .ConfigureAwait(false);

            string sizeText = summary.TotalExportBytes >= 1024 * 1024
                ? $"{summary.TotalExportBytes / (1024.0 * 1024.0):F2} MB"
                : $"{summary.TotalExportBytes / 1024.0:F1} KB";

            string segInfo = summary.SliceDurationMinutes > 0
                ? $"共保存 {summary.SavedSegmentCount} 个时间切片"
                : $"共导出 {summary.Segments.FirstOrDefault()?.Tracks.Count ?? 0} 条对齐音轨";

            Log($"录音完成！{segInfo}（{summary.ExportFormat}，总大小 {sizeText}，总时长 {summary.TotalDurationSeconds:F2}s）→ {summary.OutputDirectory}");
            NotifyStateChanged();
            return summary;
        }
        finally
        {
            controller.Dispose();
        }
    }

    public IReadOnlyList<TrackStatusSnapshot> GetLiveTrackSnapshots()
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        SegmentedRecordingController? controller = _recordingController;

        return _peers.Values
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.UserId)
            .Select(p =>
            {
                double elapsedSinceAudio = (now - p.LastAudioUtc).TotalMilliseconds;
                bool isSpeaking = p.HasAudioStream && !p.IsMicMuted && elapsedSinceAudio < 300 && p.DbFs > -52.0;
                double meter = elapsedSinceAudio < 350 ? p.MeterLevel : 0.0;
                double db = elapsedSinceAudio < 350 ? p.DbFs : -60.0;

                double activeSec = 0;
                long recBytes = 0;
                controller?.TryGetCurrentTrackStats(p.UserId, out activeSec, out recBytes);

                return new TrackStatusSnapshot(
                    UserId: p.UserId,
                    DisplayName: p.DisplayName,
                    CurrentSsrc: p.CurrentSsrc,
                    HasAudioStream: p.HasAudioStream,
                    IsMicMuted: p.IsMicMuted,
                    IsSpeaking: isSpeaking,
                    MeterLevel: meter,
                    DbFs: db,
                    ReceivedFrames: p.ReceivedFrames,
                    RecordedActiveSeconds: activeSec,
                    RecordedBytes: recBytes);
            })
            .ToList();
    }

    private PeerRuntimeState UpsertPeer(ulong userId, string? preferredName)
    {
        string fallback = $"User_{userId}";
        return _peers.AddOrUpdate(
            userId,
            id => new PeerRuntimeState
            {
                UserId = id,
                DisplayName = !string.IsNullOrWhiteSpace(preferredName) ? preferredName : fallback
            },
            (_, existing) =>
            {
                if (!string.IsNullOrWhiteSpace(preferredName))
                    existing.DisplayName = preferredName;
                return existing;
            });
    }

    private string ResolveUserDisplayName(SocketGuild guild, ulong userId, string? peerDisplayName = null)
    {
        if (!string.IsNullOrWhiteSpace(peerDisplayName))
            return peerDisplayName;

        SocketGuildUser? guildUser = guild.GetUser(userId);
        if (guildUser is not null && !string.IsNullOrWhiteSpace(guildUser.DisplayName))
            return guildUser.DisplayName;

        if (_peers.TryGetValue(userId, out PeerRuntimeState? existing) && !string.IsNullOrWhiteSpace(existing.DisplayName))
            return existing.DisplayName;

        return $"User_{userId}";
    }

    private Task OnPeerJoinedAsync(SocketGuild guild, VoicePeer peer)
    {
        if (peer.Id == BotUserId)
            return Task.CompletedTask;

        string name = ResolveUserDisplayName(guild, peer.Id, peer.DisplayName ?? peer.Username);
        PeerRuntimeState state = UpsertPeer(peer.Id, name);
        if (peer.IsMicrophoneMuted.HasValue)
            state.IsMicMuted = peer.IsMicrophoneMuted.Value;

        Log($"成员加入频道：{state.DisplayName} (ID={peer.Id})");
        return Task.CompletedTask;
    }

    private Task OnPeerLeftAsync(ulong userId)
    {
        if (_peers.TryRemove(userId, out PeerRuntimeState? removed))
            Log($"成员离开频道：{removed.DisplayName} (ID={userId})");
        return Task.CompletedTask;
    }

    private Task OnPeerMicMuteChangedAsync(ulong userId, bool muted)
    {
        if (_peers.TryGetValue(userId, out PeerRuntimeState? state))
        {
            state.IsMicMuted = muted;
            if (muted)
            {
                state.MeterLevel = 0;
                state.DbFs = -60;
            }
            Log($"成员 {(muted ? "关闭" : "开启")}麦克风：{state.DisplayName}");
        }
        return Task.CompletedTask;
    }

    private Task OnStreamCreatedAsync(IWebRtcAudioClient audioClient, SocketGuild guild, uint ssrc, AudioInStream stream)
    {
        if (!audioClient.TryGetStreamUserId(ssrc, out ulong userId) || userId == 0)
        {
            Log($"检测到未知用户的音频流 (SSRC={ssrc})，已忽略。");
            return Task.CompletedTask;
        }

        if (userId == BotUserId)
            return Task.CompletedTask;

        string displayName = ResolveUserDisplayName(guild, userId);
        PeerRuntimeState peerState = UpsertPeer(userId, displayName);
        peerState.CurrentSsrc = ssrc;
        peerState.HasAudioStream = true;
        peerState.IsMicMuted = false;

        var handle = new StreamPumpHandle(userId);
        if (!_streamPumps.TryAdd(ssrc, handle))
        {
            handle.Dispose();
            return Task.CompletedTask;
        }

        Log($"捕获独立音轨：[{peerState.DisplayName}] (UserID={userId}, SSRC={ssrc})");
        handle.PumpTask = Task.Run(() => PumpAudioStreamAsync(ssrc, userId, stream, handle.Cts.Token));
        return Task.CompletedTask;
    }

    private Task OnStreamDestroyedAsync(uint ssrc)
    {
        if (_streamPumps.TryRemove(ssrc, out StreamPumpHandle? handle))
        {
            handle.Dispose();
            if (_peers.TryGetValue(handle.UserId, out PeerRuntimeState? state) && state.CurrentSsrc == ssrc)
            {
                state.HasAudioStream = false;
                state.CurrentSsrc = null;
                state.MeterLevel = 0;
                state.DbFs = -60;
            }
            Log($"音轨已关闭 (SSRC={ssrc}, UserID={handle.UserId})");
        }
        return Task.CompletedTask;
    }

    private async Task PumpAudioStreamAsync(uint ssrc, ulong userId, AudioInStream stream, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                RtpFrame frame = await stream.ReadFrameAsync(ct).ConfigureAwait(false);
                if (frame.Payload is null || frame.Payload.Length == 0)
                    continue;

                (double level, double db) = PcmFormat.CalculateMeterLevel(frame.Payload);

                string displayName = $"User_{userId}";
                if (_peers.TryGetValue(userId, out PeerRuntimeState? state))
                {
                    state.MeterLevel = level;
                    state.DbFs = db;
                    state.LastAudioUtc = DateTimeOffset.UtcNow;
                    state.ReceivedFrames++;
                    displayName = state.DisplayName;
                }

                SegmentedRecordingController? controller = _recordingController;
                controller?.WriteUserFrame(userId, displayName, frame.Payload);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (ObjectDisposedException)
        {
            // Stream was disposed by WebRtcAudioClient on StreamDestroyed
        }
        catch (Exception ex)
        {
            Log($"音频流读取异常 (SSRC={ssrc}, UserID={userId}): {ex.Message}");
        }
    }

    private Task OnServerDisconnectedAsync(int? errorCode, string? errorReason)
    {
        Log($"服务端主动断开语音连接 (Code={errorCode?.ToString() ?? "无"}, Reason={errorReason ?? "无"})");
        return Task.CompletedTask;
    }

    private async Task OnAudioDisconnectedAsync(Exception ex)
    {
        Log($"WebRTC 语音连接已中断: {ex?.Message ?? "已关闭"}");

        // Ensure recording is cleanly finalized if dropped unexpectedly
        SegmentedRecordingController? running = Interlocked.Exchange(ref _recordingController, null);
        if (running is not null)
        {
            try
            {
                RecordingSummary summary = await running
                    .StopAndFinalizeAllAsync()
                    .ConfigureAwait(false);
                Log($"断线保护：录音已自动抢救保存（{summary.SavedSegmentCount} 段）→ {summary.OutputDirectory}");
                RecordingAutoFinalized?.Invoke(summary);
            }
            catch (Exception saveEx)
            {
                Log($"断线保护保存失败: {saveEx.Message}");
            }
            finally
            {
                running.Dispose();
            }
        }

        foreach (uint ssrc in _streamPumps.Keys.ToArray())
        {
            if (_streamPumps.TryRemove(ssrc, out StreamPumpHandle? handle))
                handle.Dispose();
        }

        _audioClient = null;
        _currentChannel = null;
        _peers.Clear();
        NotifyStateChanged();
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectBotAsync().ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }
}
