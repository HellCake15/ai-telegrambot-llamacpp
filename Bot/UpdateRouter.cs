using System.Collections.Concurrent;
using System.Text;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace AITelegramBot;

/// <summary>
/// Маршрутизация всех обновлений: проверка доступа, команды, меню,
/// медиа, несколько чатов-сессий и отправка запросов в llama.cpp.
/// </summary>
public sealed class UpdateRouter
{
    private readonly ITelegramBotClient _bot;
    private readonly LlamaClient _llama;
    private readonly ChatStore _store;
    private readonly MediaService _media;
    private readonly ServerControlService _server;
    private readonly AppSettings _settings;

    // один запрос к модели одновременно на чат (чтобы контекст не путался)
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _chatLocks = new();
    // уже ответили "доступ запрещён" этим чатам (чтобы не спамить)
    private readonly ConcurrentDictionary<long, byte> _deniedChats = new();
    // chatId -> sessionId, который ждёт нового названия от пользователя
    private readonly ConcurrentDictionary<long, long> _pendingRename = new();
    // знает ли текущая загруженная модель про картинки (уточняется при переключении)
    private volatile bool _modelVision = true;

    public UpdateRouter(ITelegramBotClient bot, LlamaClient llama, ChatStore store,
                        MediaService media, ServerControlService server, AppSettings settings)
    {
        _bot = bot;
        _llama = llama;
        _store = store;
        _media = media;
        _server = server;
        _settings = settings;
    }

    private bool ImagesSupported => _settings.ModelSupport.Images && _modelVision;

    /// <summary>Уточнить у сервера, поддерживает ли загруженная модель картинки.</summary>
    public void SetModelVision(bool vision) => _modelVision = vision;

    // Telegram Bot API не даёт ботам скачивать файлы больше 20 МБ.
    private const long TelegramGetFileLimit = 19_500_000;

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

    public async Task HandleUpdateAsync(Update update, CancellationToken ct)
    {
        if (update.Type == UpdateType.CallbackQuery && update.CallbackQuery is { } cq)
            await HandleCallbackAsync(cq, ct);
        else if (update.Type == UpdateType.Message && update.Message is { } msg)
            await HandleMessageAsync(msg, ct);
    }

    // ─────────────────────────── доступ ───────────────────────────

    private bool IsAllowed(long userId) => _settings.Bot.Whitelist.Contains(userId);

    private async Task DenyAsync(long chatId, CancellationToken ct)
    {
        if (!_settings.Bot.DenyReplyEnabled) return;
        if (_deniedChats.TryAdd(chatId, 0))
        {
            await _bot.SendMessage(chatId,
                "🚫 <b>Доступ запрещён</b>\n\nЭтот бот закрыт: твоего Telegram ID нет в белом списке.",
                parseMode: ParseMode.Html, cancellationToken: ct);
        }
    }

    // ─────────────────────────── сообщения ───────────────────────────

