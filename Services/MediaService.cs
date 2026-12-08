using System.Diagnostics;
using System.Globalization;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;
using Telegram.Bot;
using Telegram.Bot.Types;
using IOFile = System.IO.File;

namespace AITelegramBot;

/// <summary>
/// Загрузка медиа из Telegram и подготовка его для отправки в нейросеть:
/// фото/стикеры -> JPEG (data-URL), GIF/видео -> до 4 кадров JPEG (через ffmpeg),
/// голосовые -> ogg/opus.
/// </summary>
public sealed class MediaService
{
    private const int MaxImageSide = 1024;   // уменьшаем большие картинки
    private const long MaxVideoBytes = 32L * 1024 * 1024;
    private const long MaxAudioBytes = 16L * 1024 * 1024;

    private static readonly bool HasFfmpeg = CheckFfmpeg();

    private readonly ITelegramBotClient _bot;

    public MediaService(ITelegramBotClient bot) => _bot = bot;

    /// <summary>Скачивает файл по file_id во временный файл и возвращает его путь.</summary>
    public async Task<string> DownloadAsync(string fileId, string extension, CancellationToken ct)
    {
        var file = await _bot.GetFile(fileId, ct);
        if (string.IsNullOrEmpty(file.FilePath))
            throw new InvalidOperationException("Telegram не отдал путь к файлу.");

        var path = Path.Combine(Path.GetTempPath(), $"aitg_{Guid.NewGuid():N}{extension}");
        await using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            // ВАЖНО: в Telegram.Bot 22 первый аргумент — путь файла на сервере (filePath),
            // а не file_id. Раньше сюда передавался fileId — из-за этого скачивание падало.
            await _bot.DownloadFile(file.FilePath, fs, ct);
        }
        return path;
    }

    /// <summary>Фото -> сжатый JPEG data-URL.</summary>
    public async Task<string> PhotoToDataUrlAsync(PhotoSize[] sizes, CancellationToken ct)
    {
        var largest = sizes.MaxBy(s => s.Width * s.Height)!;
        var path = await DownloadAsync(largest.FileId, ".jpg", ct);
        try
        {
            var jpg = ToScaledJpeg(path);
            return "data:image/jpeg;base64," + Convert.ToBase64String(jpg);
        }
        finally
        {
            TryDelete(path);
        }
    }

    /// <summary>
    /// Стикер -> список картинок (data-URL).
    /// Статические webp/png конвертируются, видео-стикеры берутся первым кадром,
    /// анимированные tgs (lottie) не поддерживаются — вернётся пустой список.
    /// </summary>
    public async Task<List<string>> StickerImagesAsync(Sticker sticker, CancellationToken ct)
    {
        if (sticker.IsAnimated) return [];  // tgs/lottie — модель такое не понимает

        if (sticker.IsVideo)
        {
            // видео-стикер (webm) -> один кадр
            var frames = await VideoToFramesAsync(sticker.FileId, sticker.FileSize ?? 0, 1, ct);
            return frames;
        }

        var file = await _bot.GetFile(sticker.FileId, ct);
        var ext = Path.GetExtension(file.FilePath ?? "");
        if (string.IsNullOrEmpty(ext)) ext = ".webp";

        var path = await DownloadAsync(sticker.FileId, ext, ct);
        try
        {
            if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase))
            {
                var bytes = await IOFile.ReadAllBytesAsync(path, ct);
                return ["data:image/png;base64," + Convert.ToBase64String(bytes)];
            }

            // webp -> jpeg (ImageSharp умеет webp из коробки)
            var jpg = ToScaledJpeg(path);
            return ["data:image/jpeg;base64," + Convert.ToBase64String(jpg)];
        }
        catch (UnknownImageFormatException)
        {
            return [];
        }
        finally
        {
            TryDelete(path);
        }
    }

    /// <summary>
    /// GIF-анимация / видео / видео-стикер -> до <paramref name="maxFrames"/> кадров JPEG.
    /// Кадры распределяются равномерно по длительности клипа (через ffmpeg/ffprobe).
    /// </summary>
    public async Task<List<string>> VideoToFramesAsync(string fileId, long fileSize, int maxFrames, CancellationToken ct)
    {
        var result = new List<string>();
        if (!HasFfmpeg) return result;
        if (fileSize > MaxVideoBytes) return result;

        var path = await DownloadAsync(fileId, ".mp4", ct);
        var frameDir = Path.Combine(Path.GetTempPath(), $"aitg_frames_{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(frameDir);
            var duration = await ProbeDurationAsync(path, ct);
            var fps = duration > 0.2 ? Math.Min(2.0, maxFrames / duration) : 2.0;
            if (fps <= 0) fps = 1;

            var pattern = Path.Combine(frameDir, "f_%03d.jpg");
            var args = $"-y -hide_banner -loglevel error -i \"{path}\" " +
                       $"-vf fps={fps.ToString("0.###", CultureInfo.InvariantCulture)} " +
                       $"-frames:v {maxFrames} -q:v 3 \"{pattern}\"";
            if (!await RunAsync("ffmpeg", args, ct)) return result;

            foreach (var frame in Directory.GetFiles(frameDir, "*.jpg").OrderBy(f => f))
            {
                try
                {
                    var jpg = ToScaledJpeg(frame);
                    result.Add("data:image/jpeg;base64," + Convert.ToBase64String(jpg));
                }
                catch (UnknownImageFormatException) { /* пропускаем битый кадр */ }
            }
            return result;
        }
        finally
        {
            TryDelete(path);
            try { Directory.Delete(frameDir, recursive: true); } catch { /* не критично */ }
        }
    }

    /// <summary>Видео/видеозаметка -> data-URL (устаревший путь; сейчас используется покадрово).</summary>
    public async Task<string?> VideoToDataUrlAsync(string fileId, long fileSize, CancellationToken ct)
    {
        if (fileSize > MaxVideoBytes) return null;
        var path = await DownloadAsync(fileId, ".mp4", ct);
        try
        {
            var bytes = await IOFile.ReadAllBytesAsync(path, ct);
            return "data:video/mp4;base64," + Convert.ToBase64String(bytes);
        }
        finally
        {
            TryDelete(path);
        }
    }

    /// <summary>Голосовое сообщение -> ogg/opus data-URL.</summary>
    public async Task<string?> VoiceToDataUrlAsync(string fileId, long fileSize, CancellationToken ct)
    {
        if (fileSize > MaxAudioBytes) return null;
        var path = await DownloadAsync(fileId, ".ogg", ct);
        try
        {
            var bytes = await IOFile.ReadAllBytesAsync(path, ct);
            return "data:audio/ogg;codecs=opus;base64," + Convert.ToBase64String(bytes);
        }
        finally
        {
            TryDelete(path);
        }
    }

    private static byte[] ToScaledJpeg(string path)
    {
        using var image = Image.Load(path);
        if (image.Width > MaxImageSide || image.Height > MaxImageSide)
        {
            image.Mutate(x => x.Resize(new ResizeOptions
            {
                Mode = ResizeMode.Max,
                Size = new Size(MaxImageSide, MaxImageSide),
            }));
        }
        using var ms = new MemoryStream();
        image.SaveAsJpeg(ms, new JpegEncoder { Quality = 85 });
        return ms.ToArray();
    }

    private static async Task<double> ProbeDurationAsync(string path, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo("ffprobe",
                $"-v error -show_entries format=duration -of csv=p=0 \"{path}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            return double.TryParse(output.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                ? d : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static async Task<bool> RunAsync(string file, string args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi)!;
            var stderr = await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0)
                Console.WriteLine($"ffmpeg ({p.ExitCode}): {stderr}");
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ffmpeg не запустился: {ex.Message}");
            return false;
        }
    }

    private static bool CheckFfmpeg()
    {
        try
        {
            var psi = new ProcessStartInfo("ffmpeg", "-version")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(3000);
            return p is not null && p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { IOFile.Delete(path); } catch { /* не критично */ }
    }
}