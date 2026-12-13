using Telegram.Bot.Types.ReplyMarkups;

namespace AITelegramBot;

/// <summary>Inline-меню бота: красивые кнопки с callback-действиями.</summary>
public static class BotMenu
{
    public static InlineKeyboardMarkup MainMenu(bool admin = false, bool models = true)
    {
        var rows = new List<InlineKeyboardButton[]>
        {
            new InlineKeyboardButton[]
            {
                InlineKeyboardButton.WithCallbackData("🧹 Новый чат", "menu:new"),
                InlineKeyboardButton.WithCallbackData("💬 Мои чаты", "menu:chats"),
            },
        };

        var second = new List<InlineKeyboardButton>();
        if (models) second.Add(InlineKeyboardButton.WithCallbackData("🧠 Модели", "menu:models"));
        second.Add(InlineKeyboardButton.WithCallbackData("🎭 Роль", "menu:prompt"));
        second.Add(InlineKeyboardButton.WithCallbackData("⚙️ Настройки", "menu:settings"));
        rows.Add([.. second]);

        rows.Add(
        [
            InlineKeyboardButton.WithCallbackData("ℹ️ О модели", "menu:model"),
            InlineKeyboardButton.WithCallbackData("❓ Помощь", "menu:help"),
        ]);
        rows.Add([InlineKeyboardButton.WithCallbackData("🔄 Обновить", "menu:refresh")]);

        if (admin)
            rows.Add([InlineKeyboardButton.WithCallbackData("🛠 Админка", "menu:admin")]);

        return new InlineKeyboardMarkup(rows);
    }

    /// <summary>Список моделей: нажатие выбирает модель для пользователя/чата.</summary>
    public static InlineKeyboardMarkup ModelsList(IEnumerable<ModelOption> models, string? currentKey)
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var m in models)
        {
            var mark = m.Key == currentKey ? "✅ " : "";
            var price = m.PriceStars > 0 ? $" · {m.PriceStars} ⭐" : "";
            var name = m.Name.Length > 34 ? m.Name[..34] + "…" : m.Name;
            rows.Add([InlineKeyboardButton.WithCallbackData($"{mark}{name}{price}", $"model:{m.Key}")]);
        }
        rows.Add([InlineKeyboardButton.WithCallbackData("🌐 По умолчанию", "model:default")]);
        rows.Add([InlineKeyboardButton.WithCallbackData("◀️ Назад", "menu:settings")]);
        return new InlineKeyboardMarkup(rows);
    }

    /// <summary>Готовые системные роли + своя роль.</summary>
    public static InlineKeyboardMarkup PromptsList(IReadOnlyList<PromptPreset> presets, bool allowCustom)
    {
        var rows = new List<InlineKeyboardButton[]>();
        for (int i = 0; i < presets.Count; i++)
        {
            var name = presets[i].Name.Length > 40 ? presets[i].Name[..40] + "…" : presets[i].Name;
            rows.Add([InlineKeyboardButton.WithCallbackData($"🎭 {name}", $"prompt:{i}")]);
        }
        if (allowCustom)
            rows.Add([InlineKeyboardButton.WithCallbackData("✍️ Своя роль", "prompt:custom")]);
        rows.Add(
        [
            InlineKeyboardButton.WithCallbackData("♻️ Сбросить", "prompt:reset"),
            InlineKeyboardButton.WithCallbackData("◀️ Назад", "menu:settings"),
        ]);
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup SettingsMenu(bool inGroup, bool randomEnabled)
    {
        var rows = new List<InlineKeyboardButton[]>
        {
            new InlineKeyboardButton[]
            {
                InlineKeyboardButton.WithCallbackData("🎭 Системная роль", "menu:prompt"),
                InlineKeyboardButton.WithCallbackData("🧠 Модель", "menu:models"),
            },
            new InlineKeyboardButton[]
            {
                InlineKeyboardButton.WithCallbackData(
                    randomEnabled ? "🔁 Рандом в группе: вкл" : "🔁 Рандом в группе: выкл",
                    "random:toggle"),
            },
            new InlineKeyboardButton[]
            {
                InlineKeyboardButton.WithCallbackData("🎟 Доступ", "menu:access"),
                InlineKeyboardButton.WithCallbackData("◀️ Меню", "menu:refresh"),
            },
        };
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup AccessMenu(AccessSettings access, bool showBack = true)
    {
        var rows = new List<InlineKeyboardButton[]>();
        if (access.SellsSubscription)
            rows.Add([InlineKeyboardButton.WithCallbackData(
                $"⭐ Подписка на {access.SubscriptionDays} дн. — {access.SubscriptionPrice} ⭐", "buy:sub")]);
        if (access.SellsLifetime)
            rows.Add([InlineKeyboardButton.WithCallbackData(
                $"⭐ Доступ навсегда — {access.LifetimePrice} ⭐", "buy:life")]);
        if (access.SellsWhitelist)
            rows.Add([InlineKeyboardButton.WithCallbackData(
                $"⭐ Белый список (навсегда) — {access.EffectiveWhitelistPrice} ⭐", "buy:wl")]);
        if (showBack)
            rows.Add([InlineKeyboardButton.WithCallbackData("◀️ Назад", "menu:settings")]);
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup AdminMenu() => new(
    [
        [InlineKeyboardButton.WithCallbackData("🔄 Обновить", "admin:stats")],
        [
            InlineKeyboardButton.WithCallbackData("♻️ Перезагрузить", "admin:power:reboot"),
            InlineKeyboardButton.WithCallbackData("⛔ Выключить", "admin:power:shutdown"),
        ],
        [InlineKeyboardButton.WithCallbackData("📣 Рассылка в группы", "admin:ad")],
        [InlineKeyboardButton.WithCallbackData("◀️ Меню", "menu:refresh")],
    ]);

    public static InlineKeyboardMarkup PowerConfirm(bool reboot) => new(
    [
        [InlineKeyboardButton.WithCallbackData(
            reboot ? "✅ Да, перезагрузить" : "✅ Да, выключить",
            reboot ? "admin:power:ok:reboot" : "admin:power:ok:shutdown")],
        [InlineKeyboardButton.WithCallbackData("↩️ Отмена", "admin:stats")],
    ]);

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
    public static InlineKeyboardMarkup DeleteConfirm(long sessionId) => new(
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
        • 🧠 <b>Модели</b> — выбери модель из списка (если настроено несколько).
        • 🎭 <b>Роль</b> — системная роль: готовые пресеты или своя.
        • История хранится в зашифрованном виде (AES-256).

        <b>Команды:</b>
        /start — главное меню
        /new — новый чат (чистая история)
        /chats — список чатов (переключить / переименовать / удалить)
        /models — выбрать модель
        /role — сменить системную роль
        /settings — настройки
        /buy — оплатить доступ звёздами
        /model — информация о текущей модели
        /help — эта справка

        <b>В группах:</b> упомяни меня через @ или ответь на моё сообщение.
        В настройках группы можно включить случайные реплики.

        💡 Кнопки ниже — то же самое, что и команды.
        """;
}
