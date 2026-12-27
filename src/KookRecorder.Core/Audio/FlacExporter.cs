using System.Diagnostics;
using KookRecorder.Core.Models;

namespace KookRecorder.Core.Audio;

public static class FlacExporter
{
    public static IReadOnlyList<ExportFormatOption> FormatOptions { get; } =
    [
        new(AudioExportFormat.Flac, "FLAC 无损压缩（推荐 • 省 ~94% 体积）", "比特级无损、零同步延迟，自动适配 32k–320k 及立体声频道"),
        new(AudioExportFormat.OggOpus128, "OGG / Opus 128k VBR（省 ~97% • 极小体积）", "与 KOOK 同源 Opus 编码，静音自动降码率，Audacity / Reaper 原生支持"),
        new(AudioExportFormat.M4aAac192, "M4A / AAC 192k（高音质 • 剪辑最兼容）", "适配高音质频道，Premiere / 剪映 / 达芬奇与系统播放器原生兼容"),
        new(AudioExportFormat.Wav, "WAV 无压缩原盘（最大体积）", "不经转码直接输出原始 48kHz 16-bit PCM WAV")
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
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("flac");
                psi.ArgumentList.Add("-compression_level");
                psi.ArgumentList.Add("8");
                break;

            case AudioExportFormat.M4aAac192:
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("aac");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("192k");
                psi.ArgumentList.Add("-movflags");
                psi.ArgumentList.Add("+faststart");
                break;

            case AudioExportFormat.OggOpus128:
                psi.ArgumentList.Add("-c:a");
                psi.ArgumentList.Add("libopus");
                psi.ArgumentList.Add("-b:a");
                psi.ArgumentList.Add("128k");
                psi.ArgumentList.Add("-vbr");
                psi.ArgumentList.Add("on");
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
