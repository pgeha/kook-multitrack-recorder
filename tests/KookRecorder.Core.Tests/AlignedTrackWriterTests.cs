using System.Buffers.Binary;
using KookRecorder.Core.Audio;
using KookRecorder.Core.Models;
using Xunit;

namespace KookRecorder.Core.Tests;

public sealed class FakeTimeSource : ITimeSource
{
    public double CurrentSeconds { get; set; }
    public long GetTimestamp() => (long)Math.Round(CurrentSeconds * 1000.0);
    public double GetElapsedSeconds(long startTick) => CurrentSeconds - (startTick / 1000.0);
}

public sealed class AlignedTrackWriterTests : IDisposable
{
    private readonly string _tempDir;

    public AlignedTrackWriterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kook_rec_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    private static byte[] CreateToneFrameStereo(int durationMs, short amplitude = 10000)
    {
        int frames = PcmFormat.SampleRate * durationMs / 1000;
        byte[] pcm = new byte[frames * PcmFormat.InputBytesPerFrame];
        for (int i = 0; i < frames; i++)
        {
            int offset = i * 4;
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset, 2), amplitude);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(offset + 2, 2), (short)-amplitude);
        }
        return pcm;
    }

    [Fact]
    public async Task MultitrackSession_AlignsLateJoinAndMuteGaps_ToIdenticalWavLengths()
    {
        var clock = new FakeTimeSource { CurrentSeconds = 0.0 };
        using var session = new MultitrackSession(_tempDir, "TestGuild", "Voice Room 1", 1001, outputChannels: 2, timeSource: clock);

        byte[] frame60ms = CreateToneFrameStereo(60, 12000);

        // User A speaks right at the start (0.06s, 0.12s, 0.18s)
        clock.CurrentSeconds = 0.06;
        session.WriteUserFrame(101, "Alice", frame60ms);
        clock.CurrentSeconds = 0.12;
        session.WriteUserFrame(101, "Alice", frame60ms);
        clock.CurrentSeconds = 0.18;
        session.WriteUserFrame(101, "Alice", frame60ms);

        // User B joins late at 2.06s and speaks 1 frame
        clock.CurrentSeconds = 2.06;
        session.WriteUserFrame(202, "Bob / 队长", frame60ms);

        // User A unmutes and speaks again at 3.06s (after ~2.88s gap)
        clock.CurrentSeconds = 3.06;
        session.WriteUserFrame(101, "Alice", frame60ms);

        // Stop recording at 5.00s
        clock.CurrentSeconds = 5.00;
        SessionMetadata meta = await session.StopAndFinalizeAsync();

        Assert.Equal(2, meta.Tracks.Count);
        Assert.Equal(5.0, meta.DurationSeconds, precision: 2);
        Assert.Equal(240000, meta.TotalSamplesPerTrack); // 5s * 48000Hz

        string aliceWav = Path.Combine(meta.SessionDirectory, meta.Tracks.Single(t => t.UserId == 101).FileName);
        string bobWav = Path.Combine(meta.SessionDirectory, meta.Tracks.Single(t => t.UserId == 202).FileName);

        Assert.True(File.Exists(aliceWav));
        Assert.True(File.Exists(bobWav));
        Assert.True(File.Exists(Path.Combine(meta.SessionDirectory, "session_meta.json")));

        // Verify both WAV files have EXACT identical byte size: 44-byte header + 240000 frames * 4 bytes
        long expectedFileSize = 44 + (240000L * 4);
        Assert.Equal(expectedFileSize, new FileInfo(aliceWav).Length);
        Assert.Equal(expectedFileSize, new FileInfo(bobWav).Length);

        // Verify WAV header fields
        byte[] bobBytes = await File.ReadAllBytesAsync(bobWav);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bobBytes, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(bobBytes, 8, 4));
        Assert.Equal((ushort)2, BinaryPrimitives.ReadUInt16LittleEndian(bobBytes.AsSpan(22, 2)));
        Assert.Equal((uint)48000, BinaryPrimitives.ReadUInt32LittleEndian(bobBytes.AsSpan(24, 4)));
        Assert.Equal((uint)(240000 * 4), BinaryPrimitives.ReadUInt32LittleEndian(bobBytes.AsSpan(40, 4)));

        // Bob should be silent at t=1.0s (sample 48000), audible at t=2.01s (sample 96480), silent at t=4.0s
        short bobAt1s = BinaryPrimitives.ReadInt16LittleEndian(bobBytes.AsSpan(44 + 48000 * 4, 2));
        short bobAt2_01s = BinaryPrimitives.ReadInt16LittleEndian(bobBytes.AsSpan(44 + 96480 * 4, 2));
        short bobAt4s = BinaryPrimitives.ReadInt16LittleEndian(bobBytes.AsSpan(44 + 192000 * 4, 2));

        Assert.Equal(0, bobAt1s);
        Assert.Equal(12000, bobAt2_01s);
        Assert.Equal(0, bobAt4s);
    }

    [Fact]
    public async Task MultitrackSession_MonoDownmix_ProducesValidHalfSizeWav()
    {
        var clock = new FakeTimeSource { CurrentSeconds = 0.0 };
        using var session = new MultitrackSession(_tempDir, "TestGuild", "MonoRoom", 1002, outputChannels: 1, timeSource: clock);
        clock.CurrentSeconds = 0.06;

        // Left = 8000, Right = 4000 -> expected mono = (8000 + 4000) / 2 = 6000
        int frames = 2880;
        byte[] stereo = new byte[frames * 4];
        for (int i = 0; i < frames; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(stereo.AsSpan(i * 4, 2), 8000);
            BinaryPrimitives.WriteInt16LittleEndian(stereo.AsSpan(i * 4 + 2, 2), 4000);
        }

        session.WriteUserFrame(303, "Charlie", stereo);
        clock.CurrentSeconds = 1.00;
        SessionMetadata meta = await session.StopAndFinalizeAsync();

        string wavPath = Path.Combine(meta.SessionDirectory, meta.Tracks[0].FileName);
        byte[] wav = await File.ReadAllBytesAsync(wavPath);

        Assert.Equal(44 + 48000 * 2, wav.Length);
        Assert.Equal((ushort)1, BinaryPrimitives.ReadUInt16LittleEndian(wav.AsSpan(22, 2)));
        Assert.Equal((short)6000, BinaryPrimitives.ReadInt16LittleEndian(wav.AsSpan(44, 2)));
    }

    [Fact]
    public void MeterCalculation_ReturnsExpectedRange()
    {
        byte[] silent = new byte[960 * 4];
        (double sLevel, double sDb) = PcmFormat.CalculateMeterLevel(silent);
        Assert.Equal(0.0, sLevel);
        Assert.Equal(-60.0, sDb);

        byte[] loud = CreateToneFrameStereo(20, 16384);
        (double lLevel, double lDb) = PcmFormat.CalculateMeterLevel(loud);
        Assert.InRange(lLevel, 0.85, 0.95);
        Assert.InRange(lDb, -7.0, -5.0);
    }

    [Fact]
    public async Task MultitrackSession_FlacExportAndSessionLog_DramaticallyReducesSize()
    {
        if (!FlacExporter.IsFfmpegAvailable())
            return;

        var clock = new FakeTimeSource { CurrentSeconds = 0.06 };
        using var session = new MultitrackSession(_tempDir, "TestGuild", "FlacRoom", 1003, outputChannels: 1, timeSource: clock);

        byte[] frame = CreateToneFrameStereo(60, 8000);
        session.WriteUserFrame(404, "Dave", frame);

        // 5 seconds mostly silence + 60ms tone
        clock.CurrentSeconds = 5.0;
        SessionMetadata meta = await session.StopAndFinalizeAsync(
            exportFormat: AudioExportFormat.Flac,
            keepOriginalWav: false,
            sessionLogs: ["[21:00:00] Test log line 1", "[21:00:05] Test log line 2"]);

        Assert.Equal("Flac", meta.ExportFormat);
        Assert.EndsWith(".flac", meta.Tracks[0].FileName);
        Assert.True(File.Exists(Path.Combine(meta.SessionDirectory, meta.Tracks[0].FileName)));
        Assert.False(File.Exists(Path.Combine(meta.SessionDirectory, Path.ChangeExtension(meta.Tracks[0].FileName, ".wav"))));
        Assert.True(File.Exists(Path.Combine(meta.SessionDirectory, "session.log")));

        // Raw 5s mono WAV is ~480 KB; FLAC with silence should be under 30 KB
        Assert.InRange(meta.TotalExportBytes, 100, 30000);
    }

    [Fact]
    public async Task SegmentedRecordingController_RotatesSlicesAndSavesEachSegmentIndependently()
    {
        // Simulate a 3-segment recording with 10-second slices (testing exact slice rotation logic rapidly)
        var clock = new FakeTimeSource { CurrentSeconds = 0.0 };
        var savedSegments = new List<SessionMetadata>();
        byte[] frame60ms = CreateToneFrameStereo(60, 10000);

        using var controller = new SegmentedRecordingController(
            rootOutputDirectory: _tempDir,
            guildName: "TestGuild",
            channelName: "LongRoom",
            channelId: 2001,
            outputChannels: 1,
            exportFormat: AudioExportFormat.Wav,
            keepOriginalWav: false,
            sliceDuration: TimeSpan.FromSeconds(10),
            timeSource: clock,
            enableBackgroundTimer: false);

        controller.SegmentSaved += meta => { lock (savedSegments) savedSegments.Add(meta); };

        // Segment 1 (0s .. 10s): Alice speaks at 1s
        clock.CurrentSeconds = 1.0;
        controller.WriteUserFrame(101, "Alice", frame60ms);
        Assert.Equal(1, controller.CurrentSegmentIndex);

        // Cross 10s boundary -> triggers rotation to Segment 2; Bob speaks at 12s (t=2s inside Segment 2)
        clock.CurrentSeconds = 10.1;
        Assert.True(controller.CheckAndRotateIfDue());
        Assert.Equal(2, controller.CurrentSegmentIndex);

        clock.CurrentSeconds = 12.0;
        controller.WriteUserFrame(202, "Bob", frame60ms);

        // Cross 20s boundary -> triggers rotation to Segment 3; Alice & Bob speak at 22s
        clock.CurrentSeconds = 20.2;
        Assert.True(controller.CheckAndRotateIfDue());
        Assert.Equal(3, controller.CurrentSegmentIndex);

        clock.CurrentSeconds = 22.0;
        controller.WriteUserFrame(101, "Alice", frame60ms);
        controller.WriteUserFrame(202, "Bob", frame60ms);

        // Stop at 25s
        clock.CurrentSeconds = 25.0;
        RecordingSummary summary = await controller.StopAndFinalizeAllAsync();

        Assert.Equal(3, summary.SavedSegmentCount);
        Assert.Equal(3, summary.Segments.Count);
        Assert.True(File.Exists(Path.Combine(summary.OutputDirectory, "recording_summary.json")));

        // Verify each segment lives in its own part_00X folder and has valid WAV files
        Assert.Equal(1, summary.Segments[0].SegmentIndex);
        Assert.Single(summary.Segments[0].Tracks);
        Assert.Equal(101UL, summary.Segments[0].Tracks[0].UserId);

        Assert.Equal(2, summary.Segments[1].SegmentIndex);
        Assert.Single(summary.Segments[1].Tracks);
        Assert.Equal(202UL, summary.Segments[1].Tracks[0].UserId);

        Assert.Equal(3, summary.Segments[2].SegmentIndex);
        Assert.Equal(2, summary.Segments[2].Tracks.Count);

        foreach (SessionMetadata seg in summary.Segments)
        {
            Assert.True(File.Exists(Path.Combine(seg.SessionDirectory, "session_meta.json")));
            foreach (TrackMetadata track in seg.Tracks)
            {
                string trackPath = Path.Combine(seg.SessionDirectory, track.FileName);
                Assert.True(File.Exists(trackPath));
                Assert.True(new FileInfo(trackPath).Length > 44);
            }
        }
    }

    [Fact]
    public void WavFileWriter_CheckpointsValidHeaderPeriodically_BeforeFinalize()
    {
        string wavPath = Path.Combine(_tempDir, "checkpoint_test.wav");
        byte[] oneSecondMono = new byte[PcmFormat.SampleRate * 2]; // 96 KB = 1s mono

        using var writer = new WavFileWriter(wavPath, PcmFormat.SampleRate, channels: 1);
        // Write 16 seconds (> 15s checkpoint interval) without calling FinalizeHeader()
        for (int s = 0; s < 16; s++)
            writer.WritePcm(oneSecondMono);

        // Read the file WHILE writer is still open (simulating crash/power-loss recovery)
        using var reader = new FileStream(wavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] header = new byte[44];
        int read = reader.Read(header, 0, 44);
        Assert.Equal(44, read);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(header, 0, 4));
        Assert.Equal("WAVE", System.Text.Encoding.ASCII.GetString(header, 8, 4));
        uint dataBytes = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(40, 4));
        Assert.True(dataBytes >= 15 * 96000);
    }

    [Fact]
    public void SliceDurationOptions_IncludesRequested30_60_120MinuteTiers()
    {
        int[] minutes = FlacExporter.SliceDurationOptions.Select(o => o.Minutes).ToArray();
        Assert.Contains(30, minutes);
        Assert.Contains(60, minutes);
        Assert.Contains(120, minutes);
        Assert.Contains(0, minutes);
    }

    [Theory]
    [InlineData(AudioExportFormat.Flac, ".flac")]
    [InlineData(AudioExportFormat.OggOpus128, ".ogg")]
    [InlineData(AudioExportFormat.M4aAac192, ".m4a")]
    public async Task MultitrackSession_RealtimeStreamingCompression_CreatesNoTempWavAndProducesValidAlignedTracks(
        AudioExportFormat format, string expectedExt)
    {
        if (!FlacExporter.IsFfmpegAvailable())
            return;

        var clock = new FakeTimeSource { CurrentSeconds = 0.0 };
        using var session = new MultitrackSession(
            _tempDir,
            "StreamGuild",
            $"StreamRoom_{format}",
            3001,
            outputChannels: 2,
            timeSource: clock,
            exportFormat: format,
            keepOriginalWav: false);

        Assert.True(session.IsRealtimeStreaming);

        byte[] frame60ms = CreateToneFrameStereo(60, 11000);
        // Alice speaks early (0.06s), Bob joins late (2.06s)
        clock.CurrentSeconds = 0.06;
        session.WriteUserFrame(101, "Alice", frame60ms);
        clock.CurrentSeconds = 0.12;
        session.WriteUserFrame(101, "Alice", frame60ms);

        clock.CurrentSeconds = 2.06;
        session.WriteUserFrame(202, "Bob", frame60ms);

        // Ensure zero .wav files exist even DURING active recording
        Assert.Empty(Directory.GetFiles(session.SessionDirectory, "*.wav"));

        clock.CurrentSeconds = 4.00;
        SessionMetadata meta = await session.StopAndFinalizeAsync();

        Assert.Equal(format.ToString(), meta.ExportFormat);
        Assert.Equal(2, meta.Tracks.Count);
        Assert.Empty(Directory.GetFiles(meta.SessionDirectory, "*.wav"));

        foreach (TrackMetadata track in meta.Tracks)
        {
            Assert.EndsWith(expectedExt, track.FileName);
            string fullPath = Path.Combine(meta.SessionDirectory, track.FileName);
            Assert.True(File.Exists(fullPath));
            Assert.True(track.FileSizeBytes > 500);
            // 4s stereo WAV would be 768 KB; realtime compressed should be vastly smaller (< 150 KB)
            Assert.True(track.FileSizeBytes < 150_000, $"Expected compact file for {format}, got {track.FileSizeBytes} bytes");
        }
    }
}
