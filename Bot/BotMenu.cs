using Telegram.Bot.Types.ReplyMarkups;

namespace AITelegramBot;

/// <summary>Inline-меню бота: красивые кнопки с callback-действиями.</summary>
public static class BotMenu
{
    public static InlineKeyboardMarkup MainMenu() => new InlineKeyboardMarkup(
        [
            [
                InlineKeyboardButton.WithCallbackData("🧹 Новый чат", "menu:new"),
                InlineKeyboardButton.WithCallbackData("💬 Мои чаты", "menu:chats"),
            ],
            [
                InlineKeyboardButton.WithCallbackData("🧠 Модели", "menu:models"),
                InlineKeyboardButton.WithCallbackData("ℹ️ О модели", "menu:model"),
            ],
            [
                InlineKeyboardButton.WithCallbackData("❓ Помощь", "menu:help"),
                InlineKeyboardButton.WithCallbackData("🔄 Обновить", "menu:refresh"),
            ],
        ]);

    /// <summary>Список моделей на сервере: нажатие переключает модель.</summary>
    public static InlineKeyboardMarkup ModelsList(IEnumerable<RemoteModel> models)
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var m in models)
        {
            var mark = m.Current ? "✅ " : "";
            var eye = m.Vision ? " 👁" : "";
            var name = m.Name.Length > 30 ? m.Name[..30] + "…" : m.Name;
            rows.Add([InlineKeyboardButton.WithCallbackData($"{mark}{name}{eye}", $"model:use:{m.Id}")]);
        }
        rows.Add([InlineKeyboardButton.WithCallbackData("🔄 Обновить список", "menu:models")]);
        return new InlineKeyboardMarkup(rows);
    }

    /// <summary>Список чатов-сессий: каждая кнопка переключает чат, активный помечен.</summary>
    public static InlineKeyboardMarkup ChatsList(IEnumerable<ChatSessionInfo> sessions, long activeId)
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var s in sessions)
        {
            var mark = s.Id == activeId ? "🔘 " : "   ";
            var title = s.Title.Length > 28 ? s.Title[..28] + "…" : s.Title;
            rows.Add([InlineKeyboardButton.WithCallbackData($"{mark} {title}", $"sess:sel:{s.Id}")]);
        }
        rows.Add(
        [
            InlineKeyboardButton.WithCallbackData("➕ Новый чат", "menu:new"),
            InlineKeyboardButton.WithCallbackData("🔄", "menu:chats"),
        ]);
        return new InlineKeyboardMarkup(rows);
    }

    /// <summary>Подтверждение удаления чата.</summary>
    public static InlineKeyboardMarkup DeleteConfirm(long sessionId) => new InlineKeyboardMarkup(
        [
            [
                InlineKeyboardButton.WithCallbackData("🗑 Удалить", $"sess:delok:{sessionId}"),
                InlineKeyboardButton.WithCallbackData("↩️ Отмена", "menu:chats"),
            ],
        ]);

    public static string HelpText() =>
        """
        🤖 <b>Как со мной общаться</b>

        • Просто пиши текст — я передаю его нейросети и помню контекст диалога.
        • 💬 <b>Чаты</b> — веди несколько независимых диалогов и переключайся между ними.
          У каждого чата своё имя (можно переименовать) и своя история.
        • 🖼 Фото и стикеры — отправляю модели как картинку (если модель их поддерживает).
        • 🎞 GIF и 🎬 видео — разбираю на несколько кадров и отправляю модели.
        • 🎤 Голосовые — отправляются, если модель принимает аудио.
        • История хранится в зашифрованном виде (AES-256).

        <b>Команды:</b>
        /start — главное меню
        /new — новый чат (чистая история)
        /chats — список чатов (переключить / переименовать / удалить)
        /models — выбрать модель на сервере (переключение на лету)
        /model — информация о текущей модели
        /help — эта справка

        💡 Кнопки ниже — то же самое, что и команды.
        """;
}