    private async Task HandleMessageAsync(Message msg, CancellationToken ct)
    {
        if (msg.From is null) return;
        var userId = msg.From.Id;
        var chatId = msg.Chat.Id;

        if (!IsAllowed(userId))
        {
            await DenyAsync(chatId, ct);
            return;
        }

        var text = (msg.Text ?? msg.Caption ?? "").Trim();

        // режим "ожидается новое название чата"
        if (!text.StartsWith('/') && _pendingRename.TryRemove(chatId, out var renameId))
        {
            var title = text.Length > 40 ? text[..40] : text;
            var session = await _store.LoadSessionAsync(renameId, ct);
            if (session is not null && !string.IsNullOrEmpty(title))
            {
                session.Title = title;
                await _store.SaveSessionAsync(renameId, session, ct);
                await _bot.SendMessage(chatId, $"✏️ Чат переименован в «{title}»", cancellationToken: ct);
            }
            else
            {
                await _bot.SendMessage(chatId, "⚠️ Чат не найден.", cancellationToken: ct);
            }
            return;
        }

        // команды
        if (text.StartsWith('/'))
        {
            var cmd = text.Split(' ', 2)[0].ToLowerInvariant().Split('@')[0];
            switch (cmd)
            {
                case "/start":
                    await _bot.SendMessage(chatId,
                        $"👋 Привет, <b>{msg.From.FirstName}</b>!\n\nЯ — обёртка над локальной нейросетью " +
                        $"(llama.cpp). Пиши сообщения, кидай фото/видео/голосовые/стикеры.\n\n" +
                        "Можно вести несколько чатов — переключайся в «💬 Мои чаты».\n\nНиже меню 👇",
                        parseMode: ParseMode.Html,
                        replyMarkup: BotMenu.MainMenu(),
                        cancellationToken: ct);
                    return;
                case "/new":
                    await CreateNewChatAsync(chatId, userId, ct);
                    return;
                case "/chats":
                    await ShowChatsAsync(chatId, userId, ct);
                    return;
                case "/models":
                    await ShowModelsAsync(chatId, ct);
                    return;
                case "/help":
                    await _bot.SendMessage(chatId, BotMenu.HelpText(),
                        parseMode: ParseMode.Html,
                        replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
                    return;
                case "/model":
                    await SendModelInfoAsync(chatId, ct);
                    return;
                default:
                    await _bot.SendMessage(chatId,
                        "🤔 Неизвестная команда. Попробуй /start",
                        replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
                    return;
            }
        }

        // есть ли медиа и поддерживается ли оно моделью
        var hasMedia = msg.Photo is { Length: > 0 } || msg.Video is not null || msg.VideoNote is not null
                    || msg.Voice is not null || msg.Sticker is not null || msg.Animation is not null;
        if (hasMedia && string.IsNullOrEmpty(text))
        {
            // медиа без текста — проверяем поддержку заранее, чтобы лишний раз не дёргать сервер
            if (!await IsMediaTypeSupportedAsync(msg, ct)) return;
        }

        await ProcessToModelAsync(chatId, userId, msg, ct);
    }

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

    // ─────────────────────────── чаты-сессии ───────────────────────────

    private async Task CreateNewChatAsync(long chatId, long userId, CancellationToken ct)
    {
        var id = await _store.CreateSessionAsync(userId, "Новый чат", setActive: true, ct);
        await _bot.SendMessage(chatId,
            "🧹 Создан новый чат. Предыдущие чаты сохранены — переключайся в «💬 Мои чаты».",
            replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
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
            $"💬 <b>{info.Title}</b>\nСообщений в истории: {info.MessageCount}\n\n" +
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

    private async Task ShowModelsAsync(long chatId, CancellationToken ct)
    {
        if (!_server.Enabled)
        {
            await _bot.SendMessage(chatId,
                "⚠️ Управление моделями не настроено: добавь секцию <code>Server</code> в appsettings.json.",
                parseMode: ParseMode.Html, replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
            return;
        }
        try
        {
            var models = await _server.ListModelsAsync(ct);
            if (models.Count == 0)
            {
                await _bot.SendMessage(chatId, "🤷 На сервере не найдено ни одной модели.",
                    replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
                return;
            }
            var current = models.FirstOrDefault(m => m.Current);
            var text = "🧠 <b>Модели на сервере</b>\n\n" +
                       (current is null ? "" : $"Сейчас загружена: <b>{current.Name}</b>\n") +
                       "Нажми на модель, чтобы переключить. Загрузка занимает 1–3 минуты.";
            await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
                replyMarkup: BotMenu.ModelsList(models), cancellationToken: ct);
        }
        catch (Exception ex)
        {
            await _bot.SendMessage(chatId,
                $"⚠️ Не удалось получить список моделей: {ex.Message}",
                replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
        }
    }

    private async Task SwitchModelAsync(long chatId, int modelId, CancellationToken ct)
    {
        List<RemoteModel> models;
        try
        {
            models = await _server.ListModelsAsync(ct);
        }
        catch (Exception ex)
        {
            await _bot.SendMessage(chatId, $"⚠️ Ошибка связи с сервером: {ex.Message}", cancellationToken: ct);
            return;
        }

        var target = models.FirstOrDefault(m => m.Id == modelId);
        if (target is null)
        {
            await _bot.SendMessage(chatId, "⚠️ Модель не найдена — обнови список.", cancellationToken: ct);
            return;
        }

        await _bot.SendMessage(chatId,
            $"⏳ Переключаю на «<b>{target.Name}</b>»…\n\n" +
            "Сервер остановится и загрузит модель заново — это 1–3 минуты. Бот останется на связи.",
            parseMode: ParseMode.Html, cancellationToken: ct);

        var ok = await _server.SwitchModelAsync(target.Name, ct);
        if (ok)
        {
            _modelVision = target.Vision;
            var info = await _llama.GetModelInfoAsync(ct);
            await _bot.SendMessage(chatId,
                $"✅ <b>Модель загружена</b>\n🧠 {target.Name}\n" +
                $"👁 Зрение: {(target.Vision ? "✅ есть" : "❌ нет")}\n" +
                (info is null ? "" : $"📄 <code>{info}</code>"),
                parseMode: ParseMode.Html, replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
        }
        else
        {
            await _bot.SendMessage(chatId,
                "❌ Модель не поднялась за отведённое время.\n" +
                "Проверь лог на сервере: <code>~/logs/serve.log</code>",
                parseMode: ParseMode.Html, replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
        }
    }

    // ─────────────────────────── обработка callback-кнопок ───────────────────────────

    private async Task HandleCallbackAsync(CallbackQuery cq, CancellationToken ct)
    {
        if (cq.Message is null) return;
        var chatId = cq.Message.Chat.Id;
        var userId = cq.From.Id;

        if (!IsAllowed(userId))
        {
            await _bot.AnswerCallbackQuery(cq.Id, "🚫 Нет доступа", showAlert: true, cancellationToken: ct);
            return;
        }

        var data = cq.Data ?? "";

        // model:use:<id> — переключение модели на сервере
        if (data.StartsWith("model:use:"))
        {
            if (!_server.Enabled)
            {
                await _bot.AnswerCallbackQuery(cq.Id, "Управление моделями не настроено",
                    showAlert: true, cancellationToken: ct);
                return;
            }
            if (int.TryParse(data["model:use:".Length..], out var modelId))
            {
                await _bot.AnswerCallbackQuery(cq.Id, "Переключаю модель…", cancellationToken: ct);
                await SwitchModelAsync(chatId, modelId, ct);
            }
            return;
        }

        // sess:<действие>:<id>
        if (data.StartsWith("sess:"))
        {
            var parts = data.Split(':');
            if (parts.Length == 3 && long.TryParse(parts[2], out var sid))
            {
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
                        await _bot.EditMessageText(chatId, cq.Message.MessageId,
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
        }

        switch (data)
        {
            case "menu:new":
                await _bot.AnswerCallbackQuery(cq.Id, "Создан новый чат", cancellationToken: ct);
                await CreateNewChatAsync(chatId, userId, ct);
                break;
            case "menu:chats":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ShowChatsAsync(chatId, userId, ct);
                break;
            case "menu:models":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await ShowModelsAsync(chatId, ct);
                break;
            case "menu:model":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await SendModelInfoAsync(chatId, ct);
                break;
            case "menu:help":
                await _bot.AnswerCallbackQuery(cq.Id, cancellationToken: ct);
                await _bot.SendMessage(chatId, BotMenu.HelpText(),
                    parseMode: ParseMode.Html, replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
                break;
            case "menu:refresh":
                await _bot.AnswerCallbackQuery(cq.Id, "Меню обновлено", cancellationToken: ct);
                await _bot.EditMessageReplyMarkup(chatId, cq.Message.MessageId,
                    replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
                break;
        }
    }

    private async Task SendModelInfoAsync(long chatId, CancellationToken ct)
    {
        var model = await _llama.GetModelInfoAsync(ct);
        var support = $"🖼 картинки: {OnOff(_settings.ModelSupport.Images)}\n" +
                      $"🎬 видео: {OnOff(_settings.ModelSupport.Videos)}\n" +
                      $"🎤 голос: {OnOff(_settings.ModelSupport.Audio)}";
        var text = model is null
            ? $"⚠️ Не удалось соединиться с llama.cpp ({_settings.Llama.BaseUrl})"
            : $"🧠 <b>Модель:</b> <code>{model}</code>\n🖥 <b>Сервер:</b> <code>{_settings.Llama.BaseUrl}</code>\n\n{support}";
        await _bot.SendMessage(chatId, text, parseMode: ParseMode.Html,
            replyMarkup: BotMenu.MainMenu(), cancellationToken: ct);
    }

    private static string OnOff(bool v) => v ? "✅ да" : "❌ нет";

    // ─────────────────────────── отправка в нейросеть ───────────────────────────

    private async Task ProcessToModelAsync(long chatId, long userId, Message msg, CancellationToken ct)
    {
        var gate = _chatLocks.GetOrAdd(chatId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // 1. собираем сообщение пользователя (текст + media data-URL)
            var userMsg = new StoredMessage { Role = "user" };
            var text = (msg.Text ?? msg.Caption ?? "").Trim();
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
                    // GIF приходит как animation (mp4) — отправляем модели несколько кадров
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
                        if (!await AddVideoPreviewAsync(chatId, video.Thumbnail, userMsg, video.FileSize > TelegramGetFileLimit, ct)) return;
                    }
                    else
                    {
                        var frames = await _media.VideoToFramesAsync(video.FileId, video.FileSize ?? 0, 4, ct);
                        if (frames.Count == 0)
                        {
                            if (!await AddVideoPreviewAsync(chatId, video.Thumbnail, userMsg, video.FileSize > TelegramGetFileLimit, ct)) return;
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
                        if (!await AddVideoPreviewAsync(chatId, document.Thumbnail, userMsg, document.FileSize > TelegramGetFileLimit, ct)) return;
                    }
                    else
                    {
                        var frames = await _media.VideoToFramesAsync(document.FileId, document.FileSize ?? 0, 4, ct);
                        if (frames.Count == 0)
                        {
                            if (!await AddVideoPreviewAsync(chatId, document.Thumbnail, userMsg, document.FileSize > TelegramGetFileLimit, ct)) return;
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
            Console.WriteLine($"📥 чат {chatId}: частей={userMsg.Parts.Count}, картинок={imgs}, видео={userMsg.Parts.Count(p => p.VideoUrl is not null)}, аудио={userMsg.Parts.Count(p => p.AudioUrl is not null)}");

            // 2. показываем "печатает…"
            await _bot.SendChatAction(chatId, ChatAction.Typing, cancellationToken: ct);

            // 3. грузим активную сессию + system prompt, добавляем новое сообщение
            var sessionId = await _store.GetOrCreateActiveSessionAsync(userId, ct);
            var session = await _store.LoadSessionAsync(sessionId, ct) ?? new SessionData();
            var history = session.Messages;

            var withSystem = new List<StoredMessage>
            {
                new() { Role = "system", Parts = [MessagePart.FromText(_settings.Bot.SystemPrompt)] },
            };
            withSystem.AddRange(history);
            withSystem.Add(userMsg);

            // 4. запрос к llama.cpp
            string answer;
            try
            {
                answer = await _llama.CompleteAsync(withSystem, ct);
            }
            catch (Exception ex) when (ex is LlamaException or TaskCanceledException or HttpRequestException)
            {
                await _bot.SendMessage(chatId,
                    $"⚠️ Ошибка нейросети: {ex.Message}", cancellationToken: ct);
                return;
            }

            // 5. сохраняем историю (зашифрованной) и отвечаем
            history.Add(userMsg);
            history.Add(new StoredMessage { Role = "assistant", Parts = [MessagePart.FromText(answer)] });
            var max = _settings.Storage.MaxContextMessages;
            if (history.Count > max)
                history = history.Skip(history.Count - max).ToList();

            // автозаголовок: первое содержательное сообщение становится именем чата
            if (string.IsNullOrWhiteSpace(session.Title) || session.Title == "Новый чат")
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
}