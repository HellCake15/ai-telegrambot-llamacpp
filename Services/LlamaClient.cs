using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AITelegramBot;

/// <summary>
/// Клиент к OpenAI-совместимому API llama.cpp server (по умолчанию http://127.0.0.1:9931).
/// </summary>
public sealed class LlamaClient
{
    private readonly HttpClient _http;
    private readonly LlamaSettings _settings;

    public LlamaClient(LlamaSettings settings)
    {
        _settings = settings;
        _http = new HttpClient
        {
            BaseAddress = new Uri(settings.BaseUrl.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(Math.Max(1, settings.TimeoutMinutes)),
        };
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            _http.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", settings.ApiKey);
    }

    /// <summary>Проверка доступности сервера + имя загруженной модели.</summary>
    public async Task<string?> GetModelInfoAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync("v1/models", ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var model = doc.RootElement.GetProperty("data")[0];
            return model.GetProperty("id").GetString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Поддерживает ли загруженная модель картинки (по input_modalities). null = неизвестно.</summary>
    public async Task<bool?> SupportsImagesAsync(CancellationToken ct = default)
    {
        try
        {
            using var resp = await _http.GetAsync("v1/models", ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var data = doc.RootElement.GetProperty("data")[0];
            if (!data.TryGetProperty("architecture", out var arch)) return null;
            if (!arch.TryGetProperty("input_modalities", out var mods)) return null;
            return mods.EnumerateArray().Any(e => e.GetString() == "image");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Отправка контекста модели, возврат текста ответа.</summary>
    public async Task<string> CompleteAsync(IReadOnlyList<StoredMessage> history, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(new
        {
            model = string.IsNullOrWhiteSpace(_model) ? (object?)null : _model,
            messages = BuildMessages(history),
            stream = false,
            temperature = 0.7,
        });

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await _http.PostAsync("v1/chat/completions", content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (!resp.IsSuccessStatusCode)
            throw new LlamaException($"llama.cpp вернул {(int)resp.StatusCode}: {Truncate(body, 300)}");

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var msg = choices[0].GetProperty("message");
            if (msg.TryGetProperty("content", out var contentEl))
            {
                var c = contentEl.GetString();
                if (!string.IsNullOrWhiteSpace(c)) return c;
            }
            // reasoning-модели могут класть ответ в reasoning_content
            if (msg.TryGetProperty("reasoning_content", out var rc))
                return rc.GetString() ?? "";
        }
        throw new LlamaException("Неожиданный ответ llama.cpp: " + Truncate(body, 300));
    }

    private string _model => _settings.Model;

    private static List<object> BuildMessages(IReadOnlyList<StoredMessage> history)
    {
        // history уже включает system-сообщение в начале (добавляет UpdateRouter)
        var messages = new List<object>(history.Count);
        foreach (var m in history)
        {
            var textParts = m.Parts.Where(p => p.Text is not null).Select(p => p.Text!).ToList();
            var mediaParts = m.Parts.Where(p => p.ImageUrl is not null || p.VideoUrl is not null || p.AudioUrl is not null).ToList();

            if (mediaParts.Count == 0)
            {
                // обычный текстовый ответ — контент строкой
                messages.Add(new { role = m.Role, content = string.Join("\n", textParts) });
            }
            else
            {
                var content = new List<object>();
                var text = string.Join("\n", textParts);
                if (!string.IsNullOrWhiteSpace(text))
                    content.Add(new { type = "text", text });

                foreach (var p in mediaParts)
                {
                    if (p.ImageUrl is not null)
                        content.Add(new { type = "image_url", image_url = new { url = p.ImageUrl } });
                    else if (p.VideoUrl is not null)
                        content.Add(new { type = "video_url", video_url = new { url = p.VideoUrl } });
                    else if (p.AudioUrl is not null)
                        content.Add(new { type = "input_audio", input_audio = new { data = p.AudioUrl } });
                }
                messages.Add(new { role = m.Role, content });
            }
        }
        return messages;
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

public sealed class LlamaException(string message) : Exception(message);