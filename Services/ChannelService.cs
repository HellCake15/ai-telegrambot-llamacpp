using System.Collections.Concurrent;
using Telegram.Bot;
using Telegram.Bot.Types;
using IOFile = System.IO.File;

namespace AITelegramBot;

/// <summary>
/// Публикации в Telegram-канал: тексты от модели и мемы из коллекции.
/// Работает и по расписанию (автопост), и по команде «📤 Пост сейчас» из бота.
/// </summary>
public sealed class ChannelService(
    ITelegramBotClient bot, ChatStore store, LlamaClient llama, AppSettings settings)
{
    private readonly ITelegramBotClient _bot = bot;
    private readonly ChatStore _store = store;
    private readonly LlamaClient _llama = llama;
    private readonly AppSettings _settings = settings;

    // следующий допустимый пост для канала (чтобы интервал не «дрожал» каждый тик)
    private readonly ConcurrentDictionary<long, DateTime> _nextDue = new();

    public bool Enabled => _settings.Channel.Enabled;

    public async Task RunAsync(CancellationToken ct)
    {
        if (!_settings.Channel.Enabled) return;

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
                    return;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"⚠️ Канал: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // штатная остановка
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var channels = await _store.ListChannelsAsync(ct);
        var now = DateTime.UtcNow;
        foreach (var ch in channels)
        {
            if (!ch.AutoPost) continue;
            if (!Due(ch, now)) continue;

            try
            {
                var sent = await PostAsync(ch.ChatId, null, ct);
                if (sent)
                {
                    _nextDue[ch.ChatId] = now.AddMinutes(NextIntervalMinutes());
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ Канал {ch.ChatId}: {ex.Message}");
                // не долбим каждую минуту — попробуем позже
                _nextDue[ch.ChatId] = now.AddMinutes(15);
            }
        }
    }

    private bool Due(ChannelInfo ch, DateTime now)
    {
        if (!_nextDue.TryGetValue(ch.ChatId, out var due))
        {
            due = (ch.LastPost ?? now).AddMinutes(NextIntervalMinutes());
            _nextDue[ch.ChatId] = due;
        }
        return now >= due;
    }

    private int NextIntervalMinutes()
    {
        var min = Math.Max(5, _settings.Channel.MinMinutes);
        var max = Math.Max(min, _settings.Channel.MaxMinutes);
        return Random.Shared.Next(min, max + 1);
    }

    /// <summary>
    /// Публикует один пост в канал. meme = null — выбрать автоматически
    /// (с учётом MemeChance). Возвращает true, если что-то отправлено.
    /// </summary>
    public async Task<bool> PostAsync(long chatId, bool? meme, CancellationToken ct = default)
    {
        var channel = await _store.GetChannelAsync(chatId, ct);
        if (channel is null) return false;

        // лимит постов в сутки
        var today = DateTime.UtcNow.Date;
        if (channel.PostDay?.Date == today && channel.PostCount >= _settings.Channel.MaxPerDay)
            return false;

        var wantMeme = meme ?? DecideMeme(channel);
        if (wantMeme && channel.Memes && _settings.Channel.Memes)
        {
            if (await SendMemeAsync(channel, ct))
            {
                await _store.MarkChannelPostedAsync(chatId, ct);
                return true;
            }
            // мемов нет — если можно, пробуем текст
        }

        if (channel.Texts && _settings.Channel.Texts && await SendTextAsync(chatId, ct))
        {
            await _store.MarkChannelPostedAsync(chatId, ct);
            return true;
        }

        return false;
    }

    private bool DecideMeme(ChannelInfo channel)
    {
        if (!_settings.Channel.Memes || !channel.Memes) return false;
        if (!_settings.Channel.Texts || !channel.Texts) return true; // только мемы
        return Random.Shared.Next(0, 100) < Math.Clamp(_settings.Channel.MemeChance, 0, 100);
    }

    private async Task<bool> SendTextAsync(long chatId, CancellationToken ct)
    {
        var prompt = await _store.GetSettingAsync("channel.prompt", ct);
        if (string.IsNullOrWhiteSpace(prompt)) prompt = _settings.Channel.Prompt;
        var topic = await _store.GetSettingAsync("channel.topic", ct);

        var ask = string.IsNullOrWhiteSpace(topic)
            ? "Напиши новый пост."
            : $"Тема поста: {topic}\nНапиши пост на эту тему.";

        var history = new List<StoredMessage>
        {
            new() { Role = "system", Parts = [MessagePart.FromText(prompt!)] },
            new() { Role = "user", Parts = [MessagePart.FromText(ask)] },
        };

        var text = (await _llama.CompleteAsync(history, ct)).Trim();
        if (text.Length == 0) return false;

        await _bot.SendMessage(chatId, text, cancellationToken: ct);
        return true;
    }

    private async Task<bool> SendMemeAsync(ChannelInfo channel, CancellationToken ct)
    {
        var memes = await _store.ListMemesAsync(ct);
        if (memes.Count == 0) return false;

        var shuffled = memes.OrderBy(_ => Random.Shared.Next()).ToList();
        var caption = await _store.GetSettingAsync("channel.caption", ct);
        if (string.IsNullOrWhiteSpace(caption)) caption = _settings.Channel.MemeCaption;

        foreach (var m in shuffled)
        {
            var path = ResolvePath(m.File);
            if (path is null || !IOFile.Exists(path)) continue;

            try
            {
                await using var stream = IOFile.OpenRead(path);
                var file = InputFile.FromStream(stream, Path.GetFileName(path));
                await SendFileAsync(channel.ChatId, m.Kind, file, caption, ct);
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️ Мем {m.File}: {ex.Message}");
            }
        }
        return false;
    }

    private Task SendFileAsync(long chatId, string kind, InputFile file, string? caption,
        CancellationToken ct) => kind switch
    {
        "video" => _bot.SendVideo(chatId, file, caption: caption, cancellationToken: ct),
        "animation" => _bot.SendAnimation(chatId, file, caption: caption, cancellationToken: ct),
        "document" => _bot.SendDocument(chatId, file, caption: caption, cancellationToken: ct),
        _ => _bot.SendPhoto(chatId, file, caption: caption, cancellationToken: ct),
    };

    /// <summary>Относительный путь мема считается от каталога бота.</summary>
    public static string? ResolvePath(string file)
    {
        if (string.IsNullOrWhiteSpace(file)) return null;
        return Path.IsPathRooted(file) ? file : Path.GetFullPath(file);
    }

    /// <summary>Каталог для мемов (создаётся при необходимости).</summary>
    public static string EnsureMemesDir(string configured)
    {
        var dir = string.IsNullOrWhiteSpace(configured) ? "memes" : configured;
        var full = Path.IsPathRooted(dir) ? dir : Path.GetFullPath(dir);
        Directory.CreateDirectory(full);
        return full;
    }
}
