using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using KookRecorder.Core.Audio;
using KookRecorder.Core.Config;
using KookRecorder.Core.Models;
using KookRecorder.Core.Services;
using Microsoft.Win32;

namespace KookRecorder.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly KookVoiceRecorderService _service = new();
    private readonly AppConfig _config;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _uiTimer;

    private string _botToken = string.Empty;
    private bool _rememberToken;
    private bool _autoConnectOnStartup;
    private string _outputDirectory = string.Empty;
    private bool _exportMono;
    private ExportFormatOption _selectedExportFormat;
    private SliceDurationOption _selectedSliceDuration;
    private bool _keepOriginalWav;
    private bool _isFfmpegAvailable;
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private string _lastExportDirectory = string.Empty;
    private string _recordingTimerText = "00:00:00";
    private string _recordingStatsText = "未开始录制";
    private string _logText = string.Empty;

    private GuildItem? _selectedGuild;
    private VoiceChannelItem? _selectedChannel;

    public ObservableCollection<GuildItem> Guilds { get; } = [];
    public ObservableCollection<VoiceChannelItem> VoiceChannels { get; } = [];
    public ObservableCollection<TrackItemViewModel> Tracks { get; } = [];
    public IReadOnlyList<ExportFormatOption> ExportFormats => FlacExporter.FormatOptions;
    public IReadOnlyList<SliceDurationOption> SliceDurations => FlacExporter.SliceDurationOptions;

    public string BotToken
    {
        get => _botToken;
        set
        {
            if (SetProperty(ref _botToken, value))
                ConnectBotCommand.RaiseCanExecuteChanged();
        }
    }

    public bool RememberToken
    {
        get => _rememberToken;
        set
        {
            if (SetProperty(ref _rememberToken, value))
            {
                if (!value && _autoConnectOnStartup)
                {
                    _autoConnectOnStartup = false;
                    OnPropertyChanged(nameof(AutoConnectOnStartup));
                }
                SaveConfig();
            }
        }
    }

    public bool AutoConnectOnStartup
    {
        get => _autoConnectOnStartup;
        set
        {
            if (SetProperty(ref _autoConnectOnStartup, value))
            {
                if (value && !_rememberToken)
                {
                    _rememberToken = true;
                    OnPropertyChanged(nameof(RememberToken));
                }
                SaveConfig();
            }
        }
    }

    public string OutputDirectory
    {
        get => _outputDirectory;
        set
        {
            if (SetProperty(ref _outputDirectory, value))
                SaveConfig();
        }
    }

    public bool ExportMono
    {
        get => _exportMono;
        set
        {
            if (SetProperty(ref _exportMono, value))
                SaveConfig();
        }
    }

    public ExportFormatOption SelectedExportFormat
    {
        get => _selectedExportFormat;
        set
        {
            if (value is not null && SetProperty(ref _selectedExportFormat, value))
            {
                OnPropertyChanged(nameof(SelectedExportFormatDescription));
                OnPropertyChanged(nameof(CanToggleKeepWav));
                SaveConfig();
            }
        }
    }

    public SliceDurationOption SelectedSliceDuration
    {
        get => _selectedSliceDuration;
        set
        {
            if (value is not null && SetProperty(ref _selectedSliceDuration, value))
                SaveConfig();
        }
    }

    public string SelectedExportFormatDescription => SelectedExportFormat?.Description ?? string.Empty;
    public bool CanToggleKeepWav => CanEditSettings && SelectedExportFormat?.Format != AudioExportFormat.Wav;

    public bool KeepOriginalWav
    {
        get => _keepOriginalWav;
        set
        {
            if (SetProperty(ref _keepOriginalWav, value))
                SaveConfig();
        }
    }

    public bool IsFfmpegAvailable
    {
        get => _isFfmpegAvailable;
        private set => SetProperty(ref _isFfmpegAvailable, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                RefreshAllCommandStates();
        }
    }

    public string BusyMessage
    {
        get => _busyMessage;
        private set => SetProperty(ref _busyMessage, value);
    }

    public GuildItem? SelectedGuild
    {
        get => _selectedGuild;
        set
        {
            if (SetProperty(ref _selectedGuild, value))
            {
                _config.LastGuildId = value?.Id;
                SaveConfig();
                _ = LoadVoiceChannelsAsync();
            }
        }
    }

    public VoiceChannelItem? SelectedChannel
    {
        get => _selectedChannel;
        set
        {
            if (SetProperty(ref _selectedChannel, value))
            {
                _config.LastChannelId = value?.Id;
                SaveConfig();
                JoinLeaveVoiceCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string RecordingTimerText
    {
        get => _recordingTimerText;
        private set => SetProperty(ref _recordingTimerText, value);
    }

    public string RecordingStatsText
    {
        get => _recordingStatsText;
        private set => SetProperty(ref _recordingStatsText, value);
    }

    public string LastExportDirectory
    {
        get => _lastExportDirectory;
        private set
        {
            if (SetProperty(ref _lastExportDirectory, value))
            {
                OnPropertyChanged(nameof(HasLastExport));
                OpenLastExportCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasLastExport => !string.IsNullOrWhiteSpace(LastExportDirectory) && Directory.Exists(LastExportDirectory);

    public string LogText
    {
        get => _logText;
        private set => SetProperty(ref _logText, value);
    }

    public bool IsBotConnected => _service.IsBotConnected;
    public bool IsInVoiceChannel => _service.IsInVoiceChannel;
    public bool IsRecording => _service.IsRecording;
    public bool CanEditSettings => !IsRecording;

    public string BotIdentityText => IsBotConnected ? _service.BotDisplayName : "未登录";

    public string ConnectionBadgeText =>
        IsRecording ? "● 正在分轨录制" :
        IsInVoiceChannel ? $"● 已加入：{CurrentChannelLabel}" :
        IsBotConnected ? "● Bot 已在线" : "○ 未连接";

    public string CurrentChannelLabel => IsInVoiceChannel
        ? $"{_service.CurrentGuildName} / {_service.CurrentChannelName}"
        : "尚未加入语音频道";

    public string ConnectBotButtonText => IsBotConnected ? "断开 Bot 连接" : "连接 KOOK Bot";
    public string JoinVoiceButtonText => IsInVoiceChannel ? "退出当前语音频道" : "加入语音频道 (WebRTC)";
    public string RecordButtonText => IsRecording ? "■ 停止录音并对齐导出" : "● 开始分轨录音";
    public string FfmpegStatusText => IsFfmpegAvailable
        ? "已检测到本地 FFmpeg，已启用单线程实时流式压缩（零临时 WAV）"
        : "未检测到 FFmpeg（将自动回退录制标准 WAV）";

    public AsyncRelayCommand ConnectBotCommand { get; }
    public AsyncRelayCommand RefreshChannelsCommand { get; }
    public AsyncRelayCommand JoinLeaveVoiceCommand { get; }
    public AsyncRelayCommand ToggleRecordingCommand { get; }
    public RelayCommand BrowseOutputFolderCommand { get; }
    public RelayCommand OpenOutputFolderCommand { get; }
    public RelayCommand OpenLastExportCommand { get; }
    public RelayCommand ClearLogCommand { get; }

    public MainViewModel()
    {
        _dispatcher = Application.Current.Dispatcher;
        _config = AppConfig.Load();

        _rememberToken = _config.RememberToken;
        _autoConnectOnStartup = _config.AutoConnectOnStartup;
        _botToken = _config.GetDecryptedToken();
        _outputDirectory = _config.OutputDirectory;
        _exportMono = _config.ExportMono;
        _keepOriginalWav = _config.KeepOriginalWav;
        _isFfmpegAvailable = FlacExporter.IsFfmpegAvailable();
        _selectedExportFormat = FlacExporter.FormatOptions.FirstOrDefault(o => o.Format == _config.ExportFormat)
            ?? FlacExporter.FormatOptions[0];
        _selectedSliceDuration = FlacExporter.SliceDurationOptions.FirstOrDefault(o => o.Minutes == _config.SliceDurationMinutes)
            ?? FlacExporter.SliceDurationOptions[0];

        ConnectBotCommand = new AsyncRelayCommand(ToggleBotConnectionAsync, () => !IsBusy && (IsBotConnected || !string.IsNullOrWhiteSpace(BotToken)));
        RefreshChannelsCommand = new AsyncRelayCommand(LoadVoiceChannelsAsync, () => !IsBusy && IsBotConnected && SelectedGuild is not null);
        JoinLeaveVoiceCommand = new AsyncRelayCommand(ToggleVoiceChannelAsync, () => !IsBusy && IsBotConnected && (IsInVoiceChannel || SelectedChannel is not null));
        ToggleRecordingCommand = new AsyncRelayCommand(ToggleRecordingAsync, () => !IsBusy && IsInVoiceChannel);
        BrowseOutputFolderCommand = new RelayCommand(BrowseOutputFolder, () => !IsRecording);
        OpenOutputFolderCommand = new RelayCommand(OpenOutputFolder);
        OpenLastExportCommand = new RelayCommand(OpenLastExportFolder, () => HasLastExport);
        ClearLogCommand = new RelayCommand(() => LogText = string.Empty);

        _service.LogReceived += AppendLog;
        _service.StateChanged += () => _dispatcher.BeginInvoke(RefreshConnectionProperties);
        _service.RecordingAutoFinalized += summary => _dispatcher.BeginInvoke(() =>
        {
            LastExportDirectory = summary.OutputDirectory;
            RefreshConnectionProperties();
        });
        _service.SegmentSaved += meta => _dispatcher.BeginInvoke(() =>
        {
            // Keep parent directory handy once at least one slice has safely landed on disk
            string? parent = Path.GetDirectoryName(meta.SessionDirectory);
            if (!string.IsNullOrWhiteSpace(parent))
                LastExportDirectory = parent;
        });

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _uiTimer.Tick += OnUiTimerTick;
        _uiTimer.Start();

        AppendLog($"[{DateTime.Now:HH:mm:ss}] KOOK 多分轨语音录制客户端已启动。");
        AppendLog($"[{DateTime.Now:HH:mm:ss}] 提示：请确保你的 Bot 已被邀请到目标服务器，并已分配至少一个服务器角色。");
    }

    private void SaveConfig()
    {
        _config.RememberToken = RememberToken;
        _config.AutoConnectOnStartup = AutoConnectOnStartup;
        _config.SetToken(BotToken);
        _config.OutputDirectory = OutputDirectory;
        _config.ExportMono = ExportMono;
        _config.ExportFormat = SelectedExportFormat.Format;
        _config.SliceDurationMinutes = SelectedSliceDuration.Minutes;
        _config.KeepOriginalWav = KeepOriginalWav;
        _config.Save();
    }

    public async Task TryAutoConnectOnStartupAsync()
    {
        if (!AutoConnectOnStartup || string.IsNullOrWhiteSpace(BotToken) || IsBotConnected || IsBusy)
            return;

        AppendLog($"[{DateTime.Now:HH:mm:ss}] 已开启「启动时自动连接」，正在自动连接 KOOK Bot...");
        await ConnectBotInternalAsync(showErrorDialog: false);
    }

    private async Task ToggleBotConnectionAsync()
    {
        if (IsBotConnected)
        {
            await RunBusyAsync("正在断开 Bot 连接...", async () =>
            {
                await _service.DisconnectBotAsync();
                Guilds.Clear();
                VoiceChannels.Clear();
                Tracks.Clear();
                SelectedGuild = null;
                SelectedChannel = null;
            });
            return;
        }

        await ConnectBotInternalAsync(showErrorDialog: true);
    }

    private async Task ConnectBotInternalAsync(bool showErrorDialog)
    {
        SaveConfig();
        await RunBusyAsync("正在连接 KOOK Bot 网关...", async () =>
        {
            await _service.ConnectBotAsync(BotToken);
            IReadOnlyList<GuildItem> guilds = _service.GetGuilds();
            Guilds.Clear();
            foreach (GuildItem g in guilds)
                Guilds.Add(g);

            if (Guilds.Count > 0)
            {
                SelectedGuild = Guilds.FirstOrDefault(g => g.Id == _config.LastGuildId) ?? Guilds[0];
            }
        }, showErrorDialog);
    }

    private async Task LoadVoiceChannelsAsync()
    {
        GuildItem? guild = SelectedGuild;
        if (!IsBotConnected || guild is null)
        {
            VoiceChannels.Clear();
            SelectedChannel = null;
            return;
        }

        try
        {
            IReadOnlyList<VoiceChannelItem> channels = await _service.GetVoiceChannelsAsync(guild.Id);
            VoiceChannels.Clear();
            foreach (VoiceChannelItem ch in channels)
                VoiceChannels.Add(ch);

            if (VoiceChannels.Count > 0)
                SelectedChannel = VoiceChannels.FirstOrDefault(c => c.Id == _config.LastChannelId) ?? VoiceChannels[0];
            else
                SelectedChannel = null;
        }
        catch (Exception ex)
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 刷新语音频道失败: {ex.Message}");
        }
    }

    private async Task ToggleVoiceChannelAsync()
    {
        if (IsInVoiceChannel)
        {
            await RunBusyAsync("正在退出语音频道...", async () =>
            {
                await _service.LeaveVoiceChannelAsync();
                Tracks.Clear();
            });
            return;
        }

        if (SelectedGuild is null || SelectedChannel is null)
            return;

        await RunBusyAsync($"正在加入语音频道 [{SelectedChannel.Name}]...", async () =>
        {
            await _service.JoinVoiceChannelAsync(SelectedGuild.Id, SelectedChannel.Id);
        });
    }

    private async Task ToggleRecordingAsync()
    {
        if (!IsRecording)
        {
            try
            {
                SaveConfig();
                Directory.CreateDirectory(OutputDirectory);
                _service.StartRecording(OutputDirectory, ExportMono, SelectedExportFormat.Format, KeepOriginalWav, SelectedSliceDuration.Minutes);
                RefreshConnectionProperties();
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "无法开始录音", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            return;
        }

        await RunBusyAsync("正在停止录音、补齐时间轴并保存全部切片...", async () =>
        {
            RecordingSummary? summary = await _service.StopRecordingAsync();
            if (summary is not null)
            {
                LastExportDirectory = summary.OutputDirectory;
                string sizeText = summary.TotalExportBytes >= 1024 * 1024
                    ? $"{summary.TotalExportBytes / (1024.0 * 1024.0):F2} MB"
                    : $"{summary.TotalExportBytes / 1024.0:F1} KB";
                string segText = summary.SliceDurationMinutes > 0
                    ? $"共 {summary.SavedSegmentCount} 段"
                    : $"{summary.Segments.FirstOrDefault()?.Tracks.Count ?? 0} 轨";
                RecordingStatsText = $"上次录制已保存：{segText} ({summary.ExportFormat})，总计 {sizeText}，总时长 {summary.TotalDurationSeconds:F2}s";
            }
        });
    }

    private async Task RunBusyAsync(string message, Func<Task> action, bool showErrorDialog = true)
    {
        IsBusy = true;
        BusyMessage = message;
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            AppendLog($"[{DateTime.Now:HH:mm:ss}] 错误: {ex.Message}");
            if (showErrorDialog)
                MessageBox.Show(ex.Message, "操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
            BusyMessage = string.Empty;
            RefreshConnectionProperties();
        }
    }

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        if (IsRecording)
        {
            TimeSpan elapsed = TimeSpan.FromSeconds(_service.RecordingElapsedSeconds);
            RecordingTimerText = $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}.{elapsed.Milliseconds / 100}";
            long bytes = _service.RecordingTotalBytes;
            string sizeLabel = bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024.0):F2} MB" : $"{bytes / 1024.0:F1} KB";
            string streamTag = _service.IsRealtimeStreaming ? "实时压缩" : "WAV";
            if (_service.IsSlicingEnabled)
            {
                TimeSpan segElapsed = TimeSpan.FromSeconds(_service.CurrentSegmentElapsedSeconds);
                TimeSpan segLimit = TimeSpan.FromSeconds(_service.SliceDurationSeconds);
                string segProgress = $"{(int)segElapsed.TotalMinutes:00}:{segElapsed.Seconds:00} / {(int)segLimit.TotalMinutes:00}:00";
                RecordingStatsText = $"第 {_service.CurrentSegmentIndex} 段 ({segProgress})  •  已落盘 {_service.CompletedSegmentCount} 段  •  当前 {_service.RecordingTrackCount} 轨 ({sizeLabel} • {streamTag})";
            }
            else
            {
                RecordingStatsText = $"已捕获 {_service.RecordingTrackCount} 条音轨  •  当前占用 {sizeLabel} ({streamTag})  •  48kHz {(ExportMono ? "Mono" : "Stereo")}";
            }
        }
        else if (!IsInVoiceChannel)
        {
            RecordingTimerText = "00:00:00";
        }

        if (!IsInVoiceChannel)
            return;

        IReadOnlyList<TrackStatusSnapshot> snapshots = _service.GetLiveTrackSnapshots();
        var activeIds = new HashSet<ulong>(snapshots.Count);

        foreach (TrackStatusSnapshot snap in snapshots)
        {
            activeIds.Add(snap.UserId);
            TrackItemViewModel? existing = Tracks.FirstOrDefault(t => t.UserId == snap.UserId);
            if (existing is null)
                Tracks.Add(new TrackItemViewModel(snap));
            else
                existing.UpdateFrom(snap);
        }

        for (int i = Tracks.Count - 1; i >= 0; i--)
        {
            if (!activeIds.Contains(Tracks[i].UserId))
                Tracks.RemoveAt(i);
        }
    }

    private void BrowseOutputFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择分轨录音导出目录",
            InitialDirectory = Directory.Exists(OutputDirectory) ? OutputDirectory : AppContext.BaseDirectory
        };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            OutputDirectory = dialog.FolderName;
        }
    }

    private void OpenOutputFolder()
    {
        Directory.CreateDirectory(OutputDirectory);
        Process.Start(new ProcessStartInfo("explorer.exe", OutputDirectory) { UseShellExecute = true });
    }

    private void OpenLastExportFolder()
    {
        if (HasLastExport)
            Process.Start(new ProcessStartInfo("explorer.exe", LastExportDirectory) { UseShellExecute = true });
    }

    private void AppendLog(string line)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (LogText.Length > 32000)
                LogText = LogText[^16000..];
            LogText = string.IsNullOrEmpty(LogText) ? line : $"{LogText}\n{line}";
        });
    }

    private void RefreshConnectionProperties()
    {
        OnPropertyChanged(nameof(IsBotConnected));
        OnPropertyChanged(nameof(IsInVoiceChannel));
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(CanEditSettings));
        OnPropertyChanged(nameof(CanToggleKeepWav));
        OnPropertyChanged(nameof(BotIdentityText));
        OnPropertyChanged(nameof(ConnectionBadgeText));
        OnPropertyChanged(nameof(CurrentChannelLabel));
        OnPropertyChanged(nameof(ConnectBotButtonText));
        OnPropertyChanged(nameof(JoinVoiceButtonText));
        OnPropertyChanged(nameof(RecordButtonText));
        RefreshAllCommandStates();
    }

    private void RefreshAllCommandStates()
    {
        ConnectBotCommand.RaiseCanExecuteChanged();
        RefreshChannelsCommand.RaiseCanExecuteChanged();
        JoinLeaveVoiceCommand.RaiseCanExecuteChanged();
        ToggleRecordingCommand.RaiseCanExecuteChanged();
        BrowseOutputFolderCommand.RaiseCanExecuteChanged();
        OpenLastExportCommand.RaiseCanExecuteChanged();
    }

    public async ValueTask DisposeAsync()
    {
        _uiTimer.Stop();
        SaveConfig();
        await _service.DisposeAsync();
    }
}
