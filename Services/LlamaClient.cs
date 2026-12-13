using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AITelegramBot;

/// <summary>
/// Клиент к OpenAI-совместимому API (llama.cpp, vLLM, LM Studio и т.п.).
/// Умеет работать с несколькими адресами: у каждой модели может быть свой BaseUrl
/// и свой API-ключ (например, разные машины или облака с разными токенами).
/// </summary>
public sealed class LlamaClient
{
    private readonly LlamaSettings _settings;
    private readonly ConcurrentDictionary<string, HttpClient> _clients = new();

    public LlamaClient(LlamaSettings settings) => _settings = settings;

    private HttpClient Client(string? baseUrl, string? apiKey = null)
    {
        var url = (string.IsNullOrWhiteSpace(baseUrl) ? _settings.BaseUrl : baseUrl).TrimEnd('/') + "/";
        var key = string.IsNullOrWhiteSpace(apiKey) ? _settings.ApiKey : apiKey!;
        var cacheKey = url + "|" + key;

        return _clients.GetOrAdd(cacheKey, _ =>
        {
            var http = new HttpClient
            {
                BaseAddress = new Uri(url),
                Timeout = TimeSpan.FromMinutes(Math.Max(1, _settings.TimeoutMinutes)),
            };
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (!string.IsNullOrWhiteSpace(key))
                http.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", key);
            return http;
        });
    }

    // ─────────────────────────── модели ───────────────────────────

    public Task<string?> GetModelInfoAsync(CancellationToken ct = default) =>
        GetModelInfoAsync(null, null, ct);

    public Task<string?> GetModelInfoAsync(string? baseUrl, CancellationToken ct = default) =>
        GetModelInfoAsync(baseUrl, null, ct);

    /// <summary>Проверка доступности сервера + имя загруженной модели.</summary>
    public async Task<string?> GetModelInfoAsync(string? baseUrl, string? apiKey, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Client(baseUrl, apiKey).GetAsync("v1/models", ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.GetArrayLength() == 0) return null;
            return arr[0].GetProperty("id").GetString();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Список моделей, которые отдаёт сервер (для роутер-режима llama.cpp).</summary>
    public async Task<List<string>> ListModelsAsync(string? baseUrl = null, string? apiKey = null,
        CancellationToken ct = default)
    {
        var list = new List<string>();
        try
        {
            using var resp = await Client(baseUrl, apiKey).GetAsync("v1/models", ct);
            if (!resp.IsSuccessStatusCode) return list;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var arr)) return list;
            foreach (var el in arr.EnumerateArray())
            {
                var id = el.TryGetProperty("id", out var i) ? i.GetString() : null;
                if (!string.IsNullOrWhiteSpace(id)) list.Add(id!);
            }
        }
        catch
        {
            // сервер недоступен — просто пустой список
        }
        return list;
    }

    /// <summary>Поддерживает ли модель картинки (по input_modalities). null = неизвестно.</summary>
    public Task<bool?> SupportsImagesAsync(CancellationToken ct = default) =>
        SupportsImagesAsync(null, null, ct);

    public Task<bool?> SupportsImagesAsync(string? baseUrl, CancellationToken ct = default) =>
        SupportsImagesAsync(baseUrl, null, ct);

    public async Task<bool?> SupportsImagesAsync(string? baseUrl, string? apiKey,
        CancellationToken ct = default)
    {
        try
        {
            using var resp = await Client(baseUrl, apiKey).GetAsync("v1/models", ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.GetArrayLength() == 0) return null;
            var data = arr[0];
            if (!data.TryGetProperty("architecture", out var arch)) return null;
            if (!arch.TryGetProperty("input_modalities", out var mods)) return null;
            return mods.EnumerateArray().Any(e => e.GetString() == "image");
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Слоты llama.cpp: сколько занято из скольких. null = недоступно.</summary>
    public async Task<(int Busy, int Total)?> GetSlotsAsync(string? baseUrl = null,
        string? apiKey = null, CancellationToken ct = default)
    {
        try
        {
            using var resp = await Client(baseUrl, apiKey).GetAsync("slots", ct);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array) return null;

            int busy = 0, total = 0;
            foreach (var slot in root.EnumerateArray())
            {
                total++;
                if (slot.TryGetProperty("is_processing", out var p) && p.ValueKind == JsonValueKind.True) busy++;
            }
            return (busy, total);
        }
        catch
        {
            return null;
        }
    }

    // ─────────────────────────── генерация ───────────────────────────

    public Task<string> CompleteAsync(IReadOnlyList<StoredMessage> history, CancellationToken ct = default) =>
        CompleteAsync(history, null, null, null, ct);

    public Task<string> CompleteAsync(IReadOnlyList<StoredMessage> history,
        string? baseUrl, string? model, CancellationToken ct = default) =>
        CompleteAsync(history, baseUrl, null, model, ct);

    /// <summary>Отправка контекста модели, возврат текста ответа.</summary>
    public async Task<string> CompleteAsync(IReadOnlyList<StoredMessage> history,
        string? baseUrl, string? apiKey, string? model, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(new
        {
            model = string.IsNullOrWhiteSpace(model) ? (object?)null : model,
            messages = BuildMessages(history),
            stream = false,
            temperature = 0.7,
        });

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var resp = await Client(baseUrl, apiKey).PostAsync("v1/chat/completions", content, ct);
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
