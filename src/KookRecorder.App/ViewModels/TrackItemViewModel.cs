using KookRecorder.Core.Models;

namespace KookRecorder.App.ViewModels;

public sealed class TrackItemViewModel : ObservableObject
{
    private string _displayName = string.Empty;
    private uint? _currentSsrc;
    private bool _hasAudioStream;
    private bool _isMicMuted;
    private bool _isSpeaking;
    private double _meterLevel;
    private double _dbFs = -60.0;
    private long _receivedFrames;
    private double _recordedActiveSeconds;
    private long _recordedBytes;

    public ulong UserId { get; }

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

    public uint? CurrentSsrc
    {
        get => _currentSsrc;
        set
        {
            if (SetProperty(ref _currentSsrc, value))
                OnPropertyChanged(nameof(MetaSummary));
        }
    }

    public bool HasAudioStream
    {
        get => _hasAudioStream;
        set
        {
            if (SetProperty(ref _hasAudioStream, value))
                OnPropertyChanged(nameof(StatusLabel));
        }
    }

    public bool IsMicMuted
    {
        get => _isMicMuted;
        set
        {
            if (SetProperty(ref _isMicMuted, value))
                OnPropertyChanged(nameof(StatusLabel));
        }
    }

    public bool IsSpeaking
    {
        get => _isSpeaking;
        set
        {
            if (SetProperty(ref _isSpeaking, value))
                OnPropertyChanged(nameof(StatusLabel));
        }
    }

    public double MeterLevel
    {
        get => _meterLevel;
        set => SetProperty(ref _meterLevel, value);
    }

    public double DbFs
    {
        get => _dbFs;
        set
        {
            if (SetProperty(ref _dbFs, value))
                OnPropertyChanged(nameof(DbText));
        }
    }

    public long ReceivedFrames
    {
        get => _receivedFrames;
        set
        {
            if (SetProperty(ref _receivedFrames, value))
                OnPropertyChanged(nameof(MetaSummary));
        }
    }

    public double RecordedActiveSeconds
    {
        get => _recordedActiveSeconds;
        set
        {
            if (SetProperty(ref _recordedActiveSeconds, value))
                OnPropertyChanged(nameof(RecordedSummary));
        }
    }

    public long RecordedBytes
    {
        get => _recordedBytes;
        set
        {
            if (SetProperty(ref _recordedBytes, value))
                OnPropertyChanged(nameof(RecordedSummary));
        }
    }

    public string Initial => string.IsNullOrWhiteSpace(DisplayName) ? "?" : DisplayName.Substring(0, 1).ToUpperInvariant();

    public string StatusLabel =>
        IsSpeaking ? "正在发言" :
        IsMicMuted ? "已闭麦" :
        HasAudioStream ? "音轨就绪" : "等待开麦";

    public string DbText => DbFs <= -59.5 ? "-∞ dB" : $"{DbFs:F1} dB";

    public string MetaSummary => CurrentSsrc.HasValue
        ? $"ID: {UserId}  •  SSRC: {CurrentSsrc}  •  帧数: {ReceivedFrames}"
        : $"ID: {UserId}  •  尚未建立音频流";

    public string RecordedSummary => RecordedBytes > 0
        ? $"已录人声 {RecordedActiveSeconds:F1}s ({RecordedBytes / (1024.0 * 1024.0):F2} MB)"
        : "待写入";

    public TrackItemViewModel(TrackStatusSnapshot snapshot)
    {
        UserId = snapshot.UserId;
        UpdateFrom(snapshot);
    }

    public void UpdateFrom(TrackStatusSnapshot snapshot)
    {
        DisplayName = snapshot.DisplayName;
        CurrentSsrc = snapshot.CurrentSsrc;
        HasAudioStream = snapshot.HasAudioStream;
        IsMicMuted = snapshot.IsMicMuted;
        IsSpeaking = snapshot.IsSpeaking;
        // Smooth decay for natural VU meter feel
        MeterLevel = snapshot.MeterLevel >= MeterLevel
            ? snapshot.MeterLevel
            : Math.Max(0, MeterLevel * 0.72);
        DbFs = snapshot.DbFs;
        ReceivedFrames = snapshot.ReceivedFrames;
        RecordedActiveSeconds = snapshot.RecordedActiveSeconds;
        RecordedBytes = snapshot.RecordedBytes;
        OnPropertyChanged(nameof(Initial));
    }
}
