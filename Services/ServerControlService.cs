using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AITelegramBot;

/// <summary>Модель на сервере (как её видит start_qwen4.sh).</summary>
public sealed record RemoteModel(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("vision")] bool Vision,
    [property: JsonPropertyName("current")] bool Current);

/// <summary>
/// Управление моделями на сервере llama.cpp по SSH:
/// список моделей, выбор нужной и перезапуск сервера с ней.
/// </summary>
public sealed class ServerControlService
{
    private readonly ServerSettings _settings;
    private readonly string _baseUrl;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _switchLock = new(1, 1);

    public ServerControlService(ServerSettings settings, LlamaSettings llama)
    {
        _settings = settings;
        _baseUrl = llama.BaseUrl.TrimEnd('/');
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    }

    public bool Enabled => _settings.Enabled;

    /// <summary>Выполнить команду на сервере (локально или по SSH) и вернуть stdout.</summary>
    public async Task<string> RunAsync(string command, int timeoutSeconds, CancellationToken ct)
    {
        ProcessStartInfo psi;
        if (string.Equals(_settings.Mode, "local", StringComparison.OrdinalIgnoreCase))
        {
            // бот работает на том же сервере, что и llama.cpp — запускаем скрипт напрямую
            psi = new ProcessStartInfo("bash")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(command);
        }
        else
        {
            // команду передаём в base64 — никаких проблем с кавычками
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(command));
            psi = new ProcessStartInfo("ssh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("BatchMode=yes");
            psi.ArgumentList.Add("-o"); psi.ArgumentList.Add("ConnectTimeout=8");
            psi.ArgumentList.Add("-p"); psi.ArgumentList.Add(_settings.Port.ToString());
            if (!string.IsNullOrWhiteSpace(_settings.KeyPath))
            {
                psi.ArgumentList.Add("-i");
                psi.ArgumentList.Add(_settings.KeyPath);
            }
            psi.ArgumentList.Add($"{_settings.User}@{_settings.Host}");
            psi.ArgumentList.Add($"echo {b64} | base64 -d | bash");
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("не удалось запустить команду");
        var stdoutTask = p.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = p.StandardError.ReadToEndAsync(ct);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* уже умер */ }
            throw new TimeoutException($"Команда не завершилась за {timeoutSeconds} с.");
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (p.ExitCode != 0)
            throw new InvalidOperationException(
                $"Команда вернула код {p.ExitCode}: {Truncate(stderr.Trim(), 300)}");
        return stdout;
    }

    /// <summary>Список всех моделей на сервере.</summary>
    public async Task<List<RemoteModel>> ListModelsAsync(CancellationToken ct = default)
    {
        var output = await RunAsync($"{_settings.ScriptPath} json", 60, ct);
        var line = output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(l => l.StartsWith('['));
        if (line is null)
            throw new InvalidOperationException("Сервер не вернул список моделей.");
        return JsonSerializer.Deserialize<List<RemoteModel>>(line) ?? [];
    }

    /// <summary>Выбрать модель и перезапустить сервер. Ждёт, пока модель загрузится.</summary>
    public async Task<bool> SwitchModelAsync(string name, CancellationToken ct = default)
    {
        await _switchLock.WaitAsync(ct);
        try
        {
            var quoted = "'" + name.Replace("'", "'\\''") + "'";
            await RunAsync($"{_settings.ScriptPath} use {quoted} && {_settings.ScriptPath} start-bg", 60, ct);

            // ждём, пока llama.cpp поднимет порт и загрузит модель
            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(30, _settings.RestartTimeoutSeconds));
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(3000, ct);
                try
                {
                    using var resp = await _http.GetAsync($"{_baseUrl}/v1/models", ct);
                    if (resp.IsSuccessStatusCode) return true;
                }
                catch
                {
                    // сервер ещё грузится — это нормально
                }
            }
            return false;
        }
        finally
        {
            _switchLock.Release();
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}