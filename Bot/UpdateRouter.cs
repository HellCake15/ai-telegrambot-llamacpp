using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.Payments;
using Telegram.Bot.Types.ReplyMarkups;

namespace AITelegramBot;

/// <summary>
/// Маршрутизация всех обновлений: доступ, команды, меню, медиа, чаты-сессии,
/// модели, системные роли, оплата звёздами, группы, админка и реклама.
/// </summary>
public sealed class UpdateRouter
{
    private readonly ITelegramBotClient _bot;
    private readonly LlamaClient _llama;
    private readonly ChatStore _store;
    private readonly MediaService _media;
    private readonly ModelCatalog _catalog;
    private readonly AdminService _admin;
    private readonly AppSettings _settings;
    private readonly ChannelService _channels;
    private readonly SandboxService _sandbox;

    // один запрос к модели одновременно на чат (чтобы контекст не путался)
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _chatLocks = new();
    // уже ответили "доступ запрещён" этим чатам (чтобы не спамить)
    private readonly ConcurrentDictionary<long, byte> _deniedChats = new();
    // chatId -> sessionId, который ждёт нового названия от пользователя
    private readonly ConcurrentDictionary<long, long> _pendingRename = new();
    // chatId -> ждём текст своей системной роли
    private readonly ConcurrentDictionary<long, byte> _pendingPrompt = new();
    // chatId -> ждём текст рекламы
    private readonly ConcurrentDictionary<long, byte> _pendingAd = new();
    // chatId -> ввод для настроек канала (prompt/topic/caption/editor)
    private readonly ConcurrentDictionary<long, (string Kind, string? Arg)> _pendingChannelInput = new();
    // chatId -> ввод для админки (price/desc/add model)
    private readonly ConcurrentDictionary<long, (string Kind, string? Arg)> _pendingAdminInput = new();
    // chatId -> ввод для бетa-песочницы: id проекта и действие (create/edit)
    private readonly ConcurrentDictionary<long, (long ProjectId, string Kind)> _pendingCode = new();

    private long _botId;
    private string _botUsername = "";
    private volatile bool _modelVision = true;

    // Telegram Bot API не даёт ботам скачивать файлы больше 20 МБ.
    private const long TelegramGetFileLimit = 19_500_000;

    public UpdateRouter(ITelegramBotClient bot, LlamaClient llama, ChatStore store,
                        MediaService media, ModelCatalog catalog, AdminService admin,
                        ChannelService channels, SandboxService sandbox, AppSettings settings)
    {
        _bot = bot;
        _llama = llama;
        _store = store;
        _media = media;
        _catalog = catalog;
        _admin = admin;
        _channels = channels;
        _sandbox = sandbox;
        _settings = settings;
    }

    public void SetBotIdentity(long id, string? username)
    {
        _botId = id;
        _botUsername = (username ?? "").TrimStart('@');
    }

    /// <summary>Уточнить у сервера, поддерживает ли загруженная модель картинки.</summary>
    public void SetModelVision(bool vision) => _modelVision = vision;

    private bool ImagesSupported => _settings.ModelSupport.Images && _modelVision;

    private bool IsAdmin(long userId) =>
        _settings.Admin.Ids.Length > 0
            ? _settings.Admin.Ids.Contains(userId)
            : _settings.Bot.Whitelist.FirstOrDefault() == userId;

    /// <summary>Владелец/админ или ID из Bot.Whitelist в конфиге.</summary>
    private bool IsConfigWhitelisted(long userId) =>
        _settings.Bot.Whitelist.Contains(userId) || IsAdmin(userId);

    /// <summary>Свой человек: белый список из конфига или купленный за звёзды.</summary>
    private async Task<bool> IsWhitelistedAsync(long userId, CancellationToken ct) =>
        IsConfigWhitelisted(userId) || await _store.IsPurchasedWhitelistedAsync(userId, ct);

    private InlineKeyboardMarkup Menu(long userId) =>
        BotMenu.MainMenu(IsAdmin(userId), _catalog.Enabled, _settings.Channel.Enabled,
            _settings.Sandbox.Enabled);

    private static bool IsGroup(Chat chat) =>
        chat.Type is ChatType.Group or ChatType.Supergroup;

    /// <summary>Админ или отдельная роль редактора канала.</summary>
    private async Task<bool> CanManageChannelsAsync(long userId, CancellationToken ct)
    {
        if (!_settings.Channel.Enabled) return false;
        if (IsAdmin(userId)) return true;
        if (!await _store.IsChannelEditorAsync(userId, ct)) return false;
        if (_settings.Channel.RequireSubscription && !await HasAccessAsync(userId, ct)) return false;
        return true;
    }

    // ─────────────────────────── доступ ───────────────────────────

    private async Task<bool> HasAccessAsync(long userId, CancellationToken ct)
    {
        if (await IsWhitelistedAsync(userId, ct)) return true;
        if (!_settings.Access.IsPaid) return false;

        var profile = await _store.GetProfileAsync(userId, ct);
        return profile is not null &&
               (profile.Lifetime || (profile.AccessUntil is { } until && until > DateTime.UtcNow));
    }

    private async Task DenyAsync(long chatId, CancellationToken ct)
    {
        if (!_settings.Access.IsPaid)
        {
            if (!_settings.Bot.DenyReplyEnabled) return;
            if (!_deniedChats.TryAdd(chatId, 0)) return;
            await _bot.SendMessage(chatId,
                "🚫 <b>Доступ запрещён</b>\n\nЭтот бот закрыт: твоего Telegram ID нет в белом списке.",
                parseMode: ParseMode.Html, cancellationToken: ct);
            return;
        }

        await _bot.SendMessage(chatId,
            "🔒 <b>Нужен доступ</b>\n\nЭтот бот работает по подписке. Оформи доступ звёздами Telegram.",
            parseMode: ParseMode.Html,
            replyMarkup: BotMenu.AccessMenu(_settings.Access, showBack: false),
            cancellationToken: ct);
    }

    // ─────────────────────────── диспетчер ───────────────────────────

    public async Task HandleUpdateAsync(Update update, CancellationToken ct)
    {
        switch (update.Type)
        {
            case UpdateType.CallbackQuery when update.CallbackQuery is { } cq:
                await HandleCallbackAsync(cq, ct);
                break;
            case UpdateType.Message when update.Message is { } msg:
                await HandleMessageAsync(msg, ct);
                break;
            case UpdateType.PreCheckoutQuery when update.PreCheckoutQuery is { } pcq:
                await HandlePreCheckoutAsync(pcq, ct);
                break;
            case UpdateType.MyChatMember when update.MyChatMember is { } mcm:
                await HandleMyChatMemberAsync(mcm, ct);
                break;
        }
    }

    private async Task HandleMessageAsync(Message msg, CancellationToken ct)
    {
        if (msg.From is null) return;
        var chatId = msg.Chat.Id;
        var userId = msg.From.Id;

        if (msg.SuccessfulPayment is { } payment)
        {
            await HandlePaymentAsync(msg, payment, ct);
            return;
        }

        if (IsGroup(msg.Chat))
        {
            await HandleGroupMessageAsync(msg, ct);
            return;
        }
        if (msg.Chat.Type != ChatType.Private) return;

        var chatTitle = msg.From.FirstName is { Length: > 0 } fn
            ? (msg.From.Username is { Length: > 0 } un ? $"{fn} (@{un})" : fn)
            : "личный чат";
        await _store.RememberChatAsync(chatId, "private", chatTitle, userId, ct);

        var text = (msg.Text ?? msg.Caption ?? "").Trim();

        if (text.StartsWith('/'))
        {
            await HandleCommandAsync(chatId, userId, text, ct);
            return;
        }

        if (!await HasAccessAsync(userId, ct))
        {
            await DenyAsync(chatId, ct);
            return;
        }
        _deniedChats.TryRemove(chatId, out _);

        // режим "ожидается новое название чата"
        if (_pendingRename.TryRemove(chatId, out var renameId))
        {
            var title = text.Length > 40 ? text[..40] : text;
            var session = await _store.LoadSessionAsync(renameId, ct);
            if (session is not null && !string.IsNullOrEmpty(title))
            {
                session.Title = title;
                await _store.SaveSessionAsync(renameId, session, ct);
                await _bot.SendMessage(chatId, $"✏️ Чат переименован в «{title}»",
                    replyMarkup: Menu(userId), cancellationToken: ct);
            }
            else
            {
                await _bot.SendMessage(chatId, "⚠️ Чат не найден.", cancellationToken: ct);
            }
            return;
        }

        // режим "ожидается текст своей роли"
        if (_pendingPrompt.TryRemove(chatId, out _))
        {
            var prompt = text.Length > 2000 ? text[..2000] : text;
            await _store.SetUserPromptAsync(chatId, prompt, ct);
            await _bot.SendMessage(chatId, "🎭 Системная роль сохранена.",
                replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }

        // режим "ожидается текст рекламы"
        if (_pendingAd.TryRemove(chatId, out _))
        {
            if (!IsAdmin(userId)) return;
            await BroadcastAdAsync(chatId, text, ct);
            return;
        }

        // режим "ожидается ввод для канала" (роль, тема, подпись, редактор)
        if (_pendingChannelInput.TryRemove(chatId, out var channelInput))
        {
            await HandleChannelInputAsync(chatId, userId, channelInput.Kind, text, ct);
            return;
        }

        // режим "ожидается ввод для админки" (цена, ручная модель)
        if (_pendingAdminInput.TryRemove(chatId, out var adminInput))
        {
            await HandleAdminInputAsync(chatId, userId, adminInput.Kind, adminInput.Arg, text, ct);
            return;
        }

        // режим "ожидается описание задачи для песочницы"
        if (_pendingCode.TryRemove(chatId, out var codeInput))
        {
            await HandleCodeInputAsync(chatId, userId, codeInput.ProjectId, codeInput.Kind, text, ct);
            return;
        }

        // архив с проектом (бета): распаковать в песочницу
        if (_settings.Sandbox.Enabled && msg.Document is { } archiveDoc
            && SandboxService.IsArchive(archiveDoc.FileName))
        {
            if (!await CanUseSandboxAsync(userId, ct))
            {
                await _bot.SendMessage(chatId, "🚫 Песочница кода доступна только по доступу к боту.",
                    cancellationToken: ct);
                return;
            }
            await ImportArchiveAsync(chatId, archiveDoc, ct);
            return;
        }

        // фото/GIF/видео с подписью #мем — в коллекцию мемов канала
        var memeMedia = msg.Photo is { Length: > 0 } || msg.Animation is not null
                        || msg.Video is not null || msg.Document is not null;
        if (_settings.Channel.Enabled && HasMemeTag(text) && memeMedia)
        {
            if (await CanManageChannelsAsync(userId, ct))
            {
                await SaveMemeAsync(msg, text, userId, ct);
                return;
            }
            await _bot.SendMessage(chatId, "🚫 Добавлять мемы может только редактор канала.",
                cancellationToken: ct);
            return;
        }

        // есть ли медиа и поддерживается ли оно моделью
        var hasMedia = msg.Photo is { Length: > 0 } || msg.Video is not null || msg.VideoNote is not null
                    || msg.Voice is not null || msg.Sticker is not null || msg.Animation is not null;
        if (hasMedia && string.IsNullOrEmpty(text) && !await IsMediaTypeSupportedAsync(msg, ct)) return;

        await ProcessToModelAsync(chatId, userId, msg, ct);
    }

    private async Task HandleCommandAsync(long chatId, long userId, string text, CancellationToken ct)
    {
        var cmd = text.Split(' ', 2)[0].ToLowerInvariant().Split('@')[0];
        switch (cmd)
        {
            case "/start":
                _pendingAd.TryRemove(chatId, out _);
                _pendingPrompt.TryRemove(chatId, out _);
                _pendingChannelInput.TryRemove(chatId, out _);
                _pendingAdminInput.TryRemove(chatId, out _);
                _pendingCode.TryRemove(chatId, out _);
                await SendWelcomeAsync(chatId, userId, ct);
                return;
            case "/help":
                if (!await HasAccessAsync(userId, ct))
                {
                    await DenyAsync(chatId, ct);
                    return;
                }
                await _bot.SendMessage(chatId, BotMenu.HelpText(), parseMode: ParseMode.Html,
                    replyMarkup: Menu(userId), cancellationToken: ct);
                return;
            case "/buy":
                if (!_settings.Access.ShowMenu)
                {
                    await _bot.SendMessage(chatId, "🎟 Продажа доступа сейчас отключена.",
                        replyMarkup: Menu(userId), cancellationToken: ct);
                    return;
                }
                await ShowAccessAsync(chatId, userId, ct);
                return;
            case "/channel":
                await ShowChannelsAsync(chatId, userId, ct);
                return;
            case "/code":
                await ShowCodeAsync(chatId, userId, ct);
                return;
            case "/admin":
                if (!IsAdmin(userId))
                {
                    await _bot.SendMessage(chatId, "🚫 Только для администратора.", cancellationToken: ct);
                    return;
                }
                await ShowAdminAsync(chatId, ct);
                return;
        }

        if (!await HasAccessAsync(userId, ct))
        {
            await DenyAsync(chatId, ct);
            return;
        }
        _deniedChats.TryRemove(chatId, out _);

        switch (cmd)
        {
            case "/new":
                await CreateNewChatAsync(chatId, userId, ct);
                return;
            case "/chats":
                await ShowChatsAsync(chatId, userId, ct);
                return;
            case "/model":
                await SendModelInfoAsync(chatId, userId, ct);
                return;
            case "/models":
                await ShowModelsAsync(chatId, userId, ct);
                return;
            case "/role":
                await ShowPromptsAsync(chatId, userId, ct);
                return;
            case "/settings":
                await ShowSettingsAsync(chatId, userId, false, ct);
                return;
            default:
                await _bot.SendMessage(chatId, "🤔 Неизвестная команда. Попробуй /start",
                    replyMarkup: Menu(userId), cancellationToken: ct);
                return;
        }
    }

    // ─────────────────────────── приветствие ───────────────────────────

    private async Task SendWelcomeAsync(long chatId, long userId, CancellationToken ct)
    {
        var hasAccess = await HasAccessAsync(userId, ct);
        var channelEditor = await CanManageChannelsAsync(userId, ct);

        // не из белого списка и доступ не продаётся — меню не показываем вообще
        if (!hasAccess && !_settings.Access.IsPaid && !channelEditor)
        {
            if (_settings.Bot.DenyReplyEnabled)
                await _bot.SendMessage(chatId,
                    "🚫 <b>Доступ запрещён</b>\n\nЭтот бот закрыт: твоего Telegram ID нет в белом списке.",
                    parseMode: ParseMode.Html, cancellationToken: ct);
            return;
        }

        // редактор канала без общего доступа: показываем только управление каналом
        if (!hasAccess && channelEditor)
        {
            await _bot.SendMessage(chatId,
                "📣 <b>Редактор канала</b>\n\nУ тебя есть отдельная роль для управления каналом.\n" +
                "Нажми кнопку ниже — там каналы, автопост, мемы и настройки.",
                parseMode: ParseMode.Html,
                replyMarkup: new InlineKeyboardMarkup(
                    [[InlineKeyboardButton.WithCallbackData("📣 Канал", "menu:channels")]]),
                cancellationToken: ct);
            return;
        }

        var defaultText =
            "👋 <b>Привет!</b>\n\n" +
            "Я — бот с нейросетью на OpenAI-совместимом API. Пиши сообщения, кидай фото, видео, " +
            "голосовые и стикеры.\n\n" +
            "Можно вести несколько независимых чатов — переключайся в «💬 Мои чаты».\n" +
            "В «⚙️ Настройки» можно сменить роль и модель.\n\n" +
            "Ниже меню 👇";

        var text = string.IsNullOrWhiteSpace(_settings.Welcome.Text)
            ? defaultText
            : _settings.Welcome.Text;

        if (_settings.Access.IsPaid && !hasAccess)
            text += "\n\n🔒 Доступ к боту — по подписке. Оформить можно кнопкой ниже.";

        var markup = !hasAccess && _settings.Access.IsPaid
            ? BotMenu.AccessMenu(_settings.Access, showBack: false)
            : Menu(userId);

        if (await TrySendWelcomePhotoAsync(chatId, text, markup, ct)) return;

        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: markup, cancellationToken: ct);
    }

