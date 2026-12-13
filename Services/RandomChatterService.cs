using Telegram.Bot;
using Telegram.Bot.Types.Enums;

namespace AITelegramBot;

/// <summary>
/// Фоновый «болтун»: раз в некоторое время пишет короткую реплику в группы,
/// где владелец доступа включил рандомные сообщения.
/// </summary>
public sealed class RandomChatterService(
    ITelegramBotClient bot, ChatStore store, LlamaClient llama, AppSettings settings)
{
    private readonly ITelegramBotClient _bot = bot;
    private readonly ChatStore _store = store;
    private readonly LlamaClient _llama = llama;
    private readonly AppSettings _settings = settings;

    public async Task RunAsync(CancellationToken ct)
    {
        if (!_settings.RandomChatter.Enabled || !_settings.Groups.Enabled) return;

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await TickAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"🔁 рандом: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // остановка приложения
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        foreach (var group in await _store.ListRandomGroupsAsync(ct))
        {
            if (group.LastRandom is { } last)
            {
                var min = Math.Max(1, _settings.RandomChatter.MinMinutes);
                var max = Math.Max(min, _settings.RandomChatter.MaxMinutes);
                var span = max - min + 1;
                // стабильный «разброс» интервала для этой группы и этого поста
                var offset = (int)((uint)HashCode.Combine(group.ChatId, last.Ticks) % (uint)span);
                var wait = TimeSpan.FromMinutes(min + offset);
                if (now - last < wait) continue;
            }

            var countToday = group.RandomDay?.Date == now.Date ? group.RandomCount : 0;
            if (countToday >= Math.Max(1, _settings.RandomChatter.MaxPerDay)) continue;

            string? reply;
            try
            {
                reply = await GenerateAsync(group.ChatId, ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"🔁 рандом ({group.ChatId}): {ex.Message}");
                continue;
            }
            if (string.IsNullOrWhiteSpace(reply)) continue;

            try
            {
                await _bot.SendChatAction(group.ChatId, ChatAction.Typing, cancellationToken: ct);
                await _bot.SendMessage(group.ChatId, reply, cancellationToken: ct);
                await _store.MarkRandomSentAsync(group.ChatId, ct);
                Console.WriteLine($"🔁 рандом: написал в группу {group.ChatId}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"🔁 рандом ({group.ChatId}): не отправлено — {ex.Message}");
            }
        }
    }

    private async Task<string?> GenerateAsync(long chatId, CancellationToken ct)
    {
        var sessionId = await _store.GetOrCreateActiveSessionAsync(chatId, ct);
        var session = await _store.LoadSessionAsync(sessionId, ct) ?? new SessionData();
        var history = session.Messages.Where(m => m.Parts.Any(p => p.Text is not null)).ToList();
        if (history.Count == 0) return null;

        var take = Math.Max(2, _settings.RandomChatter.ContextMessages);
        var tail = history.Skip(Math.Max(0, history.Count - take)).ToList();

        var messages = new List<StoredMessage>
        {
            new()
            {
                Role = "system",
                Parts =
                [
                    MessagePart.FromText(
                        "Ты — участник дружеского группового чата. Напиши одну короткую живую реплику " +
                        "по теме разговора, до 200 символов. Без приветствий, без пояснений, без markdown — " +
                        "только саму реплику."),
                ],
            },
        };
        messages.AddRange(tail);
        messages.Add(new StoredMessage
        {
            Role = "user",
            Parts = [MessagePart.FromText("Напиши одну короткую реплику в этот чат.")],
        });

        var answer = (await _llama.CompleteAsync(messages, ct)).Trim();
        if (answer.Length > 400) answer = answer[..400];
        if (string.IsNullOrWhiteSpace(answer)) return null;

        session.Messages.Add(new StoredMessage
        {
            Role = "assistant",
            Parts = [MessagePart.FromText(answer)],
        });
        var max = _settings.Storage.MaxContextMessages;
        if (session.Messages.Count > max)
            session.Messages = session.Messages.Skip(session.Messages.Count - max).ToList();
        await _store.SaveSessionAsync(sessionId, session, ct);
        return answer;
    }
}
