namespace KookRecorder.Core.Models;

public enum AudioExportFormat
{
    Flac,
    M4aAac192,
    OggOpus128,
    Wav
}

public sealed record ExportFormatOption(AudioExportFormat Format, string Label, string Description)
{
    public override string ToString() => Label;
}

public sealed record SliceDurationOption(int Minutes, string Label)
{
    public override string ToString() => Label;
}

public sealed record GuildItem(ulong Id, string Name, int VoiceChannelCount)
{
    public override string ToString() => $"{Name} ({VoiceChannelCount} 个语音频道)";
}

public sealed record VoiceChannelItem(ulong Id, ulong GuildId, string Name, int ConnectedUserCount)
{
    public override string ToString() => ConnectedUserCount > 0
        ? $"🔊 {Name}  ({ConnectedUserCount} 人在线)"
        : $"🔊 {Name}";
}

public sealed record TrackStatusSnapshot(
    ulong UserId,
    string DisplayName,
    uint? CurrentSsrc,
    bool HasAudioStream,
    bool IsMicMuted,
    bool IsSpeaking,
    double MeterLevel,
    double DbFs,
    long ReceivedFrames,
    double RecordedActiveSeconds,
    long RecordedBytes);

public sealed class SessionMetadata
{
    public string SessionDirectory { get; init; } = string.Empty;
    public string GuildName { get; init; } = string.Empty;
    public string ChannelName { get; init; } = string.Empty;
    public ulong ChannelId { get; init; }
    public int SegmentIndex { get; init; } = 1;
    public string ExportFormat { get; init; } = "Flac";
    public int SampleRate { get; init; }
    public int Channels { get; init; }
    public int BitsPerSample { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset EndedAt { get; init; }
    public double DurationSeconds { get; init; }
    public long TotalSamplesPerTrack { get; init; }
    public long TotalExportBytes { get; init; }
    public List<TrackMetadata> Tracks { get; init; } = [];
}

public sealed class RecordingSummary
{
    public string OutputDirectory { get; init; } = string.Empty;
    public string GuildName { get; init; } = string.Empty;
    public string ChannelName { get; init; } = string.Empty;
    public ulong ChannelId { get; init; }
    public int SliceDurationMinutes { get; init; }
    public string ExportFormat { get; init; } = "Flac";
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset EndedAt { get; init; }
    public double TotalDurationSeconds { get; init; }
    public long TotalExportBytes { get; init; }
    public int SavedSegmentCount { get; init; }
    public List<SessionMetadata> Segments { get; init; } = [];
}

public sealed class TrackMetadata
{
    public ulong UserId { get; init; }
    public string DisplayName { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public long FileSizeBytes { get; init; }
    public long TotalSamples { get; init; }
    public double ActiveAudioSeconds { get; init; }
    public long PacketCount { get; init; }
    public long SilenceGapCount { get; init; }
}