    private async Task<bool> TrySendWelcomePhotoAsync(long chatId, string text,
        InlineKeyboardMarkup markup, CancellationToken ct)
    {
        Stream? stream = null;
        try
        {
            var path = _settings.Welcome.PhotoPath;
            if (!string.IsNullOrWhiteSpace(path))
            {
                var full = Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);
                if (System.IO.File.Exists(full)) stream = System.IO.File.OpenRead(full);
                else Console.WriteLine($"⚠️ Welcome.PhotoPath не найден: {full}");
            }

            if (stream is null && !string.IsNullOrWhiteSpace(_settings.Welcome.PhotoUrl)
                && Uri.TryCreate(_settings.Welcome.PhotoUrl, UriKind.Absolute, out var uri))
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
                var bytes = await http.GetByteArrayAsync(uri, ct);
                stream = new MemoryStream(bytes);
            }

            if (stream is null) return false;

            var caption = text.Length > 1000 ? text[..1000] + "…" : text;
            await _bot.SendPhoto(chatId, InputFile.FromStream(stream, "welcome.jpg"),
                caption: caption, parseMode: ParseMode.Html,
                replyMarkup: markup, cancellationToken: ct);

            if (caption != text)
                await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
                    replyMarkup: markup, cancellationToken: ct);
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"⚠️ Приветственное фото не отправлено: {ex.Message}");
            return false;
        }
        finally
        {
            stream?.Dispose();
        }
    }

    // ─────────────────────────── группы ───────────────────────────

    private async Task HandleGroupMessageAsync(Message msg, CancellationToken ct)
    {
        if (!_settings.Groups.Enabled) return;
        if (msg.From is null) return;

        var chatId = msg.Chat.Id;
        var userId = msg.From.Id;
        var text = (msg.Text ?? msg.Caption ?? "").Trim();

        await _store.RememberChatAsync(chatId,
            msg.Chat.Type == ChatType.Supergroup ? "supergroup" : "group",
            msg.Chat.Title ?? "группа", userId, ct);

        if (text.StartsWith('/'))
        {
            await HandleGroupCommandAsync(chatId, userId, text, ct);
            return;
        }

        if (_settings.Groups.RequireMention &&
            !MentionParser.IsMentioned(msg, _botId, _botUsername)) return;

        if (_settings.Groups.OnlyAllowedCanAsk && !await HasAccessAsync(userId, ct))
        {
            if (_settings.Bot.DenyReplyEnabled)
                await _bot.SendMessage(chatId,
                    _settings.Access.IsPaid
                        ? "🔒 Задавать вопросы может только тот, у кого есть доступ к боту. Напиши мне в личку, чтобы оформить."
                        : "🚫 У тебя нет доступа к этому боту.",
                    cancellationToken: ct);
            return;
        }

        // убираем из текста само упоминание: «@бот, что такое ...» → «что такое ...»
        var cleanText = MentionParser.Strip(msg, _botId, _botUsername);

        // после упоминания осталась команда — обрабатываем как команду
        if (cleanText.StartsWith('/'))
        {
            await HandleGroupCommandAsync(chatId, userId, cleanText, ct);
            return;
        }

        // упомянули без текста
        if (string.IsNullOrWhiteSpace(cleanText))
        {
            // к упоминанию приложили фото/GIF/стикер/видео — читаем вложение
            if (HasMediaContent(msg))
            {
                if (!await IsMediaTypeSupportedAsync(msg, ct)) return;
                await ProcessToModelAsync(chatId, chatId, msg, ct, textOverride: "", askerId: userId);
                return;
            }

            var replied = QuotedContent(msg);
            if (replied is not null && replied.From?.Id != _botId && HasReadableContent(replied))
            {
                // отметили под чужим сообщением — бот читает именно его (в том числе фото/стикер)
                await ProcessToModelAsync(chatId, chatId, replied, ct, askerId: userId);
                return;
            }

            // просто упоминание — показываем меню
            await _bot.SendMessage(chatId,
                "👋 Я здесь. Напиши вопрос после упоминания — отвечу. " +
                "Или отметь меня ответом на сообщение — прочитаю его.",
                replyMarkup: BotMenu.MainMenu(false, _catalog.Enabled), cancellationToken: ct);
            return;
        }

        var hasMedia = HasMediaContent(msg);
        if (hasMedia && !await IsMediaTypeSupportedAsync(msg, ct)) return;

        await ProcessToModelAsync(chatId, chatId, msg, ct, textOverride: cleanText, askerId: userId);
    }

    private static bool HasMediaContent(Message msg) =>
        msg.Photo is { Length: > 0 } || msg.Sticker is not null || msg.Animation is not null
        || msg.Video is not null || msg.VideoNote is not null || msg.Voice is not null
        || IsVideoDocument(msg.Document);

    /// <summary>
    /// Сообщение, на которое ответили (или которое процитировали).
    /// Учитывает reply_to_message, частичную цитату и external_reply из другого чата.
    /// </summary>
    private static Message? QuotedContent(Message msg)
    {
        if (msg.ReplyToMessage is { } replied) return replied;

        if (!string.IsNullOrWhiteSpace(msg.Quote?.Text))
            return new Message { Text = msg.Quote.Text };

        if (msg.ExternalReply is { } ext)
        {
            var fake = new Message
            {
                Photo = ext.Photo,
                Sticker = ext.Sticker,
                Animation = ext.Animation,
                Video = ext.Video,
                VideoNote = ext.VideoNote,
                Voice = ext.Voice,
                Document = ext.Document,
                Audio = ext.Audio,
            };
            if (HasReadableContent(fake)) return fake;
        }
        return null;
    }

    private static bool IsVideoDocument(Telegram.Bot.Types.Document? document) =>
        document?.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>Есть ли в сообщении что читать модели (текст, подпись, медиа).</summary>
    private static bool HasReadableContent(Message msg) =>
        !string.IsNullOrWhiteSpace(msg.Text) || !string.IsNullOrWhiteSpace(msg.Caption)
        || HasMediaContent(msg);


    private async Task HandleGroupCommandAsync(long chatId, long userId, string text, CancellationToken ct)
    {
        var cmd = text.Split(' ', 2)[0].ToLowerInvariant().Split('@')[0];

        // меню и справку не показываем тем, у кого нет доступа
        if (cmd is "/start" or "/help" && !await HasAccessAsync(userId, ct))
        {
            await _bot.SendMessage(chatId, _settings.Access.IsPaid
                ? "🔒 Доступ к боту оформляется в личке со мной: напиши /buy."
                : "🚫 У тебя нет доступа к этому боту.", cancellationToken: ct);
            return;
        }

        switch (cmd)
        {
            case "/start":
                await _bot.SendMessage(chatId,
                    "👋 Я здесь. Чтобы я ответил, упомяни меня через @" + _botUsername +
                    " или ответь на моё сообщение.\nСлучайные реплики включаются в «⚙️ Настройки».",
                    replyMarkup: BotMenu.MainMenu(false, _catalog.Enabled), cancellationToken: ct);
                return;
            case "/help":
                await _bot.SendMessage(chatId, BotMenu.HelpText(), parseMode: ParseMode.Html,
                    replyMarkup: BotMenu.MainMenu(false, _catalog.Enabled), cancellationToken: ct);
                return;
            case "/buy":
                await _bot.SendMessage(chatId,
                    _settings.Access.ShowMenu
                        ? "⭐ Оформить доступ можно в личке со мной: открой диалог и напиши /buy."
                        : "🎟 Продажа доступа сейчас отключена.",
                    cancellationToken: ct);
                return;
            case "/channel":
                if (!await CanManageChannelsAsync(userId, ct))
                {
                    await _bot.SendMessage(chatId, "🚫 У тебя нет роли редактора канала.", cancellationToken: ct);
                    return;
                }
                await _bot.SendMessage(chatId,
                    "📣 Управление каналом — в личке со мной: напиши /channel.", cancellationToken: ct);
                return;
            case "/code":
                await _bot.SendMessage(chatId,
                    "🧑‍💻 Проекты и песочница — в личке со мной: напиши /code.", cancellationToken: ct);
                return;
            case "/admin":
                if (!IsAdmin(userId))
                {
                    await _bot.SendMessage(chatId, "🚫 Только для администратора.", cancellationToken: ct);
                    return;
                }
                await ShowAdminAsync(chatId, ct);
                return;
        }

        if (!await HasAccessAsync(userId, ct))
        {
            await _bot.SendMessage(chatId, "🚫 У тебя нет доступа к этому боту.", cancellationToken: ct);
            return;
        }

        switch (cmd)
        {
            case "/model":
                await SendModelInfoAsync(chatId, chatId, ct);
                return;
            case "/models":
                await ShowModelsAsync(chatId, chatId, ct);
                return;
            case "/role":
                await ShowPromptsAsync(chatId, chatId, ct);
                return;
            case "/settings":
                await ShowSettingsAsync(chatId, chatId, true, ct);
                return;
            default:
                await _bot.SendMessage(chatId, "🤔 Неизвестная команда. Попробуй /start",
                    cancellationToken: ct);
                return;
        }
    }

    private async Task HandleMyChatMemberAsync(ChatMemberUpdated mcm, CancellationToken ct)
    {
        if (mcm.Chat.Type == ChatType.Channel)
        {
            await HandleChannelMembershipAsync(mcm, ct);
            return;
        }

        if (mcm.Chat.Type is not (ChatType.Group or ChatType.Supergroup)) return;

        var added = mcm.NewChatMember.Status is ChatMemberStatus.Member or ChatMemberStatus.Administrator;
        var wasMember = mcm.OldChatMember.Status is ChatMemberStatus.Member or ChatMemberStatus.Administrator;
        if (!added || wasMember) return;

        var adder = mcm.From.Id;
        if (_settings.Groups.RequireAllowedInviter && !await HasAccessAsync(adder, ct))
        {
            try
            {
                await _bot.SendMessage(mcm.Chat.Id,
                    $"🚫 Меня добавил пользователь без доступа к боту.\n" +
                    "Я не работаю в этой группе. Пусть меня добавит владелец с доступом " +
                    "или сначала выдаст доступ этому пользователю.",
                    cancellationToken: ct);
                await _bot.LeaveChat(mcm.Chat.Id, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Группа: не удалось отказаться от чата {mcm.Chat.Id}: {ex.Message}");
            }
            return;
        }

        await _store.RememberChatAsync(mcm.Chat.Id,
            mcm.Chat.Type == ChatType.Supergroup ? "supergroup" : "group",
            mcm.Chat.Title ?? "группа", adder, ct);

        await _bot.SendMessage(mcm.Chat.Id,
            $"👋 Привет! Чтобы я ответил, упомяни меня через @{_botUsername} " +
            "или ответь на моё сообщение.\n" +
            "Случайные реплики можно включить в «⚙️ Настройки».",
            cancellationToken: ct);
    }

    private async Task HandleChannelMembershipAsync(ChatMemberUpdated mcm, CancellationToken ct)
    {
        var chatId = mcm.Chat.Id;
        var title = mcm.Chat.Title ?? "канал";
        var adder = mcm.From.Id;

        var isAdminNow = mcm.NewChatMember.Status is ChatMemberStatus.Administrator;
        var wasAdmin = mcm.OldChatMember.Status is ChatMemberStatus.Administrator;

        if (mcm.NewChatMember.Status is ChatMemberStatus.Left or ChatMemberStatus.Kicked)
        {
            await _store.DeleteChannelAsync(chatId, ct);
            Console.WriteLine($"📣 Бот удалён из канала {chatId}");
            return;
        }

        if (!isAdminNow || wasAdmin) return;

        // отдельная роль: добавить бота в канал может админ или редактор канала
        if (!await CanManageChannelsAsync(adder, ct))
        {
            try
            {
                await _bot.SendMessage(chatId,
                    "🚫 Меня добавил пользователь без роли редактора канала. " +
                    "Публикации не включены — меня нужно добавить с правами администратора через владельца бота.",
                    cancellationToken: ct);
                await _bot.LeaveChat(chatId, cancellationToken: ct);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"📣 канал {chatId}: отказ не удался: {ex.Message}");
            }
            return;
        }

        await _store.UpsertChannelAsync(chatId, title, adder, ct);
        var channel = await _store.GetChannelAsync(chatId, ct);
        if (channel is not null && _settings.Channel.AutoPost && !channel.AutoPost)
            await _store.SetChannelOptionsAsync(chatId, autoPost: true, memes: null, texts: null, ct);

        try
        {
            await _bot.SendMessage(chatId,
                "✅ Канал подключён.\n\n" +
                "Я умею публиковать сюда тексты и мемы. Настроить автопост и коллекцию мемов " +
                "можно в личке со мной — команда /channel.",
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"📣 канал {chatId}: приветствие не отправлено: {ex.Message}");
        }

        try
        {
            var mention = mcm.Chat.Username is { Length: > 0 } un ? $"@{un}" : title;
            await _bot.SendMessage(adder,
                $"📣 Канал <b>{Html(mention)}</b> подключён.\n" +
                "Открой /channel, чтобы настроить автопост, роль и мемы.",
                parseMode: ParseMode.Html, cancellationToken: ct);
        }
        catch
        {
            // пользователь ещё не открывал личку с ботом — не страшно
        }
    }

    // ─────────────────────────── callback-кнопки ───────────────────────────

    private async Task HandleCallbackAsync(CallbackQuery cq, CancellationToken ct)
    {
        if (cq.Message is null) return;
        var chatId = cq.Message.Chat.Id;
        var userId = cq.From.Id;
        var group = IsGroup(cq.Message.Chat);
        var ownerId = group ? chatId : userId;
        var data = cq.Data ?? "";

        // оплата доступна и без активного доступа
        if (data.StartsWith("buy:", StringComparison.Ordinal))
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await HandleBuyAsync(chatId, userId, data[4..], ct);
            return;
        }

        // канал — отдельная роль, общий доступ к боту не нужен
        if (data == "menu:channels" || data.StartsWith("ch:", StringComparison.Ordinal))
        {
            await HandleChannelCallbackAsync(cq, chatId, userId, group, data, ct);
            return;
        }

        if (!await HasAccessAsync(userId, ct))
        {
            await _bot.AnswerCallbackQuery(cq.Id, "🔒 Нужен доступ", showAlert: true, cancellationToken: ct);
            return;
        }
        _deniedChats.TryRemove(chatId, out _);

        if (data.StartsWith("sess:", StringComparison.Ordinal))
        {
            await HandleSessionCallbackAsync(cq, chatId, userId, data, ct);
            return;
        }

        if (data.StartsWith("model:", StringComparison.Ordinal))
        {
            await SelectModelAsync(chatId, ownerId, userId, data[6..], cq, ct);
            return;
        }

        if (data.StartsWith("prompt:", StringComparison.Ordinal))
        {
            await HandlePromptCallbackAsync(chatId, ownerId, data[7..], cq, ct);
            return;
        }

        if (data.StartsWith("admin:", StringComparison.Ordinal))
        {
            if (!IsAdmin(userId))
            {
                await _bot.AnswerCallbackQuery(cq.Id, "🚫 Только для администратора",
                    showAlert: true, cancellationToken: ct);
                return;
            }
            await HandleAdminCallbackAsync(cq, chatId, userId, data, ct);
            return;
        }

        if (data.StartsWith("sm:", StringComparison.Ordinal))
        {
            if (!IsAdmin(userId))
            {
                await _bot.AnswerCallbackQuery(cq.Id, "🚫 Только для администратора",
                    showAlert: true, cancellationToken: ct);
                return;
            }
            await HandleServerModelsCallbackAsync(cq, chatId, data, ct);
            return;
        }

        if (data.StartsWith("code:", StringComparison.Ordinal) || data == "menu:code")
        {
            await HandleCodeCallbackAsync(cq, chatId, userId, group, data, ct);
            return;
        }

        switch (data)
        {
            case "menu:new":
                if (group)
                {
                    await _bot.AnswerCallbackQuery(cq.Id, "Новый чат — только в личке",
                        showAlert: true, cancellationToken: ct);
                    return;
                }
                await _bot.AnswerCallbackQuery(cq.Id, "Создан новый чат", cancellationToken: ct);
                await CreateNewChatAsync(chatId, userId, ct);
                break;

            case "menu:chats":
                if (group)
                {
                    await _bot.AnswerCallbackQuery(cq.Id, "Список чатов — только в личке",
                        showAlert: true, cancellationToken: ct);
                    return;
                }
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ShowChatsAsync(chatId, userId, ct);
                break;

            case "menu:models":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ShowModelsAsync(chatId, ownerId, ct);
                break;

            case "menu:prompt":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ShowPromptsAsync(chatId, ownerId, ct);
                break;

            case "menu:settings":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ShowSettingsAsync(chatId, ownerId, group, ct);
                break;

            case "menu:access":
                if (!_settings.Access.ShowMenu)
                {
                    await _bot.AnswerCallbackQuery(cq.Id, "🎟 Продажа доступа отключена",
                        showAlert: true, cancellationToken: ct);
                    return;
                }
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ShowAccessAsync(chatId, userId, ct);
                break;

            case "menu:model":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await SendModelInfoAsync(chatId, ownerId, ct);
                break;

            case "menu:help":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await _bot.SendMessage(chatId, BotMenu.HelpText(), parseMode: ParseMode.Html,
                    replyMarkup: Menu(userId), cancellationToken: ct);
                break;

            case "menu:refresh":
                await _bot.AnswerCallbackQuery(cq.Id, "Меню обновлено", cancellationToken: ct);
                await _bot.EditMessageReplyMarkup(chatId, cq.Message.MessageId,
                    replyMarkup: Menu(userId), cancellationToken: ct);
                break;

            case "menu:admin":
                if (!IsAdmin(userId))
                {
                    await _bot.AnswerCallbackQuery(cq.Id, "🚫 Только для администратора",
                        showAlert: true, cancellationToken: ct);
                    return;
                }
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ShowAdminAsync(chatId, ct);
                break;

            case "random:toggle":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ToggleRandomAsync(chatId, userId, group, cq, ct);
                break;
        }
    }

    private async Task HandleSessionCallbackAsync(CallbackQuery cq, long chatId, long userId,
        string data, CancellationToken ct)
    {
        var parts = data.Split(':');
        if (parts.Length != 3 || !long.TryParse(parts[2], out var sid)) return;

        switch (parts[1])
        {
            case "sel":
                await _store.SetActiveSessionAsync(userId, sid, ct);
                await _bot.AnswerCallbackQuery(cq.Id, "Чат переключён", cancellationToken: ct);
                await ShowChatPanelAsync(chatId, sid, userId, ct);
                return;
            case "ren":
                _pendingRename[chatId] = sid;
                await _bot.AnswerCallbackQuery(cq.Id,
                    "Отправь следующим сообщением новое название чата",
                    showAlert: true, cancellationToken: ct);
                return;
            case "del":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await _bot.EditMessageText(chatId, cq.Message!.MessageId,
                    "🗑 Удалить этот чат без возможности восстановления?",
                    replyMarkup: BotMenu.DeleteConfirm(sid), cancellationToken: ct);
                return;
            case "delok":
                await _store.DeleteSessionAsync(userId, sid, ct);
                await _bot.AnswerCallbackQuery(cq.Id, "Чат удалён", cancellationToken: ct);
                await ShowChatsAsync(chatId, userId, ct);
                return;
        }
    }

    // ─────────────────────────── чаты-сессии ───────────────────────────

    private async Task CreateNewChatAsync(long chatId, long userId, CancellationToken ct)
    {
        await _store.CreateSessionAsync(userId, "Новый чат", setActive: true, ct);
        await _bot.SendMessage(chatId,
            "🧹 Создан новый чат. Предыдущие чаты сохранены — переключайся в «💬 Мои чаты».",
            replyMarkup: Menu(userId), cancellationToken: ct);
    }

    private async Task ShowChatsAsync(long chatId, long userId, CancellationToken ct)
    {
        var sessions = await _store.ListSessionsAsync(userId, ct);
        var activeId = sessions.Count > 0 ? await _store.GetOrCreateActiveSessionAsync(userId, ct) : 0;
        await _bot.SendMessage(chatId,
            "💬 <b>Твои чаты</b>\n\nНажми на чат, чтобы переключиться или управлять им:",
            parseMode: ParseMode.Html,
            replyMarkup: BotMenu.ChatsList(sessions, activeId),
            cancellationToken: ct);
    }

    private async Task ShowChatPanelAsync(long chatId, long sessionId, long userId, CancellationToken ct)
    {
        var sessions = await _store.ListSessionsAsync(userId, ct);
        var info = sessions.FirstOrDefault(s => s.Id == sessionId);
        if (info is null)
        {
            await _bot.SendMessage(chatId, "⚠️ Чат не найден.", cancellationToken: ct);
            return;
        }
        await _bot.SendMessage(chatId,
            $"💬 <b>{Html(info.Title)}</b>\nСообщений в истории: {info.MessageCount}\n\n" +
            "Что сделать с этим чатом?",
            parseMode: ParseMode.Html,
            replyMarkup: new InlineKeyboardMarkup(
            [
                [
                    InlineKeyboardButton.WithCallbackData("✏️ Переименовать", $"sess:ren:{sessionId}"),
                    InlineKeyboardButton.WithCallbackData("🗑 Удалить", $"sess:del:{sessionId}"),
                ],
                [
                    InlineKeyboardButton.WithCallbackData("◀️ К списку чатов", "menu:chats"),
                ],
            ]),
            cancellationToken: ct);
    }

    // ─────────────────────────── модели ───────────────────────────

    private async Task ShowModelsAsync(long chatId, long ownerId, CancellationToken ct)
    {
        if (!_catalog.Enabled)
        {
            await _bot.SendMessage(chatId, "🧠 Выбор моделей выключен в конфиге (Models.Enabled = false).",
                replyMarkup: Menu(ownerId), cancellationToken: ct);
            return;
        }

        var models = await _catalog.GetAsync(ct);
        if (models.Count == 0)
        {
            await _bot.SendMessage(chatId,
                "🤷 Список моделей пуст: сервер не ответил, а в конфиге Models.List ничего нет.",
                replyMarkup: Menu(ownerId), cancellationToken: ct);
            return;
        }

        var profile = await _store.GetProfileAsync(ownerId, ct);
        var current = models.FirstOrDefault(m => m.Key == profile?.Model);
        var text = $"🧠 <b>Модели</b>\n\nСейчас: <b>{Html(current?.Name ?? "по умолчанию")}</b>\n" +
                   "Нажми на модель, чтобы выбрать её для этого диалога.";

        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: BotMenu.ModelsList(models, profile?.Model), cancellationToken: ct);
    }

    private async Task SelectModelAsync(long chatId, long ownerId, long userId, string key,
        CallbackQuery cq, CancellationToken ct)
    {
        if (key == "default")
        {
            await _store.SetUserModelAsync(ownerId, null, ct);
            await _bot.AnswerCallbackQuery(cq.Id, "Будет использоваться модель по умолчанию",
                cancellationToken: ct);
            await ShowModelsAsync(chatId, ownerId, ct);
            return;
        }

        var models = await _catalog.GetAsync(ct);
        var model = models.FirstOrDefault(m => m.Key == key);
        if (model is null)
        {
            await _bot.AnswerCallbackQuery(cq.Id, "Модель больше недоступна", showAlert: true,
                cancellationToken: ct);
            return;
        }

        if (model.PriceStars > 0 && !await IsWhitelistedAsync(userId, ct) &&
            !await _store.HasModelPurchaseAsync(userId, model.Key, ct))
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            if (chatId < 0)
            {
                await _bot.SendMessage(chatId,
                    $"⭐ Модель «{Truncate(model.Name, 40)}» платная — оплатить можно в личном чате со мной.",
                    cancellationToken: ct);
                return;
            }

            var title = Truncate(model.Name, 18);
            await _bot.SendInvoice(chatId, $"Модель «{title}»",
                $"Доступ к модели «{Truncate(model.Name, 60)}» навсегда.",
                $"model:{model.Key}", currency: "XTR",
                prices: [new LabeledPrice($"Модель {Truncate(model.Name, 22)}", model.PriceStars)],
                providerToken: "", cancellationToken: ct);
            return;
        }

        await _store.SetUserModelAsync(ownerId, model.Key, ct);
        var vision = await _llama.SupportsImagesAsync(model.BaseUrl, model.ApiKey, ct);
        if (vision.HasValue) _modelVision = vision.Value;
        await _bot.AnswerCallbackQuery(cq.Id, $"Выбрано: {model.Name}", cancellationToken: ct);
        await ShowModelsAsync(chatId, ownerId, ct);
    }

    // ─────────────────────────── системные роли ───────────────────────────

    private async Task ShowPromptsAsync(long chatId, long ownerId, CancellationToken ct)
    {
        if (!_settings.Prompts.AllowUserChange)
        {
            await _bot.SendMessage(chatId, "🎭 Смена системной роли выключена владельцем бота.",
                replyMarkup: Menu(ownerId), cancellationToken: ct);
            return;
        }

        var profile = await _store.GetProfileAsync(ownerId, ct);
        var current = profile?.Prompt;
        var text = string.IsNullOrWhiteSpace(current)
            ? "🎭 <b>Системная роль</b>\n\nСейчас используется роль по умолчанию."
            : $"🎭 <b>Системная роль</b>\n\nСейчас:\n<i>{Html(Truncate(current, 700))}</i>";
        text += "\n\nВыбери готовую роль, задай свою или сбрось.";

        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: BotMenu.PromptsList(_settings.Prompts.Presets, true), cancellationToken: ct);
    }

    private async Task HandlePromptCallbackAsync(long chatId, long ownerId, string suffix,
        CallbackQuery cq, CancellationToken ct)
    {
        if (!_settings.Prompts.AllowUserChange)
        {
            await _bot.AnswerCallbackQuery(cq.Id, "Смена роли выключена", showAlert: true,
                cancellationToken: ct);
            return;
        }

        if (suffix == "custom")
        {
            _pendingPrompt[chatId] = 1;
            await _bot.AnswerCallbackQuery(cq.Id,
                "Отправь текст системной роли одним сообщением", showAlert: true, cancellationToken: ct);
            return;
        }

        if (suffix == "reset")
        {
            await _store.SetUserPromptAsync(ownerId, null, ct);
            await _bot.AnswerCallbackQuery(cq.Id, "Роль сброшена", cancellationToken: ct);
            await ShowPromptsAsync(chatId, ownerId, ct);
            return;
        }

        if (int.TryParse(suffix, out var idx) && idx >= 0 && idx < _settings.Prompts.Presets.Count)
        {
            var preset = _settings.Prompts.Presets[idx];
            if (string.IsNullOrWhiteSpace(preset.Text))
            {
                await _bot.AnswerCallbackQuery(cq.Id, "У этой роли пустой текст", showAlert: true,
                    cancellationToken: ct);
                return;
            }
            await _store.SetUserPromptAsync(ownerId, preset.Text, ct);
            await _bot.AnswerCallbackQuery(cq.Id, $"Роль: {preset.Name}", cancellationToken: ct);
            await ShowPromptsAsync(chatId, ownerId, ct);
            return;
        }

        await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
    }

    // ─────────────────────────── настройки ───────────────────────────

    private async Task ShowSettingsAsync(long chatId, long ownerId, bool group, CancellationToken ct)
    {
        var profile = await _store.GetProfileAsync(ownerId, ct);
        var model = await _catalog.ResolveAsync(profile?.Model, ct);
        var random = false;
        if (group)
            random = (await _store.GetGroupSettingsAsync(chatId, ct))?.RandomChatter ?? false;

        var text = "⚙️ <b>Настройки</b>\n\n" +
                   $"🧠 Модель: <b>{Html(model?.Name ?? "по умолчанию")}</b>\n" +
                   $"🎭 Роль: {(string.IsNullOrWhiteSpace(profile?.Prompt) ? "по умолчанию" : "своя")}\n" +
                   $"🎟 Доступ: {Html(await AccessStatusTextAsync(ownerId, ct))}\n";
        if (group)
            text += $"🔁 Рандом: {(random ? "включён" : "выключен")}\n";

        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: BotMenu.SettingsMenu(group, random, _settings.Access.ShowMenu),
            cancellationToken: ct);
    }

    private async Task ToggleRandomAsync(long chatId, long userId, bool group, CallbackQuery cq,
        CancellationToken ct)
    {
        if (!group)
        {
            await _bot.SendMessage(chatId,
                "🔁 Рандомные сообщения включаются в группе: добавь меня в чат и нажми «⚙️ Настройки» там.",
                replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }

        if (!_settings.RandomChatter.Enabled)
        {
            await _bot.SendMessage(chatId, "🔁 Рандомные сообщения выключены в конфиге бота.",
                cancellationToken: ct);
            return;
        }

        var current = await _store.GetGroupSettingsAsync(chatId, ct);
        var enable = !(current?.RandomChatter ?? false);
        await _store.SetGroupRandomAsync(chatId, cq.Message?.Chat.Title ?? "группа", enable, userId, ct);
        await _bot.AnswerCallbackQuery(cq.Id, enable ? "Рандом включён" : "Рандом выключен",
            cancellationToken: ct);
        await ShowSettingsAsync(chatId, chatId, true, ct);
    }

    private async Task<string> AccessStatusTextAsync(long userId, CancellationToken ct)
    {
        if (IsConfigWhitelisted(userId)) return "владелец / белый список";
        if (await _store.IsPurchasedWhitelistedAsync(userId, ct)) return "белый список (куплен)";
        if (!_settings.Access.IsPaid) return "свободный";

        var profile = await _store.GetProfileAsync(userId, ct);
        if (profile?.Lifetime == true) return "навсегда";
        if (profile?.AccessUntil is { } until && until > DateTime.UtcNow)
            return $"до {until.ToLocalTime():dd.MM.yyyy HH:mm}";
        return "нет";
    }

    private async Task ShowAccessAsync(long chatId, long userId, CancellationToken ct)
    {
        if (chatId < 0)
        {
            await _bot.SendMessage(chatId,
                "🎟 Доступ оформляется в личном чате со мной: открой диалог и напиши /buy.",
                cancellationToken: ct);
            return;
        }

        if (!_settings.Access.IsPaid && !await HasAccessAsync(userId, ct))
        {
            await DenyAsync(chatId, ct);
            return;
        }

        var status = await AccessStatusTextAsync(userId, ct);
        var sb = new StringBuilder();
        sb.AppendLine("🎟 <b>Доступ</b>");
        sb.AppendLine();
        sb.AppendLine($"Статус: {Html(status)}");

        if (_settings.Access.IsPaid)
        {
            if (_settings.Access.SellsSubscription)
                sb.AppendLine($"⭐ Подписка: {_settings.Access.SubscriptionDays} дн. — {_settings.Access.SubscriptionPrice} звёзд");
            if (_settings.Access.SellsLifetime)
                sb.AppendLine($"⭐ Навсегда: {_settings.Access.LifetimePrice} звёзд");
            if (_settings.Access.SellsWhitelist)
                sb.AppendLine($"⭐ Белый список (навсегда): {_settings.Access.EffectiveWhitelistPrice} звёзд");
            sb.AppendLine();
            sb.AppendLine("Оплата проходит через Telegram Stars. После покупки whitelist " +
                          "пользователь сразу попадает в белый список.");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("Сейчас доступ бесплатный — по белому списку.");
        }

        await _bot.SendMessage(chatId, sb.ToString().TrimEnd(), parseMode: ParseMode.Html,
            replyMarkup: BotMenu.AccessMenu(_settings.Access), cancellationToken: ct);
    }

    // ─────────────────────────── оплата звёздами ───────────────────────────

    private async Task HandleBuyAsync(long chatId, long userId, string kind, CancellationToken ct)
    {
        if (chatId < 0)
        {
            await _bot.SendMessage(chatId,
                "⭐ Оплата — только в личном чате со мной. Открой диалог и напиши /buy.",
                cancellationToken: ct);
            return;
        }

        if (!_settings.Access.IsPaid)
        {
            await _bot.SendMessage(chatId, "Сейчас доступ бесплатный — по белому списку.",
                cancellationToken: ct);
            return;
        }

        if (kind == "sub" && _settings.Access.SellsSubscription)
        {
            var price = _settings.Access.SubscriptionPrice;
            if (price <= 0)
            {
                var until = await _store.GrantSubscriptionAsync(userId, _settings.Access.SubscriptionDays, ct);
                await _bot.SendMessage(chatId,
                    $"✅ Подписка активирована до {until.ToLocalTime():dd.MM.yyyy HH:mm}",
                    replyMarkup: Menu(userId), cancellationToken: ct);
                return;
            }

            await _bot.SendInvoice(chatId, $"Подписка на {_settings.Access.SubscriptionDays} дн.",
                $"Доступ к боту с нейросетью на {_settings.Access.SubscriptionDays} дней.",
                "access:sub", currency: "XTR",
                prices: [new LabeledPrice($"Подписка {_settings.Access.SubscriptionDays} дн.", price)],
                providerToken: "", cancellationToken: ct);
            return;
        }

        if (kind == "life" && _settings.Access.SellsLifetime)
        {
            var price = _settings.Access.LifetimePrice;
            if (price <= 0)
            {
                await _store.GrantLifetimeAsync(userId, ct);
                await _bot.SendMessage(chatId, "✅ Доступ навсегда активирован.",
                    replyMarkup: Menu(userId), cancellationToken: ct);
                return;
            }

            await _bot.SendInvoice(chatId, "Доступ навсегда",
                "Постоянный доступ к боту с нейросетью.",
                "access:life", currency: "XTR",
                prices: [new LabeledPrice("Доступ навсегда", price)],
                providerToken: "", cancellationToken: ct);
            return;
        }

        if (kind == "wl" && _settings.Access.SellsWhitelist)
        {
            var price = _settings.Access.EffectiveWhitelistPrice;
            if (price <= 0)
            {
                await _store.AddPurchasedWhitelistAsync(userId, "free", 0, ct);
                _deniedChats.TryRemove(chatId, out _);
                await _bot.SendMessage(chatId, "✅ Ты в белом списке. Доступ навсегда.",
                    replyMarkup: Menu(userId), cancellationToken: ct);
                return;
            }

            await _bot.SendInvoice(chatId, "Белый список (навсегда)",
                "Попадание в белый список бота: доступ навсегда.",
                "access:wl", currency: "XTR",
                prices: [new LabeledPrice("Белый список", price)],
                providerToken: "", cancellationToken: ct);
            return;
        }

        await _bot.SendMessage(chatId, "Этот способ оплаты выключен.",
            replyMarkup: BotMenu.AccessMenu(_settings.Access), cancellationToken: ct);
    }

    private async Task HandlePreCheckoutAsync(PreCheckoutQuery q, CancellationToken ct)
    {
        var payload = q.InvoicePayload ?? "";
        var valid = payload is "access:sub" or "access:life" or "access:wl" ||
                    payload.StartsWith("model:", StringComparison.Ordinal);

        if ((payload == "access:sub" && !_settings.Access.SellsSubscription) ||
            (payload == "access:life" && !_settings.Access.SellsLifetime) ||
            (payload == "access:wl" && !_settings.Access.SellsWhitelist))
            valid = false;

        if (!valid)
        {
            await _bot.AnswerPreCheckoutQuery(q.Id, "Товар больше недоступен", cancellationToken: ct);
            return;
        }

        await _bot.AnswerPreCheckoutQuery(q.Id, errorMessage: null, cancellationToken: ct);
    }

    private async Task HandlePaymentAsync(Message msg, SuccessfulPayment payment, CancellationToken ct)
    {
        if (msg.From is null) return;
        var userId = msg.From.Id;
        var chatId = msg.Chat.Id;
        var payload = payment.InvoicePayload ?? "";

        if (payload == "access:sub")
        {
            var until = await _store.GrantSubscriptionAsync(userId, _settings.Access.SubscriptionDays, ct);
            await _store.AddPaymentAsync(userId, "access", "subscription", payment.TotalAmount,
                payment.TelegramPaymentChargeId, ct);
            _deniedChats.TryRemove(chatId, out _);
            await _bot.SendMessage(chatId,
                $"✅ Оплата получена! Доступ до <b>{until.ToLocalTime():dd.MM.yyyy HH:mm}</b>.",
                parseMode: ParseMode.Html, replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }

        if (payload == "access:life")
        {
            await _store.GrantLifetimeAsync(userId, ct);
            await _store.AddPaymentAsync(userId, "access", "lifetime", payment.TotalAmount,
                payment.TelegramPaymentChargeId, ct);
            _deniedChats.TryRemove(chatId, out _);
            await _bot.SendMessage(chatId, "✅ Оплата получена! Доступ навсегда активирован.",
                replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }

        if (payload == "access:wl")
        {
            await _store.AddPurchasedWhitelistAsync(userId, "stars", payment.TotalAmount, ct);
            await _store.AddPaymentAsync(userId, "whitelist", "whitelist", payment.TotalAmount,
                payment.TelegramPaymentChargeId, ct);
            _deniedChats.TryRemove(chatId, out _);
            await _bot.SendMessage(chatId,
                "✅ Оплата получена! Ты в белом списке — доступ навсегда.",
                replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }

        if (payload.StartsWith("model:", StringComparison.Ordinal))
        {
            var key = payload[6..];
            var model = await _catalog.ResolveAsync(key, ct);
            await _store.AddModelPurchaseAsync(userId, key, ct);
            await _store.SetUserModelAsync(userId, key, ct);
            await _store.AddPaymentAsync(userId, "model", key, payment.TotalAmount,
                payment.TelegramPaymentChargeId, ct);
            await _bot.SendMessage(chatId,
                $"✅ Модель «{Html(Truncate(model?.Name ?? key, 60))}» оплачена и выбрана.",
                parseMode: ParseMode.Html, replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }

        Console.WriteLine($"💳 неизвестный платёж: {payload}");
    }

    // ─────────────────────────── админка ───────────────────────────

    private async Task ShowAdminAsync(long chatId, CancellationToken ct)
    {
        var stats = await _admin.GetStatsAsync(ct);
        await _bot.SendMessage(chatId, "🛠 <b>Админ-панель</b>\n\n" + stats,
            parseMode: ParseMode.Html, replyMarkup: BotMenu.AdminMenu(), cancellationToken: ct);
    }

    private async Task HandleAdminCallbackAsync(CallbackQuery cq, long chatId, long userId,
        string data, CancellationToken ct)
    {
        if (data == "admin:stats")
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            var stats = await _admin.GetStatsAsync(ct);
            var text = "🛠 <b>Админ-панель</b>\n\n" + stats;
            try
            {
                await _bot.EditMessageText(chatId, cq.Message!.MessageId, text,
                    parseMode: ParseMode.Html, replyMarkup: BotMenu.AdminMenu(), cancellationToken: ct);
            }
            catch (ApiRequestException)
            {
                await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
                    replyMarkup: BotMenu.AdminMenu(), cancellationToken: ct);
            }
            return;
        }

        if (data == "admin:models")
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await ShowServerModelsAsync(chatId, ct);
            return;
        }

        if (data is "admin:power:reboot" or "admin:power:shutdown")
        {
            var reboot = data.EndsWith("reboot", StringComparison.Ordinal);
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await _bot.EditMessageText(chatId, cq.Message!.MessageId,
                reboot
                    ? "♻️ Перезагрузить сервер? Бот и модель будут недоступны, пока машина не поднимется."
                    : "⛔ Выключить сервер? Включить удалённо не получится.",
                replyMarkup: BotMenu.PowerConfirm(reboot), cancellationToken: ct);
            return;
        }

        if (data is "admin:power:ok:reboot" or "admin:power:ok:shutdown")
        {
            var reboot = data.EndsWith("reboot", StringComparison.Ordinal);
            await _bot.AnswerCallbackQuery(cq.Id, reboot ? "Перезагружаю…" : "Выключаю…",
                cancellationToken: ct);
            var (ok, message) = reboot
                ? await _admin.RebootAsync(null, ct)
                : await _admin.ShutdownAsync(ct);
            var text = (ok ? "✅ " : "⚠️ ") + Html(message);
            try
            {
                await _bot.EditMessageText(chatId, cq.Message!.MessageId, text,
                    replyMarkup: BotMenu.AdminMenu(), cancellationToken: ct);
            }
            catch (ApiRequestException)
            {
                await _bot.SendMessage(chatId, text, replyMarkup: BotMenu.AdminMenu(),
                    cancellationToken: ct);
            }
            return;
        }

        if (data == "admin:ad")
        {
            _pendingAd[chatId] = 1;
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await _bot.SendMessage(chatId,
                "📣 Пришли текст объявления — отправлю его во все известные группы.\n" +
                "Форматирование не поддерживается, чтобы ничего не сломать.\n\nОтмена: /start",
                replyMarkup: BotMenu.AdminMenu(), cancellationToken: ct);
            return;
        }

        await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
    }

    private async Task BroadcastAdAsync(long chatId, string text, CancellationToken ct)
    {
        var groups = await _store.ListGroupChatIdsAsync(ct);
        if (groups.Count == 0)
        {
            await _bot.SendMessage(chatId, "📣 Пока нет известных групп.",
                replyMarkup: BotMenu.AdminMenu(), cancellationToken: ct);
            return;
        }

        int sent = 0, failed = 0;
        foreach (var groupId in groups)
        {
            try
            {
                await _bot.SendMessage(groupId, text, cancellationToken: ct);
                sent++;
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"📣 не отправлено в {groupId}: {ex.Message}");
            }
        }

        await _bot.SendMessage(chatId,
            $"📣 Отправлено: {sent} из {groups.Count}" + (failed > 0 ? $", ошибок: {failed}" : ""),
            replyMarkup: BotMenu.AdminMenu(), cancellationToken: ct);
    }

    // ─────────────────────────── канал: настройка ───────────────────────────

    private async Task ShowChannelsAsync(long chatId, long userId, CancellationToken ct)
    {
        if (!_settings.Channel.Enabled)
        {
            await _bot.SendMessage(chatId,
                "📣 Публикации в канал выключены в конфиге (Channel.Enabled = false).",
                replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }
        if (chatId < 0)
        {
            await _bot.SendMessage(chatId,
                "📣 Настройка канала — только в личном чате со мной. Напиши /channel.", cancellationToken: ct);
            return;
        }
        if (!await CanManageChannelsAsync(userId, ct))
        {
            await _bot.SendMessage(chatId,
                "🚫 Управлять каналом может только админ или отдельная роль редактора канала.",
                replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }

        var channels = await _store.ListChannelsAsync(ct);
        var prompt = await _store.GetSettingAsync("channel.prompt", ct);
        if (string.IsNullOrWhiteSpace(prompt)) prompt = _settings.Channel.Prompt;
        var topic = await _store.GetSettingAsync("channel.topic", ct);
        var memeCount = await _store.CountMemesAsync(ct);

        var text = "📣 <b>Канал</b>\n\n";
        if (channels.Count == 0)
        {
            text += "Пока ни одного канала. Добавь меня в канал <b>администратором</b> — " +
                    "я подключусь автоматически.\n";
        }
        else
        {
            text += $"Каналов: <b>{channels.Count}</b>\n" +
                    $"Автопост: {(_settings.Channel.AutoPost ? "вкл" : "выкл")}, " +
                    $"интервал {_settings.Channel.MinMinutes}–{_settings.Channel.MaxMinutes} мин, " +
                    $"до {_settings.Channel.MaxPerDay} постов в день\n" +
                    $"Мемов в коллекции: <b>{memeCount}</b>\n";
        }
        text += $"\n🎭 Роль: <i>{Html(Truncate(prompt!, 180))}</i>\n";
        if (!string.IsNullOrWhiteSpace(topic))
            text += $"💡 Тема: <i>{Html(Truncate(topic, 120))}</i>\n";
        text += "\nВыбери канал, чтобы настроить публикации:";

        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: BotMenu.ChannelsList(channels), cancellationToken: ct);
    }

    private async Task HandleChannelCallbackAsync(CallbackQuery cq, long chatId, long userId,
        bool group, string data, CancellationToken ct)
    {
        if (group)
        {
            await _bot.AnswerCallbackQuery(cq.Id, "📣 Только в личном чате", showAlert: true,
                cancellationToken: ct);
            return;
        }

        if (!await CanManageChannelsAsync(userId, ct))
        {
            await _bot.AnswerCallbackQuery(cq.Id, "🚫 Нет роли редактора канала", showAlert: true,
                cancellationToken: ct);
            return;
        }

        if (data == "menu:channels")
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await ShowChannelsAsync(chatId, userId, ct);
            return;
        }

        if (data == "ch:how")
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await _bot.SendMessage(chatId,
                "📣 <b>Как подключить канал</b>\n\n" +
                "1. Открой свой канал → «Администраторы» → добавь этого бота.\n" +
                "2. Дай ему право публиковать сообщения.\n" +
                "3. Я сам пришлю в канал приветствие, а сюда — уведомление.\n\n" +
                "После этого в /channel появятся настройки: автопост, тексты, мемы, роль.",
                parseMode: ParseMode.Html,
                replyMarkup: BotMenu.ChannelsList(await _store.ListChannelsAsync(ct)),
                cancellationToken: ct);
            return;
        }

        if (data == "ch:howmeme")
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await _bot.SendMessage(chatId,
                "😂 <b>Как добавить мем</b>\n\n" +
                "Пришли фото, GIF или видео с подписью <code>#мем</code> (или <code>#meme</code>).\n" +
                "Я сохраню файл в коллекцию. Подпись после тега станет подписью мема.\n\n" +
                "Мемы можно удалить в списке «😂 Мемы».",
                parseMode: ParseMode.Html,
                replyMarkup: BotMenu.ChannelMemes(await _store.ListMemesAsync(ct)),
                cancellationToken: ct);
            return;
        }

        if (data == "ch:memes" || data.StartsWith("ch:mdel:", StringComparison.Ordinal))
        {
            if (data.StartsWith("ch:mdel:", StringComparison.Ordinal) &&
                long.TryParse(data[8..], out var memeId))
            {
                var meme = await _store.GetMemeAsync(memeId, ct);
                await _store.DeleteMemeAsync(memeId, ct);
                if (meme is not null)
                {
                    try { System.IO.File.Delete(ChannelService.ResolvePath(meme.File) ?? meme.File); }
                    catch { /* файл мог быть удалён */ }
                }
                await _bot.AnswerCallbackQuery(cq.Id, "Мем удалён", cancellationToken: ct);
            }
            else
            {
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            }
            var memes = await _store.ListMemesAsync(ct);
            await _bot.SendMessage(chatId,
                memes.Count == 0
                    ? "😂 Коллекция пуста. Пришли фото или GIF с подписью <code>#мем</code>."
                    : $"😂 <b>Мемы</b> — {memes.Count} шт.\nНажми, чтобы удалить.",
                parseMode: ParseMode.Html, replyMarkup: BotMenu.ChannelMemes(memes), cancellationToken: ct);
            return;
        }

        if (data == "ch:editors" || data.StartsWith("ch:edadd", StringComparison.Ordinal) ||
            data.StartsWith("ch:eddel:", StringComparison.Ordinal))
        {
            if (data == "ch:edadd")
            {
                _pendingChannelInput[chatId] = ("editor", null);
                await _bot.AnswerCallbackQuery(cq.Id, "Пришли Telegram ID нового редактора", showAlert: true,
                    cancellationToken: ct);
                return;
            }
            if (data.StartsWith("ch:eddel:", StringComparison.Ordinal) &&
                long.TryParse(data[9..], out var editorId))
            {
                await _store.RemoveChannelEditorAsync(editorId, ct);
                await _bot.AnswerCallbackQuery(cq.Id, "Редактор удалён", cancellationToken: ct);
            }
            else
            {
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            }
            var editors = await _store.ListChannelEditorsAsync(ct);
            await _bot.SendMessage(chatId,
                "👥 <b>Редакторы канала</b>\n\n" +
                "Эти пользователи могут управлять каналом и публиковать посты, " +
                "даже если у них нет общего доступа к боту.\n" +
                "Администратор бота может всегда.\n\n" +
                "Нажми на ID, чтобы снять роль.",
                parseMode: ParseMode.Html, replyMarkup: BotMenu.ChannelEditors(editors),
                cancellationToken: ct);
            return;
        }

        if (data.StartsWith("ch:set:", StringComparison.Ordinal))
        {
            var kind = data[7..];
            if (kind is not ("prompt" or "topic" or "caption"))
            {
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                return;
            }
            _pendingChannelInput[chatId] = (kind, null);
            var hint = kind switch
            {
                "prompt" => "Пришли текст системной роли для постов (или «-», чтобы сбросить).",
                "topic" => "Пришли тему канала (или «-», чтобы убрать).",
                _ => "Пришли подпись к мемам (или «-», чтобы убрать).",
            };
            await _bot.AnswerCallbackQuery(cq.Id, "Жду текст", showAlert: true, cancellationToken: ct);
            await _bot.SendMessage(chatId, $"✍️ {hint}\n\nОтмена: /start", cancellationToken: ct);
            return;
        }

        if (data.StartsWith("ch:del:", StringComparison.Ordinal))
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            if (long.TryParse(data[7..], out var delId))
            {
                await _store.DeleteChannelAsync(delId, ct);
                await _bot.SendMessage(chatId, "🗑 Канал отключён от публикаций.", cancellationToken: ct);
            }
            await ShowChannelsAsync(chatId, userId, ct);
            return;
        }

        if (data.StartsWith("ch:now", StringComparison.Ordinal) &&
            data.Split(':') is [_, _, var idText] && long.TryParse(idText, out var nowId))
        {
            bool? meme = data.StartsWith("ch:nowm:", StringComparison.Ordinal) ? true
                : data.StartsWith("ch:nowt:", StringComparison.Ordinal) ? false
                : null;
            await _bot.AnswerCallbackQuery(cq.Id, "Публикую…", cancellationToken: ct);
            try
            {
                var sent = await _channels.PostAsync(nowId, meme, ct);
                await _bot.SendMessage(chatId,
                    sent ? "✅ Пост опубликован." : "⚠️ Не удалось: нет мемов/текстов или превышен лимит.",
                    cancellationToken: ct);
            }
            catch (Exception ex)
            {
                await _bot.SendMessage(chatId, $"⚠️ Ошибка публикации: {ex.Message}", cancellationToken: ct);
            }
            var ch = await _store.GetChannelAsync(nowId, ct);
            if (ch is not null)
                await _bot.SendMessage(chatId, ChannelPanelText(ch), parseMode: ParseMode.Html,
                    replyMarkup: BotMenu.ChannelPanel(ch), cancellationToken: ct);
            return;
        }

        if (data.StartsWith("ch:t:", StringComparison.Ordinal))
        {
            var parts = data.Split(':');
            if (parts.Length == 4 && long.TryParse(parts[3], out var toggleId))
            {
                var ch = await _store.GetChannelAsync(toggleId, ct);
                if (ch is null)
                {
                    await _bot.AnswerCallbackQuery(cq.Id, "Канал не найден", showAlert: true,
                        cancellationToken: ct);
                    return;
                }
                switch (parts[2])
                {
                    case "a": await _store.SetChannelOptionsAsync(toggleId, !ch.AutoPost, null, null, ct); break;
                    case "m": await _store.SetChannelOptionsAsync(toggleId, null, !ch.Memes, null, ct); break;
                    case "t": await _store.SetChannelOptionsAsync(toggleId, null, null, !ch.Texts, ct); break;
                }
                await _bot.AnswerCallbackQuery(cq.Id, "Сохранено", cancellationToken: ct);
                var updated = await _store.GetChannelAsync(toggleId, ct);
                if (updated is not null)
                    await _bot.SendMessage(chatId, ChannelPanelText(updated), parseMode: ParseMode.Html,
                        replyMarkup: BotMenu.ChannelPanel(updated), cancellationToken: ct);
            }
            else
            {
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            }
            return;
        }

        if (data.StartsWith("ch:panel:", StringComparison.Ordinal) &&
            long.TryParse(data[9..], out var panelId))
        {
            var ch = await _store.GetChannelAsync(panelId, ct);
            if (ch is null)
            {
                await _bot.AnswerCallbackQuery(cq.Id, "Канал не найден", showAlert: true,
                    cancellationToken: ct);
                return;
            }
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await _bot.SendMessage(chatId, ChannelPanelText(ch), parseMode: ParseMode.Html,
                replyMarkup: BotMenu.ChannelPanel(ch), cancellationToken: ct);
            return;
        }

        await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
    }

    private static string ChannelPanelText(ChannelInfo ch)
    {
        var last = ch.LastPost is { } lp ? lp.ToLocalTime().ToString("dd.MM HH:mm") : "ещё не было";
        return $"📣 <b>{Html(ch.Title)}</b>\n\n" +
               $"🤖 Автопост: {(ch.AutoPost ? "включён" : "выключен")}\n" +
               $"🖼 Мемы: {(ch.Memes ? "да" : "нет")} · 📝 Тексты: {(ch.Texts ? "да" : "нет")}\n" +
               $"🕒 Последний пост: {last}\n" +
               $"📊 Постов сегодня: {ch.PostCount}\n\n" +
               "Настройки публикаций:";
    }

    private async Task HandleChannelInputAsync(long chatId, long userId, string kind, string text,
        CancellationToken ct)
    {
        if (!await CanManageChannelsAsync(userId, ct)) return;

        if (kind == "editor")
        {
            if (!long.TryParse(text.Trim(), out var editorId) || editorId == 0)
            {
                await _bot.SendMessage(chatId, "⚠️ Нужен числовой Telegram ID. Попробуй ещё раз.",
                    cancellationToken: ct);
                return;
            }
            await _store.AddChannelEditorAsync(editorId, userId, ct);
            await _bot.SendMessage(chatId,
                $"✅ Пользователь <code>{editorId}</code> теперь редактор канала.",
                parseMode: ParseMode.Html,
                replyMarkup: BotMenu.ChannelEditors(await _store.ListChannelEditorsAsync(ct)),
                cancellationToken: ct);
            return;
        }

        var key = $"channel.{kind}";
        var value = text.Trim();
        await _store.SetSettingAsync(key, value is "-" or "" ? null : value, ct);
        var label = kind switch
        {
            "prompt" => "Роль канала",
            "topic" => "Тема канала",
            _ => "Подпись к мемам",
        };
        await _bot.SendMessage(chatId,
            value is "-" or "" ? $"♻️ {label} сброшена." : $"✅ {label} сохранена.",
            replyMarkup: Menu(userId), cancellationToken: ct);
    }

    private static bool HasMemeTag(string text) =>
        text.Contains("#мем", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("#meme", StringComparison.OrdinalIgnoreCase);

    private async Task SaveMemeAsync(Message msg, string text, long userId, CancellationToken ct)
    {
        string? fileId = null;
        string ext = ".jpg";
        string kind = "photo";

        if (msg.Photo is { Length: > 0 })
        {
            fileId = msg.Photo.MaxBy(p => p.Width * p.Height)!.FileId;
        }
        else if (msg.Animation is { } animation)
        {
            fileId = animation.FileId;
            ext = ".mp4";
            kind = "animation";
        }
        else if (msg.Video is { } video)
        {
            fileId = video.FileId;
            ext = ".mp4";
            kind = "video";
        }
        else if (msg.Document is { } document)
        {
            fileId = document.FileId;
            ext = Path.GetExtension(document.FileName ?? "");
            if (string.IsNullOrEmpty(ext)) ext = ".bin";
            kind = "document";
        }

        if (fileId is null)
        {
            await _bot.SendMessage(msg.Chat.Id,
                "😂 Пришли фото, GIF или видео с подписью <code>#мем</code>.",
                parseMode: ParseMode.Html, cancellationToken: ct);
            return;
        }

        // убираем сам тег из подписи
        var caption = text.Replace("#мем", "", StringComparison.OrdinalIgnoreCase)
                          .Replace("#meme", "", StringComparison.OrdinalIgnoreCase)
                          .Trim();
        if (caption.Length == 0) caption = null;

        try
        {
            var dir = ChannelService.EnsureMemesDir(_settings.Channel.MemesDir);
            var tmp = await _media.DownloadAsync(fileId, ext, ct);
            var name = $"meme_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}{ext}";
            var dest = Path.Combine(dir, name);
            System.IO.File.Move(tmp, dest, overwrite: true);

            await _store.AddMemeAsync(dest, kind, caption, userId, ct);
            var count = await _store.CountMemesAsync(ct);
            await _bot.SendMessage(msg.Chat.Id, $"😂 Мем добавлен. В коллекции теперь {count} шт.",
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"😂 мем не сохранён: {ex.Message}");
            await _bot.SendMessage(msg.Chat.Id,
                "⚠️ Не удалось сохранить мем. Если видео больше 20 МБ — Telegram не отдаёт его ботам.",
                cancellationToken: ct);
        }
    }

    // ─────────────────────────── модели сервера (админка) ───────────────────────────

    private async Task ShowServerModelsAsync(long chatId, CancellationToken ct)
    {
        var models = await _store.ListServerModelsAsync(false, ct);
        var rows = models
            .Select(m => new BotMenu.ModelRow(
                ModelCatalog.KeyFor(m.ModelId), m.Name, m.PriceStars, m.Enabled, m.Manual))
            .ToList();

        var enabled = models.Count(m => m.Enabled);
        var text = "🧠 <b>Модели сервера</b>\n\n" +
                   $"Всего: {models.Count}, включено: {enabled}\n\n" +
                   "✅ — модель показывается пользователям, ⬜ — скрыта.\n" +
                   "✏️ Цена задаётся в звёздах (0 — бесплатно).\n" +
                   "Нажми на модель, чтобы включить/выключить.\n\n" +
                   "Список обновляется опросом /v1/models раз в 5 минут. " +
                   "Если модель не нашлась — добавь вручную: <code>model</code> или " +
                   "<code>url|model</code>.";

        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: BotMenu.ServerModels(rows), cancellationToken: ct);
    }

    private async Task<ServerModel?> FindServerModelAsync(string key, CancellationToken ct)
    {
        var models = await _store.ListServerModelsAsync(false, ct);
        return models.FirstOrDefault(m => ModelCatalog.KeyFor(m.ModelId) == key);
    }

    private async Task HandleServerModelsCallbackAsync(CallbackQuery cq, long chatId, string data,
        CancellationToken ct)
    {
        if (data == "sm:sync")
        {
            await _bot.AnswerCallbackQuery(cq.Id, "Опрашиваю сервер…", cancellationToken: ct);
            var count = await _catalog.SyncFromServerAsync(ct);
            await _bot.SendMessage(chatId, count > 0
                ? $"🔄 Сервер вернул {count} записей моделей."
                : "⚠️ Сервер не ответил или моделей нет.", cancellationToken: ct);
            await ShowServerModelsAsync(chatId, ct);
            return;
        }

        if (data == "sm:add")
        {
            _pendingAdminInput[chatId] = ("add", null);
            await _bot.AnswerCallbackQuery(cq.Id, "Пришли модель", showAlert: true, cancellationToken: ct);
            await _bot.SendMessage(chatId,
                "➕ Пришли модель в формате:\n" +
                "<code>имя-модели</code> — будет использован адрес llama из конфига\n" +
                "или <code>http://адрес:порт|имя-модели</code> — свой сервер.\n\nОтмена: /start",
                parseMode: ParseMode.Html, cancellationToken: ct);
            return;
        }

        if (data.StartsWith("sm:toggle:", StringComparison.Ordinal))
        {
            var key = data[10..];
            var model = await FindServerModelAsync(key, ct);
            if (model is null)
            {
                await _bot.AnswerCallbackQuery(cq.Id, "Модель не найдена", showAlert: true,
                    cancellationToken: ct);
                return;
            }
            await _store.SetServerModelEnabledAsync(model.ModelId, !model.Enabled, ct);
            _catalog.Invalidate();
            await _bot.AnswerCallbackQuery(cq.Id, model.Enabled ? "Скрыта" : "Включена",
                cancellationToken: ct);
            await ShowServerModelsAsync(chatId, ct);
            return;
        }

        if (data.StartsWith("sm:price:", StringComparison.Ordinal))
        {
            var key = data[9..];
            var model = await FindServerModelAsync(key, ct);
            if (model is null)
            {
                await _bot.AnswerCallbackQuery(cq.Id, "Модель не найдена", showAlert: true,
                    cancellationToken: ct);
                return;
            }
            _pendingAdminInput[chatId] = ("price", key);
            await _bot.AnswerCallbackQuery(cq.Id, "Жду цену", showAlert: true, cancellationToken: ct);
            await _bot.SendMessage(chatId,
                $"✏️ Пришли цену модели «{Html(model.Name)}» в звёздах (0 — бесплатно).\n\nОтмена: /start",
                parseMode: ParseMode.Html, cancellationToken: ct);
            return;
        }

        if (data.StartsWith("sm:del:", StringComparison.Ordinal))
        {
            var key = data[7..];
            var model = await FindServerModelAsync(key, ct);
            if (model is not null)
                await _store.DeleteServerModelAsync(model.ModelId, ct);
            _catalog.Invalidate();
            await _bot.AnswerCallbackQuery(cq.Id, "Удалена", cancellationToken: ct);
            await ShowServerModelsAsync(chatId, ct);
            return;
        }

        await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
    }

    private async Task HandleAdminInputAsync(long chatId, long userId, string kind, string? arg,
        string text, CancellationToken ct)
    {
        if (!IsAdmin(userId)) return;

        if (kind == "price" && arg is not null)
        {
            if (!int.TryParse(text.Trim(), out var price) || price < 0)
            {
                await _bot.SendMessage(chatId, "⚠️ Нужно неотрицательное число.", cancellationToken: ct);
                return;
            }
            var model = await FindServerModelAsync(arg, ct);
            if (model is null)
            {
                await _bot.SendMessage(chatId, "⚠️ Модель не найдена.", cancellationToken: ct);
                return;
            }
            await _store.SetServerModelPriceAsync(model.ModelId, price, ct);
            _catalog.Invalidate();
            await _bot.SendMessage(chatId,
                price > 0 ? $"✅ Цена «{Html(model.Name)}»: {price} ⭐" : $"✅ «{Html(model.Name)}» теперь бесплатна.",
                parseMode: ParseMode.Html, cancellationToken: ct);
            await ShowServerModelsAsync(chatId, ct);
            return;
        }

        if (kind == "add")
        {
            var raw = text.Trim();
            string url = _settings.Llama.BaseUrl;
            string modelId = raw;
            var bar = raw.IndexOf('|');
            if (bar > 0)
            {
                url = raw[..bar].Trim();
                modelId = raw[(bar + 1)..].Trim();
            }
            if (string.IsNullOrWhiteSpace(modelId))
            {
                await _bot.SendMessage(chatId, "⚠️ Пустое имя модели.", cancellationToken: ct);
                return;
            }

            var ok = await _store.AddManualServerModelAsync(new ServerModel
            {
                ModelId = modelId,
                Name = ModelCatalog.ShortName(modelId),
                BaseUrl = url,
                Manual = true,
            }, ct);
            _catalog.Invalidate();
            await _bot.SendMessage(chatId,
                ok ? $"✅ Модель «{Html(ModelCatalog.ShortName(modelId))}» добавлена."
                   : "⚠️ Такая модель уже есть в списке.",
                parseMode: ParseMode.Html, cancellationToken: ct);
            await ShowServerModelsAsync(chatId, ct);
        }
    }

    // ─────────────────────────── песочница кода (бета) ───────────────────────────

    private async Task<bool> CanUseSandboxAsync(long userId, CancellationToken ct)
    {
        if (!_settings.Sandbox.Enabled) return false;
        return IsAdmin(userId) || await HasAccessAsync(userId, ct);
    }

    private async Task ShowCodeAsync(long chatId, long userId, CancellationToken ct)
    {
        if (!_settings.Sandbox.Enabled)
        {
            await _bot.SendMessage(chatId,
                "🧑‍💻 Песочница кода — бета-функция и выключена в конфиге (Sandbox.Enabled = false).",
                replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }
        if (chatId < 0)
        {
            await _bot.SendMessage(chatId,
                "🧑‍💻 Песочница кода — только в личном чате со мной. Напиши /code.", cancellationToken: ct);
            return;
        }
        if (!await CanUseSandboxAsync(userId, ct))
        {
            await _bot.SendMessage(chatId, "🚫 Песочница доступна только по доступу к боту.",
                replyMarkup: Menu(userId), cancellationToken: ct);
            return;
        }

        var projects = await _store.ListCodeProjectsAsync(chatId, ct);
        var text = "🧑‍💻 <b>Проекты (бета)</b>\n\n" +
                   "Пришли ZIP/TAR-архив с проектом — я распакую его в отдельную песочницу, " +
                   "определю тип и смогу менять код по твоей просьбе.\n\n";
        text += projects.Count == 0
            ? "Проектов пока нет. Нажми «➕ Новый проект», чтобы создать с нуля, " +
              "или отправь архив документом."
            : $"Проектов: <b>{projects.Count}</b>. Выбери проект:";

        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: BotMenu.CodeProjects(projects), cancellationToken: ct);
    }

    private static string CodeProjectText(CodeProjectInfo project, int fileCount) =>
        $"🧑‍💻 <b>{Html(project.Name)}</b>\n\n" +
        $"Тип: <b>{Html(SandboxService.KindLabel(project.Kind))}</b>\n" +
        $"Файлов: {fileCount}\n" +
        $"Обновлён: {project.UpdatedAt.ToLocalTime():dd.MM.yyyy HH:mm}\n\n" +
        "Что сделать с проектом?";

    private async Task SendCodeProjectAsync(long chatId, CodeProjectInfo project, CancellationToken ct)
    {
        var fileCount = _sandbox.ListFiles(project).Count;
        await _bot.SendMessage(chatId, CodeProjectText(project, fileCount), parseMode: ParseMode.Html,
            replyMarkup: BotMenu.CodeProjectPanel(project), cancellationToken: ct);
    }

    private async Task HandleCodeCallbackAsync(CallbackQuery cq, long chatId, long userId, bool group,
        string data, CancellationToken ct)
    {
        if (group)
        {
            await _bot.AnswerCallbackQuery(cq.Id, "🧑‍💻 Только в личном чате", showAlert: true,
                cancellationToken: ct);
            return;
        }
        if (!_settings.Sandbox.Enabled)
        {
            await _bot.AnswerCallbackQuery(cq.Id, "Бета-функция выключена в конфиге", showAlert: true,
                cancellationToken: ct);
            return;
        }
        if (!await CanUseSandboxAsync(userId, ct))
        {
            await _bot.AnswerCallbackQuery(cq.Id, "🚫 Нет доступа", showAlert: true, cancellationToken: ct);
            return;
        }

        if (data == "code:list")
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            await ShowCodeAsync(chatId, userId, ct);
            return;
        }

        // проверяем, что проект принадлежит этому чату
        async Task<CodeProjectInfo?> ProjectAsync(string textId)
        {
            if (!long.TryParse(textId, out var id)) return null;
            var p = await _store.GetCodeProjectAsync(id, ct);
            return p is not null && p.ChatId == chatId ? p : null;
        }

        if (data == "code:new")
        {
            await _bot.AnswerCallbackQuery(cq.Id, "Создаю проект", cancellationToken: ct);
            var created = await _sandbox.CreateEmptyAsync(chatId, $"project_{DateTime.UtcNow:HHmmss}", ct);
            _pendingCode[chatId] = (created.Id, "create");
            await _bot.SendMessage(chatId,
                "🧑‍💻 Пустой проект создан.\n\n" +
                "Опиши, что нужно сделать: язык, назначение, структуру. " +
                "Я сгенерирую файлы и, если получится, соберу проект.\n\n" +
                "Пример: «Создай телеграм-бота на Python с командой /start и хранением в SQLite».\n\n" +
                "Отмена: /start",
                cancellationToken: ct);
            return;
        }

        var parts = data.Split(':');
        if (parts.Length != 3)
        {
            await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
            return;
        }

        var project = await ProjectAsync(parts[2]);
        if (project is null)
        {
            await _bot.AnswerCallbackQuery(cq.Id, "Проект не найден", showAlert: true, cancellationToken: ct);
            return;
        }

        switch (parts[1])
        {
            case "panel":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await SendCodeProjectAsync(chatId, project, ct);
                return;

            case "edit":
                _pendingCode[chatId] = (project.Id, "edit");
                await _bot.AnswerCallbackQuery(cq.Id, "Жду задачу", showAlert: true, cancellationToken: ct);
                await _bot.SendMessage(chatId,
                    $"✍️ Что изменить в проекте «{Html(project.Name)}»?\n\n" +
                    "Опиши задачу: «добавь авторизацию», «исправь ошибку сборки», " +
                    "«сделай REST API для задач» и т.п.\n\nОтмена: /start",
                    parseMode: ParseMode.Html, cancellationToken: ct);
                return;

            case "build":
                await _bot.AnswerCallbackQuery(cq.Id, "Запускаю сборку…", cancellationToken: ct);
                await BuildCodeProjectAsync(chatId, project, ct);
                return;

            case "files":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                var tree = _sandbox.TreeText(project);
                await ReplyChunkedAsync(chatId, $"📂 {project.Name}\n\n{tree}", ct);
                await SendCodeProjectAsync(chatId, project, ct);
                return;

            case "del":
                await _bot.AnswerCallbackQuery(cq.Id, "Удаляю", cancellationToken: ct);
                if (_sandbox.IsInsideSandbox(project.Path))
                {
                    try { Directory.Delete(project.Path, recursive: true); }
                    catch (Exception ex) { Console.WriteLine($"🧑‍💻 не удалил {project.Path}: {ex.Message}"); }
                }
                await _store.DeleteCodeProjectAsync(project.Id, ct);
                await ShowCodeAsync(chatId, userId, ct);
                return;
        }

        await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
    }

    private async Task BuildCodeProjectAsync(long chatId, CodeProjectInfo project, CancellationToken ct)
    {
        using var typing = new TypingIndicator(_bot, chatId);
        typing.Start();

        var (_, buildCmd) = SandboxService.DetectProject(project.Path);
        if (buildCmd is null)
        {
            await _bot.SendMessage(chatId,
                "🤷 Тип проекта не определён — не знаю, чем собирать. " +
                "Добавь стандартный файл (package.json, *.csproj, Cargo.toml, Makefile…) " +
                "или попроси меня создать структуру.",
                replyMarkup: BotMenu.CodeProjectPanel(project), cancellationToken: ct);
            return;
        }

        var result = await _sandbox.RunAsync(project, buildCmd, ct);
        await _bot.SendMessage(chatId,
            $"🔨 <b>Сборка</b> <code>{Html(buildCmd)}</code>\n\n" +
            $"<pre>{Html(SandboxService.FormatCommandResult(result))}</pre>",
            parseMode: ParseMode.Html, replyMarkup: BotMenu.CodeProjectPanel(project), cancellationToken: ct);
    }

    private async Task HandleCodeInputAsync(long chatId, long userId, long projectId, string kind,
        string text, CancellationToken ct)
    {
        if (!await CanUseSandboxAsync(userId, ct)) return;

        var project = await _store.GetCodeProjectAsync(projectId, ct);
        if (project is null || project.ChatId != chatId)
        {
            await _bot.SendMessage(chatId, "⚠️ Проект не найден.", cancellationToken: ct);
            return;
        }

        using var typing = new TypingIndicator(_bot, chatId);
        typing.Start();

        var (ok, report) = await _sandbox.EditAsync(project, text, userId, ct);
        await ReplyChunkedAsync(chatId, report, ct);

        var updated = await _store.GetCodeProjectAsync(projectId, ct) ?? project;
        if (ok)
            await SendCodeProjectAsync(chatId, updated, ct);
    }

    private async Task ImportArchiveAsync(long chatId, Telegram.Bot.Types.Document document, CancellationToken ct)
    {
        var limit = Math.Max(1, _settings.Sandbox.MaxUploadMB) * 1024L * 1024L;
        if (document.FileSize is { } size && size > limit)
        {
            await _bot.SendMessage(chatId,
                $"📦 Архив больше {_settings.Sandbox.MaxUploadMB} МБ. Telegram всё равно не отдаёт ботам файлы больше 20 МБ.",
                cancellationToken: ct);
            return;
        }

        var name = document.FileName ?? "project.zip";
        var ext = ArchiveExtension(name);

        using var typing = new TypingIndicator(_bot, chatId);
        typing.Start();

        string? temp = null;
        try
        {
            await _bot.SendMessage(chatId, "📦 Скачиваю и распаковываю архив…", cancellationToken: ct);
            temp = await _media.DownloadAsync(document.FileId, ext, ct);
            var project = await _sandbox.CreateFromArchiveAsync(chatId, temp, name, ct);
            var fileCount = _sandbox.ListFiles(project).Count;

            await _bot.SendMessage(chatId,
                $"✅ Архив распакован в песочницу.\n\n" +
                $"Тип проекта: <b>{Html(SandboxService.KindLabel(project.Kind))}</b>\n" +
                $"Файлов: {fileCount}\n\n" +
                "Можно сразу попросить изменения или собрать проект.",
                parseMode: ParseMode.Html,
                replyMarkup: BotMenu.CodeProjectPanel(project), cancellationToken: ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"🧑‍💻 архив не распакован: {ex}");
            await _bot.SendMessage(chatId,
                $"⚠️ Не удалось распаковать архив: {Html(ex.Message)}", parseMode: ParseMode.Html,
                cancellationToken: ct);
        }
        finally
        {
            if (temp is not null) SandboxService.TryDelete(temp);
        }
    }

    private static string ArchiveExtension(string name)
    {
        var lower = name.ToLowerInvariant();
        foreach (var multi in new[] { ".tar.gz", ".tar.bz2", ".tar.xz" })
            if (lower.EndsWith(multi)) return multi;
        var ext = Path.GetExtension(name);
        return string.IsNullOrEmpty(ext) ? ".zip" : ext;
    }

    // ─────────────────────────── медиа ───────────────────────────

    private async Task<bool> IsMediaTypeSupportedAsync(Message msg, CancellationToken ct)
    {
        if (msg.Photo is { Length: > 0 } || msg.Sticker is not null || msg.Animation is not null)
        {
            if (!ImagesSupported)
            {
                await _bot.SendMessage(msg.Chat.Id,
                    "🖼️ Текущая модель не поддерживает картинки. Попробуй текстом.", cancellationToken: ct);
                return false;
            }
            return true;
        }
        if (msg.Video is not null || msg.VideoNote is not null)
        {
            if (!_settings.ModelSupport.Videos)
            {
                await _bot.SendMessage(msg.Chat.Id,
                    "🎬 Текущая модель не поддерживает видео.", cancellationToken: ct);
                return false;
            }
            return true;
        }
        if (msg.Voice is not null)
        {
            if (!_settings.ModelSupport.Audio)
            {
                await _bot.SendMessage(msg.Chat.Id,
                    "🎤 Текущая модель не поддерживает голосовые сообщения.", cancellationToken: ct);
                return false;
            }
            return true;
        }
        return true;
    }

    /// <summary>
    /// Видео больше 20 МБ скачать нельзя — отправляем модели хотя бы превью-кадр.
    /// Возвращает false, если превью нет и обрабатывать нечего.
    /// </summary>
    private async Task<bool> AddVideoPreviewAsync(
        long chatId, PhotoSize? thumb, StoredMessage userMsg, bool tooBig, CancellationToken ct)
    {
        if (thumb is null)
        {
            await _bot.SendMessage(chatId, tooBig
                ? "📦 Видео больше 20 МБ — Telegram не отдаёт ботам такие файлы, а превью у него нет.\n" +
                  "Пришли видео покороче, сожми его или отправь кружок."
                : "🎬 Не удалось разобрать это видео, и превью у него нет.\n" +
                  "Попробуй отправить его файлом или снять короткий кружок.",
                cancellationToken: ct);
            return false;
        }

        userMsg.Parts.Add(new MessagePart { ImageUrl = await _media.PhotoToDataUrlAsync([thumb], ct) });
        await _bot.SendMessage(chatId, tooBig
            ? "📦 Видео больше 20 МБ — Telegram не даёт ботам его скачать.\n" +
              "Отправил модели превью-кадр. Для полного разбора пришли видео сжатым (до 20 МБ) или кружок."
            : "🎬 Кадры из видео вытащить не удалось — отправил модели превью-кадр.",
            cancellationToken: ct);
        return true;
    }

    // ─────────────────────────── отправка в нейросеть ───────────────────────────

    private async Task SendModelInfoAsync(long chatId, long ownerId, CancellationToken ct)
    {
        var profile = await _store.GetProfileAsync(ownerId, ct);
        var selected = await _catalog.ResolveAsync(profile?.Model, ct);
        var baseUrl = selected?.BaseUrl ?? _settings.Llama.BaseUrl;
        var model = await _llama.GetModelInfoAsync(baseUrl, selected?.ApiKey, ct);

        var support = $"🖼 картинки: {OnOff(_settings.ModelSupport.Images)}\n" +
                      $"🎬 видео: {OnOff(_settings.ModelSupport.Videos)}\n" +
                      $"🎤 голос: {OnOff(_settings.ModelSupport.Audio)}";

        var text = $"🧠 <b>Модель:</b> {(selected is null ? "по умолчанию" : Html(selected.Name))}\n" +
                   $"🖥 <b>Сервер:</b> <code>{Html(baseUrl)}</code>\n";
        text += model is null
            ? "\n⚠️ Сервер не отвечает."
            : $"\n<b>Загружено:</b> <code>{Html(ModelCatalog.ShortName(model))}</code>\n\n{support}";

        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: Menu(ownerId), cancellationToken: ct);
    }

    private async Task ProcessToModelAsync(long chatId, long ownerId, Message msg, CancellationToken ct,
        string? textOverride = null, long? askerId = null)
    {
        var gate = _chatLocks.GetOrAdd(chatId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);

        // «печатает…» на всё время обработки: скачивание медиа и ожидание модели
        using var typing = new TypingIndicator(_bot, chatId);
        typing.Start();
        try
        {
            // 1. собираем сообщение пользователя (текст + media data-URL)
            var userMsg = new StoredMessage { Role = "user" };
            var text = (textOverride ?? msg.Text ?? msg.Caption ?? "").Trim();
            if (!string.IsNullOrEmpty(text))
                userMsg.Parts.Add(MessagePart.FromText(text));

            // медиа: фото / стикеры / GIF / видео / голос
            try
            {
                if (msg.Photo is { Length: > 0 })
                {
                    userMsg.Parts.Add(new MessagePart { ImageUrl = await _media.PhotoToDataUrlAsync(msg.Photo, ct) });
                }
                else if (msg.Sticker is { } sticker)
                {
                    var images = await _media.StickerImagesAsync(sticker, ct);
                    if (images.Count == 0)
                    {
                        await _bot.SendMessage(chatId,
                            "🫠 Анимированные стикеры (tgs) модель не понимает — пришли обычным стикером или картинкой.",
                            cancellationToken: ct);
                        return;
                    }
                    foreach (var url in images) userMsg.Parts.Add(new MessagePart { ImageUrl = url });
                }
                else if (msg.Animation is { } animation)
                {
                    var frames = await _media.VideoToFramesAsync(animation.FileId, animation.FileSize ?? 0, 4, ct);
                    if (frames.Count == 0)
                    {
                        await _bot.SendMessage(chatId,
                            "🖼 Не удалось разобрать GIF — пришли картинкой.", cancellationToken: ct);
                        return;
                    }
                    foreach (var url in frames) userMsg.Parts.Add(new MessagePart { ImageUrl = url });
                }
                else if (msg.Video is { } video)
                {
                    if (video.FileSize > TelegramGetFileLimit)
                    {
                        if (!await AddVideoPreviewAsync(chatId, video.Thumbnail, userMsg, true, ct)) return;
                    }
                    else
                    {
                        var frames = await _media.VideoToFramesAsync(video.FileId, video.FileSize ?? 0, 4, ct);
                        if (frames.Count == 0)
                        {
                            if (!await AddVideoPreviewAsync(chatId, video.Thumbnail, userMsg, false, ct)) return;
                        }
                        else
                        {
                            foreach (var url in frames) userMsg.Parts.Add(new MessagePart { ImageUrl = url });
                        }
                    }
                }
                else if (msg.Document is { } document && document.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true)
                {
                    // видео, отправленное «файлом»
                    if (document.FileSize > TelegramGetFileLimit)
                    {
                        if (!await AddVideoPreviewAsync(chatId, document.Thumbnail, userMsg, true, ct)) return;
                    }
                    else
                    {
                        var frames = await _media.VideoToFramesAsync(document.FileId, document.FileSize ?? 0, 4, ct);
                        if (frames.Count == 0)
                        {
                            if (!await AddVideoPreviewAsync(chatId, document.Thumbnail, userMsg, false, ct)) return;
                        }
                        else
                        {
                            foreach (var url in frames) userMsg.Parts.Add(new MessagePart { ImageUrl = url });
                        }
                    }
                }
                else if (msg.VideoNote is { } note)
                {
                    if (note.FileSize > TelegramGetFileLimit)
                    {
                        if (!await AddVideoPreviewAsync(chatId, note.Thumbnail, userMsg, true, ct)) return;
                    }
                    else
                    {
                        var frames = await _media.VideoToFramesAsync(note.FileId, note.FileSize ?? 0, 4, ct);
                        if (frames.Count == 0)
                        {
                            if (!await AddVideoPreviewAsync(chatId, note.Thumbnail, userMsg, false, ct)) return;
                        }
                        else
                        {
                            foreach (var url in frames) userMsg.Parts.Add(new MessagePart { ImageUrl = url });
                        }
                    }
                }
                else if (msg.Voice is { } voice)
                {
                    userMsg.Parts.Add(new MessagePart { AudioUrl = await _media.VoiceToDataUrlAsync(voice.FileId, voice.FileSize ?? 0, ct) });
                }
            }
            catch (ApiRequestException ex) when (ex.Message.Contains("too big", StringComparison.OrdinalIgnoreCase)
                                               || ex.Message.Contains("too large", StringComparison.OrdinalIgnoreCase))
            {
                await _bot.SendMessage(chatId,
                    "📦 Файл больше 20 МБ — Telegram не отдаёт ботам такие файлы.\n" +
                    "Пришли видео покороче, сожми его или отправь кружок.",
                    cancellationToken: ct);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"Ошибка обработки медиа: {ex}");
                await _bot.SendMessage(chatId,
                    "⚠️ Не удалось скачать или обработать медиа. Попробуй ещё раз.", cancellationToken: ct);
                return;
            }

            if (userMsg.Parts.Count == 0) return;

            var imgs = userMsg.Parts.Count(p => p.ImageUrl is not null);
            Console.WriteLine($"📥 чат {chatId}: частей={userMsg.Parts.Count}, картинок={imgs}, " +
                              $"видео={userMsg.Parts.Count(p => p.VideoUrl is not null)}, аудио={userMsg.Parts.Count(p => p.AudioUrl is not null)}");

            // 2. индикатор «печатает…» уже включён выше и обновляется каждые 4 секунды

            // 3. грузим активную сессию + системную роль, добавляем новое сообщение
            var sessionId = await _store.GetOrCreateActiveSessionAsync(ownerId, ct);
            var session = await _store.LoadSessionAsync(sessionId, ct) ?? new SessionData();
            var history = session.Messages;

            var profile = await _store.GetProfileAsync(ownerId, ct);
            var systemPrompt = string.IsNullOrWhiteSpace(profile?.Prompt)
                ? _settings.Bot.SystemPrompt
                : profile!.Prompt!;

            // 4. модель: выбранная пользователем или по умолчанию
            var buyerId = askerId ?? msg.From?.Id ?? ownerId;
            var selected = await _catalog.ResolveAsync(profile?.Model, ct);
            if (selected is not null && selected.PriceStars > 0 && !await IsWhitelistedAsync(buyerId, ct) &&
                !await _store.HasModelPurchaseAsync(buyerId, selected.Key, ct))
            {
                await _store.SetUserModelAsync(ownerId, null, ct);
                selected = null;
            }
            var baseUrl = selected?.BaseUrl ?? _settings.Llama.BaseUrl;
            var modelName = selected?.Model ?? _settings.Llama.Model;

            var withSystem = new List<StoredMessage>
            {
                new() { Role = "system", Parts = [MessagePart.FromText(systemPrompt)] },
            };
            withSystem.AddRange(history);
            withSystem.Add(userMsg);

            // 5. запрос к API
            string answer;
            try
            {
                answer = await _llama.CompleteAsync(withSystem, baseUrl, selected?.ApiKey, modelName, ct);
            }
            catch (Exception ex) when (ex is LlamaException or TaskCanceledException or HttpRequestException)
            {
                await _bot.SendMessage(chatId, $"⚠️ Ошибка нейросети: {ex.Message}", cancellationToken: ct);
                return;
            }

            // 6. сохраняем историю (зашифрованной) и отвечаем
            history.Add(userMsg);
            history.Add(new StoredMessage { Role = "assistant", Parts = [MessagePart.FromText(answer)] });
            var max = _settings.Storage.MaxContextMessages;
            if (history.Count > max)
                history = history.Skip(history.Count - max).ToList();

            // автозаголовок (только в личных чатах): первое сообщение становится именем чата
            if (ownerId > 0 && (string.IsNullOrWhiteSpace(session.Title) || session.Title == "Новый чат"))
            {
                var firstText = userMsg.TextOnly;
                if (!string.IsNullOrWhiteSpace(firstText))
                {
                    var line = firstText.Split('\n')[0].Trim();
                    session.Title = line.Length > 40 ? line[..40] + "…" : line;
                }
            }
            session.Messages = history;
            await _store.SaveSessionAsync(sessionId, session, ct);
            await ReplyChunkedAsync(chatId, answer, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ReplyChunkedAsync(long chatId, string answer, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(answer))
        {
            await _bot.SendMessage(chatId, "🤖 (пустой ответ модели)", cancellationToken: ct);
            return;
        }

        const int chunk = 4000;
        var sb = new StringBuilder();
        foreach (var ch in answer)
        {
            sb.Append(ch);
            if (sb.Length >= chunk)
            {
                await _bot.SendMessage(chatId, sb.ToString(), cancellationToken: ct);
                sb.Clear();
            }
        }
        if (sb.Length > 0)
            await _bot.SendMessage(chatId, sb.ToString(), cancellationToken: ct);
    }

    // ─────────────────────────── мелочи ───────────────────────────

    private static string OnOff(bool v) => v ? "✅ да" : "❌ нет";
    private static string Html(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}
