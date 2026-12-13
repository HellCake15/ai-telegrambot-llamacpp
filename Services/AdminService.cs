using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;

namespace AITelegramBot;

/// <summary>Статистика машины и управление питанием для админ-панели.</summary>
public sealed class AdminService(AdminSettings admin, LlamaSettings llama, LlamaClient llamaClient)
{
    private readonly AdminSettings _admin = admin;
    private readonly LlamaSettings _llama = llama;
    private readonly LlamaClient _client = llamaClient;

    public async Task<string> GetStatsAsync(CancellationToken ct = default)
    {
        var sb = new StringBuilder();

        var model = await _client.GetModelInfoAsync(ct);
        sb.AppendLine("🧠 <b>llama.cpp</b>");
        sb.AppendLine($"   адрес: <code>{Html(_llama.BaseUrl)}</code>");
        sb.AppendLine(model is null
            ? "   ⚠️ сервер не отвечает"
            : $"   модель: <code>{Html(ModelCatalog.ShortName(model))}</code>");
        if (await _client.GetSlotsAsync(ct: ct) is { } slots)
            sb.AppendLine($"   слоты: {slots.Busy}/{slots.Total} занято");
        sb.AppendLine();

        if (!OperatingSystem.IsLinux())
        {
            sb.AppendLine($"🖥 Платформа: {Environment.OSVersion}");
            sb.AppendLine($"🧮 Ядер: {Environment.ProcessorCount}");
            return sb.ToString().TrimEnd();
        }

        // нагрузка
        try
        {
            var load = File.ReadAllText("/proc/loadavg").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            sb.AppendLine($"📊 <b>Нагрузка:</b> {load[0]} / {load[1]} / {load[2]}");
        }
        catch { /* не критично */ }

        sb.AppendLine($"🧮 <b>Ядер:</b> {Environment.ProcessorCount}");

        // память
        try
        {
            long totalKb = 0, availKb = 0;
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:")) totalKb = ParseKb(line);
                else if (line.StartsWith("MemAvailable:")) availKb = ParseKb(line);
            }
            if (totalKb > 0)
            {
                var usedKb = totalKb - availKb;
                sb.AppendLine($"🧠 <b>RAM:</b> {Gb(usedKb)} / {Gb(totalKb)} ГБ");
            }
        }
        catch { }

        // диск
        try
        {
            var root = DriveInfo.GetDrives().FirstOrDefault(d => d.Name == "/")
                       ?? DriveInfo.GetDrives().FirstOrDefault(d => d.IsReady);
            if (root is not null)
            {
                var free = root.AvailableFreeSpace / 1024d / 1024 / 1024;
                var total = root.TotalSize / 1024d / 1024 / 1024;
                sb.AppendLine($"💾 <b>Диск /:</b> {free:0.0} / {total:0.0} ГБ свободно");
            }
        }
        catch { }

        // температура
        try
        {
            var temps = new List<(string Name, double C)>();
            foreach (var zone in Directory.GetDirectories("/sys/class/thermal", "thermal_zone*"))
            {
                var tempPath = Path.Combine(zone, "temp");
                if (!File.Exists(tempPath)) continue;
                if (!double.TryParse(File.ReadAllText(tempPath).Trim(), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var milli)) continue;
                var name = "zone";
                var typePath = Path.Combine(zone, "type");
                if (File.Exists(typePath)) name = File.ReadAllText(typePath).Trim();
                temps.Add((name, milli / 1000d));
            }
            if (temps.Count > 0)
            {
                var hottest = temps.OrderByDescending(t => t.C).Take(3)
                    .Select(t => $"{t.Name} {t.C:0}°C");
                sb.AppendLine($"🌡 <b>Температура:</b> {string.Join(", ", hottest)}");
            }
        }
        catch { }

        // аптайм
        try
        {
            var up = double.Parse(File.ReadAllText("/proc/uptime").Split(' ')[0], CultureInfo.InvariantCulture);
            var ts = TimeSpan.FromSeconds(up);
            var text = ts.Days > 0
                ? $"{ts.Days} д {ts.Hours} ч {ts.Minutes} мин"
                : $"{ts.Hours} ч {ts.Minutes} мин";
            sb.AppendLine($"⏱ <b>Аптайм:</b> {text}");
        }
        catch { }

        // свободное место в каталоге бота
        try
        {
            var baseDir = new DriveInfo(Path.GetPathRoot(AppContext.BaseDirectory) ?? "/");
            if (baseDir.IsReady)
                sb.AppendLine($"📦 Свободно рядом с ботом: {baseDir.AvailableFreeSpace / 1024d / 1024 / 1024:0.0} ГБ");
        }
        catch { }

        return sb.ToString().TrimEnd();
    }

    public async Task<(bool Ok, string Message)> RebootAsync(string? customCommand, CancellationToken ct = default)
    {
        var cmd = string.IsNullOrWhiteSpace(customCommand) ? _admin.RebootCommand : customCommand;
        return await RunPowerAsync(cmd, ct);
    }

    public async Task<(bool Ok, string Message)> ShutdownAsync(CancellationToken ct = default)
        => await RunPowerAsync(_admin.ShutdownCommand, ct);

    private async Task<(bool Ok, string Message)> RunPowerAsync(string command, CancellationToken ct)
    {
        if (!_admin.AllowReboot)
            return (false, "управление питанием выключено: Admin.AllowReboot = false");
        if (!OperatingSystem.IsLinux())
            return (false, "управление питанием поддерживается только на Linux");
        if (string.IsNullOrWhiteSpace(command))
            return (false, "команда не задана в конфиге");

        try
        {
            var psi = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);

            using var p = Process.Start(psi);
            if (p is null) return (false, "не удалось запустить команду");

            var stderr = p.StandardError.ReadToEndAsync(ct);
            var stdout = p.StandardOutput.ReadToEndAsync(ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await p.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // reboot/shutdown не всегда успевают вернуть код — команда уже ушла
                return (true, "команда отправлена");
            }

            var err = (await stderr).Trim();
            if (p.ExitCode == 0) return (true, "команда выполнена");
            _ = stdout;
            return (false, $"код {p.ExitCode}: {Truncate(err, 200)}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static long ParseKb(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], out var kb) ? kb : 0;
    }

    private static string Gb(long kb) => (kb / 1024d / 1024).ToString("0.0");
    private static string Html(string s) => WebUtility.HtmlEncode(s);
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
