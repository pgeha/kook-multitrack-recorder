using System.Diagnostics;
using KookRecorder.Core.Models;

namespace KookRecorder.Core.Audio;

public static class FlacExporter
{
    public static IReadOnlyList<ExportFormatOption> FormatOptions { get; } =
    [
        new(AudioExportFormat.Flac, "FLAC 实时无损压缩（推荐 • 省 ~94% 体积）", "边录边压、零临时 WAV、零同步延迟，通吃 32k–320k 与立体声频道"),
        new(AudioExportFormat.OggOpus128, "OGG / Opus 128k VBR 实时压缩（省 ~97%）", "边录边压、与 KOOK 同源 Opus 编码，Audacity / Reaper 原生支持"),
        new(AudioExportFormat.M4aAac192, "M4A / AAC 192k 实时压缩（剪辑最兼容）", "边录边压（流式分片防断电），PR / 剪映 / 达芬奇原生兼容"),
        new(AudioExportFormat.Wav, "WAV 无压缩原盘（最大体积）", "不经压缩直接写入原始 48kHz 16-bit PCM WAV")
    ];

    public static string GetFileExtension(AudioExportFormat format) => format switch
    {
        AudioExportFormat.Flac => ".flac",
        AudioExportFormat.M4aAac192 => ".m4a",
        AudioExportFormat.OggOpus128 => ".ogg",
        _ => ".wav"
    };

    public static IReadOnlyList<SliceDurationOption> SliceDurationOptions { get; } =
    [
        new(60, "每 1 小时切片（推荐）"),
        new(30, "每 30 分钟切片"),
        new(120, "每 2 小时切片"),
        new(0, "不分片（连续单文件）")
    ];

    public static bool IsFfmpegAvailable()
    {
        try
        {
            using Process? proc = Process.Start(new ProcessStartInfo
            {
                FileName = "ffmpeg",
                Arguments = "-version",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (proc is null)
                return false;
            proc.WaitForExit(3000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<string> ExportFromWavAsync(
        string wavPath,
        AudioExportFormat format,
        bool keepOriginalWav,
        CancellationToken cancellationToken = default)
    {
        if (format == AudioExportFormat.Wav)
            return wavPath;

        string targetExt = format switch
        {
            AudioExportFormat.Flac => ".flac",
            AudioExportFormat.M4aAac192 => ".m4a",
            AudioExportFormat.OggOpus128 => ".ogg",
            _ => ".wav"
        };

        string outPath = Path.ChangeExtension(wavPath, targetExt);

        var psi = new ProcessStartInfo
        {
            FileName = "ffmpeg",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(wavPath);

        switch (format)
        {
            case AudioExportFormat.Flac:
                psi.ArgumentList.Add("-threads");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("flac");
                psi.ArgumentList.Add("-compression_level");
                psi.ArgumentList.Add("5");
                break;

            case AudioExportFormat.M4aAac192:
                psi.ArgumentList.Add("-threads");
                psi.ArgumentList.Add("1");
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
                break;

            case AudioExportFormat.OggOpus128:
                psi.ArgumentList.Add("-threads");
                psi.ArgumentList.Add("1");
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
                break;
        }

        psi.ArgumentList.Add(outPath);

        using Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException("无法启动 ffmpeg 进程。");

        string stderr = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg 转码 {format} 失败 (ExitCode={proc.ExitCode}): {stderr.Trim()}");

        if (!keepOriginalWav && File.Exists(outPath))
            File.Delete(wavPath);

        return outPath;
    }
}
