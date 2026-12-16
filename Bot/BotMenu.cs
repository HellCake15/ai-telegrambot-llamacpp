using Telegram.Bot.Types.ReplyMarkups;

namespace AITelegramBot;

/// <summary>Inline-меню бота: красивые кнопки с callback-действиями.</summary>
public static class BotMenu
{
    public static InlineKeyboardMarkup MainMenu(bool admin = false, bool models = true, bool channels = false,
        bool code = false)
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

        if (channels)
            rows.Add([InlineKeyboardButton.WithCallbackData("📣 Канал", "menu:channels")]);
        if (code)
            rows.Add([InlineKeyboardButton.WithCallbackData("🧑‍💻 Код (бета)", "code:list")]);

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

    public static InlineKeyboardMarkup SettingsMenu(bool inGroup, bool randomEnabled, bool showAccess = true)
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
        };

        var last = new List<InlineKeyboardButton>();
        if (showAccess) last.Add(InlineKeyboardButton.WithCallbackData("🎟 Доступ", "menu:access"));
        last.Add(InlineKeyboardButton.WithCallbackData("◀️ Меню", "menu:refresh"));
        rows.Add([.. last]);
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
        [InlineKeyboardButton.WithCallbackData("🧠 Модели сервера", "admin:models")],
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

    // ─────────────────────────── модели сервера (админка) ───────────────────────────

    public sealed record ModelRow(string Key, string Name, int Price, bool Enabled, bool Manual);

    public static InlineKeyboardMarkup ServerModels(List<ModelRow> models) 
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var m in models)
        {
            var mark = m.Enabled ? "✅" : "⬜";
            var manual = m.Manual ? " ✍️" : "";
            var price = m.Price > 0 ? $" · {m.Price}⭐" : " · бесплатно";
            var name = m.Name.Length > 30 ? m.Name[..30] + "…" : m.Name;
            rows.Add([InlineKeyboardButton.WithCallbackData($"{mark} {name}{manual}{price}", $"sm:toggle:{m.Key}")]);
            rows.Add(
            [
                InlineKeyboardButton.WithCallbackData("✏️ Цена", $"sm:price:{m.Key}"),
                InlineKeyboardButton.WithCallbackData("🗑 Удалить", $"sm:del:{m.Key}"),
            ]);
        }
        rows.Add(
        [
            InlineKeyboardButton.WithCallbackData("🔄 Синхронизировать", "sm:sync"),
            InlineKeyboardButton.WithCallbackData("➕ Добавить", "sm:add"),
        ]);
        rows.Add([InlineKeyboardButton.WithCallbackData("◀️ Админка", "admin:stats")]);
        return new InlineKeyboardMarkup(rows);
    }

    // ─────────────────────────── канал ───────────────────────────

    public static InlineKeyboardMarkup ChannelsList(IReadOnlyList<ChannelInfo> channels)
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var ch in channels)
        {
            var auto = ch.AutoPost ? "▶️" : "⏸";
            var title = ch.Title.Length > 30 ? ch.Title[..30] + "…" : ch.Title;
            rows.Add([InlineKeyboardButton.WithCallbackData($"{auto} {title}", $"ch:panel:{ch.ChatId}")]);
        }
        rows.Add([InlineKeyboardButton.WithCallbackData("ℹ️ Как добавить канал", "ch:how")]);
        rows.Add([InlineKeyboardButton.WithCallbackData("◀️ Меню", "menu:refresh")]);
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup ChannelPanel(ChannelInfo ch)
    {
        var id = ch.ChatId;
        return new InlineKeyboardMarkup(
        [
            [Toggle("🤖 Автопост", ch.AutoPost, $"ch:t:a:{id}")],
            [
                Toggle("🖼 Мемы", ch.Memes, $"ch:t:m:{id}"),
                Toggle("📝 Тексты", ch.Texts, $"ch:t:t:{id}"),
            ],
            [
                InlineKeyboardButton.WithCallbackData("📤 Пост сейчас", $"ch:now:{id}"),
                InlineKeyboardButton.WithCallbackData("😂 Мем сейчас", $"ch:nowm:{id}"),
            ],
            [
                InlineKeyboardButton.WithCallbackData("🎭 Роль", "ch:set:prompt"),
                InlineKeyboardButton.WithCallbackData("💡 Тема", "ch:set:topic"),
            ],
            [InlineKeyboardButton.WithCallbackData("✍️ Подпись к мему", "ch:set:caption")],
            [
                InlineKeyboardButton.WithCallbackData($"😂 Мемы ({ch.PostCount})", "ch:memes"),
                InlineKeyboardButton.WithCallbackData("👥 Редакторы", "ch:editors"),
            ],
            [InlineKeyboardButton.WithCallbackData("🗑 Отключить канал", $"ch:del:{id}")],
            [InlineKeyboardButton.WithCallbackData("◀️ Каналы", "menu:channels")],
        ]);
    }

    private static InlineKeyboardButton Toggle(string name, bool on, string data) =>
        InlineKeyboardButton.WithCallbackData($"{name}: {(on ? "вкл" : "выкл")}", data);

    public static InlineKeyboardMarkup ChannelMemes(IReadOnlyList<MemeInfo> memes)
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var m in memes)
        {
            var caption = string.IsNullOrWhiteSpace(m.Caption) ? Path.GetFileName(m.File) : m.Caption!;
            if (caption.Length > 30) caption = caption[..30] + "…";
            rows.Add([InlineKeyboardButton.WithCallbackData($"🗑 {caption}", $"ch:mdel:{m.Id}")]);
        }
        rows.Add([InlineKeyboardButton.WithCallbackData("ℹ️ Как добавить мем", "ch:howmeme")]);
        rows.Add([InlineKeyboardButton.WithCallbackData("◀️ Назад", "menu:channels")]);
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup ChannelEditors(IReadOnlyList<long> editors)
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var id in editors)
            rows.Add([InlineKeyboardButton.WithCallbackData($"❌ {id}", $"ch:eddel:{id}")]);
        rows.Add([InlineKeyboardButton.WithCallbackData("➕ Добавить редактора", "ch:edadd")]);
        rows.Add([InlineKeyboardButton.WithCallbackData("◀️ Назад", "menu:channels")]);
        return new InlineKeyboardMarkup(rows);
    }

    // ─────────────────────────── код/проекты (бета) ───────────────────────────

    public static InlineKeyboardMarkup CodeProjects(IReadOnlyList<CodeProjectInfo> projects)
    {
        var rows = new List<InlineKeyboardButton[]>();
        foreach (var p in projects)
        {
            var name = p.Name.Length > 32 ? p.Name[..32] + "…" : p.Name;
            rows.Add([InlineKeyboardButton.WithCallbackData($"📁 {name}", $"code:panel:{p.Id}")]);
        }
        rows.Add([InlineKeyboardButton.WithCallbackData("➕ Новый проект", "code:new")]);
        rows.Add([InlineKeyboardButton.WithCallbackData("◀️ Меню", "menu:refresh")]);
        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup CodeProjectPanel(CodeProjectInfo project)
    {
        var id = project.Id;
        return new InlineKeyboardMarkup(
        [
            [InlineKeyboardButton.WithCallbackData("🤖 Создать / изменить", $"code:edit:{id}")],
            [
                InlineKeyboardButton.WithCallbackData("🔨 Собрать", $"code:build:{id}"),
                InlineKeyboardButton.WithCallbackData("📂 Файлы", $"code:files:{id}"),
            ],
            [InlineKeyboardButton.WithCallbackData("🗑 Удалить проект", $"code:del:{id}")],
            [InlineKeyboardButton.WithCallbackData("◀️ Проекты", "code:list")],
        ]);
    }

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
        /channel — канал: автопост, мемы, роль (если включено)
        /code — проекты и песочница (бета, если включено)
        /model — информация о текущей модели
        /help — эта справка

        <b>В группах:</b> упомяни меня через @ или ответь на моё сообщение.
        В настройках группы можно включить случайные реплики.

        💡 Кнопки ниже — то же самое, что и команды.
        """;
}
