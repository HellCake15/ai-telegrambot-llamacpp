using System.Net;
using System.Text;
using System.Text.Json;
using Telegram.Bot;
using Telegram.Bot.Types;

namespace AITelegramBot;

/// <summary>
/// Локальный HTTP-API для рассылки рекламы/объявлений в чаты и группы.
/// POST /ad с заголовком X-Api-Key:
///   { "text": "...", "chat_id": 123 }        — в конкретный чат
///   { "text": "...", "groups": true }        — во все известные группы
///   { "text": "...", "all": true }           — во все известные чаты
///   { "photo": "https://...", "text": "..." } — с картинкой
/// </summary>
public sealed class AdsServer(AdsSettings settings, ITelegramBotClient bot, ChatStore store)
{
    private readonly AdsSettings _settings = settings;
    private readonly ITelegramBotClient _bot = bot;
    private readonly ChatStore _store = store;
    private HttpListener? _listener;

    public void Start(CancellationToken appToken)
    {
        if (!_settings.Enabled) return;

        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
        {
            Console.WriteLine("⚠️ Ads.Enabled = true, но Ads.ApiKey пуст — API рекламы не запущен.");
            return;
        }

        try
        {
            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://{_settings.Host}:{_settings.Port}/");
            _listener.Start();
            Console.WriteLine($"📣 API рекламы: http://{_settings.Host}:{_settings.Port}/ad");
            _ = Task.Run(() => LoopAsync(appToken), appToken);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"⚠️ Не удалось запустить API рекламы: {ex.Message}");
            _listener = null;
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener is { IsListening: true })
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync();
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (_listener is not { IsListening: true }) break;
                Console.WriteLine($"📣 API рекламы: {ex.Message}");
                continue;
            }

            _ = Task.Run(() => HandleAsync(ctx, ct), ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            if (req.HttpMethod == "GET" && req.Url?.AbsolutePath == "/health")
            {
                await WriteAsync(res, 200, """{"ok":true}""");
                return;
            }

            if (req.HttpMethod != "POST" || req.Url?.AbsolutePath != "/ad")
            {
                await WriteAsync(res, 404, """{"error":"not found"}""");
                return;
            }

            if (!string.Equals(req.Headers["X-Api-Key"], _settings.ApiKey, StringComparison.Ordinal))
            {
                await WriteAsync(res, 401, """{"error":"invalid api key"}""");
                return;
            }

            using var reader = new StreamReader(req.InputStream, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var text = root.TryGetProperty("text", out var t) ? t.GetString() : null;
            var photo = root.TryGetProperty("photo", out var p) ? p.GetString() : null;
            if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(photo))
            {
                await WriteAsync(res, 400, """{"error":"text or photo required"}""");
                return;
            }

            var targets = new List<long>();
            if (root.TryGetProperty("chat_id", out var cid) && cid.TryGetInt64(out var one))
                targets.Add(one);
            else if (root.TryGetProperty("groups", out var g) && g.ValueKind == JsonValueKind.True)
                targets.AddRange(await _store.ListGroupChatIdsAsync(ct));
            else if (root.TryGetProperty("all", out var a) && a.ValueKind == JsonValueKind.True)
                targets.AddRange(await _store.ListKnownChatIdsAsync(ct));

            var sent = 0;
            var failed = 0;
            foreach (var chatId in targets.Distinct())
            {
                try
                {
                    if (!string.IsNullOrWhiteSpace(photo))
                    {
                        await _bot.SendPhoto(chatId, InputFile.FromUri(photo),
                            caption: text, cancellationToken: ct);
                    }
                    else
                    {
                        await _bot.SendMessage(chatId, text!, cancellationToken: ct);
                    }
                    sent++;
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"📣 не отправлено в {chatId}: {ex.Message}");
                }
            }

            await WriteAsync(res, 200,
                JsonSerializer.Serialize(new { sent, failed, targets = targets.Count }));
        }
        catch (Exception ex)
        {
            try { await WriteAsync(res, 500, JsonSerializer.Serialize(new { error = ex.Message })); }
            catch { /* соединение уже закрыто */ }
        }
    }

    private static async Task WriteAsync(HttpListenerResponse res, int status, string json)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }
}
