namespace AITelegramBot;

public class BotSettings
{
    public string Token { get; set; } = "";
    public long[] Whitelist { get; set; } = [];
    public string SystemPrompt { get; set; } = "Ты — полезный ассистент. Отвечай кратко и по делу.";
    public bool DenyReplyEnabled { get; set; } = true;
}

public class LlamaSettings
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:9931";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public int TimeoutMinutes { get; set; } = 10;
}

public class ModelSupportSettings
{
    public bool Images { get; set; } = true;
    public bool Videos { get; set; } = false;
    public bool Audio { get; set; } = false;
}

public class StorageSettings
{
    public string DbPath { get; set; } = "data/chats.db";
    public string KeyPath { get; set; } = "data/encryption.key";
    public int MaxContextMessages { get; set; } = 20;
}

/// <summary>Одна модель в списке «Модели»: имя, адрес сервера, ключ и имя модели в API.</summary>
public class ModelEntry
{
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    /// <summary>API-ключ этого сервера (если пусто — Llama.ApiKey).</summary>
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Цена доступа к модели в звёздах Telegram. 0 = бесплатно.</summary>
    public int PriceStars { get; set; }
}

public class ModelsSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Показывать ещё и модели, которые вернул сервер (/v1/models).</summary>
    public bool AutoFromServer { get; set; } = true;
    public List<ModelEntry> List { get; set; } = [];
}

public class WelcomeSettings
{
    /// <summary>Текст приветствия (HTML). {name} заменяется на имя пользователя.</summary>
    public string Text { get; set; } = "";
    /// <summary>Путь к картинке (относительно каталога бота или абсолютный).</summary>
    public string PhotoPath { get; set; } = "";
    /// <summary>Или ссылка на картинку (http/https).</summary>
    public string PhotoUrl { get; set; } = "";
}

public class PromptPreset
{
    public string Name { get; set; } = "";
    public string Text { get; set; } = "";
}

public class PromptsSettings
{
    /// <summary>Разрешить пользователям менять системную роль.</summary>
    public bool AllowUserChange { get; set; } = true;
    public List<PromptPreset> Presets { get; set; } = [];
}

public class AdminSettings
{
    /// <summary>Telegram ID администраторов. Пусто = первый ID из белого списка.</summary>
    public long[] Ids { get; set; } = [];
    public bool AllowReboot { get; set; } = false;
    public string RebootCommand { get; set; } = "sudo -n systemctl reboot";
    public string ShutdownCommand { get; set; } = "sudo -n systemctl poweroff";
}

public class AccessSettings
{
    /// <summary>free | subscription | lifetime | whitelist | both | all</summary>
    public string Mode { get; set; } = "free";
    public int SubscriptionDays { get; set; } = 30;
    public int SubscriptionPrice { get; set; } = 100;
    public int LifetimePrice { get; set; } = 500;
    /// <summary>Цена покупки белого списка. 0 = как LifetimePrice.</summary>
    public int WhitelistPrice { get; set; } = 0;
    /// <summary>Показывать пункт «Доступ» в меню и принимать /buy.</summary>
    public bool ShowMenu { get; set; } = true;

    public string NormalizedMode => (Mode ?? "").Trim().ToLowerInvariant();
    public bool IsPaid => NormalizedMode is not ("" or "free" or "none" or "off");
    public bool SellsSubscription => NormalizedMode is "subscription" or "both" or "all";
    public bool SellsLifetime => NormalizedMode is "lifetime" or "both" or "all";
    /// <summary>Продаётся ли попадание в белый список (навсегда).</summary>
    public bool SellsWhitelist => NormalizedMode is "whitelist" or "all";

    public int EffectiveWhitelistPrice => WhitelistPrice > 0 ? WhitelistPrice : LifetimePrice;
}

public class GroupsSettings
{
    public bool Enabled { get; set; } = true;
    /// <summary>Отвечать только когда бота упомянули или ответили на его сообщение.</summary>
    public bool RequireMention { get; set; } = true;
    /// <summary>Не работать в группе, если добавивший бота сам без доступа.</summary>
    public bool RequireAllowedInviter { get; set; } = true;
    /// <summary>Задавать вопросы может только тот, у кого есть доступ.</summary>
    public bool OnlyAllowedCanAsk { get; set; } = true;
}

public class RandomChatterSettings
{
    public bool Enabled { get; set; } = true;
    public int MinMinutes { get; set; } = 120;
    public int MaxMinutes { get; set; } = 480;
    public int MaxPerDay { get; set; } = 3;
    public int ContextMessages { get; set; } = 8;
}

public class AdsSettings
{
    public bool Enabled { get; set; } = false;
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 8099;
    public string ApiKey { get; set; } = "";
}

/// <summary>
/// Канал: бот публикует посты (текст от модели и/или мемы из своей коллекции).
/// Управлять каналом может отдельная роль (не весь белый список).
/// </summary>
public class ChannelSettings
{
    /// <summary>Главный выключатель функции в конфиге.</summary>
    public bool Enabled { get; set; } = false;    /// <summary>Разрешать канал только тем, у кого есть доступ/подписка.</summary>
    public bool RequireSubscription { get; set; } = false;
    /// <summary>Автопостинг включён по умолчанию для новых каналов.</summary>
    public bool AutoPost { get; set; } = false;
    public int MinMinutes { get; set; } = 180;
    public int MaxMinutes { get; set; } = 720;
    public int MaxPerDay { get; set; } = 4;
    /// <summary>Вероятность, что пост будет мемом (0–100).</summary>
    public int MemeChance { get; set; } = 50;
    /// <summary>Разрешить текстовые посты от модели.</summary>
    public bool Texts { get; set; } = true;
    /// <summary>Разрешить мемы.</summary>
    public bool Memes { get; set; } = true;
    /// <summary>Системная роль для текстов в канале (можно менять из бота).</summary>
    public string Prompt { get; set; } =
        "Ты — автор Telegram-канала. Напиши один короткий живой пост до 500 символов. " +
        "Без приветствий, без пояснений, без markdown — только сам текст поста.";
    /// <summary>Каталог с файлами мемов (относительно каталога бота).</summary>
    public string MemesDir { get; set; } = "memes";
    /// <summary>Подпись к мему (пусто = без подписи).</summary>
    public string MemeCaption { get; set; } = "";
}

/// <summary>
/// Бета-функция: проекты и код в отдельной песочнице. По умолчанию выключена.
/// Бот может принять архив, распаковать его, определить тип проекта,
/// собрать/проверить и изменить файлы по просьбе пользователя.
/// </summary>
public class SandboxSettings
{
    /// <summary>Бета-функция выключена по умолчанию.</summary>
    public bool Enabled { get; set; } = false;
    /// <summary>Каталог, где живут песочницы (относительно каталога бота).</summary>
    public string RootDir { get; set; } = "sandbox";
    /// <summary>Максимальный размер архива, МБ (Telegram отдаёт ботам до 20 МБ).</summary>
    public int MaxUploadMB { get; set; } = 20;
    /// <summary>Максимальное число файлов в проекте.</summary>
    public int MaxFiles { get; set; } = 3000;
    /// <summary>Максимум символов исходников, которые уходят модели.</summary>
    public int MaxContextChars { get; set; } = 24000;
    /// <summary>Таймаут сборки/команды, минут.</summary>
    public int TimeoutMinutes { get; set; } = 5;
    /// <summary>
    /// Запускать обнаруженную команду сборки после правок.
    /// Сами команды выполняются в песочнице (bubblewrap, если установлен).
    /// </summary>
    public bool BuildAfterEdit { get; set; } = true;
    /// <summary>Разрешить сетевое окружение внутри песочницы (для npm/dotnet restore).</summary>
    public bool Network { get; set; } = false;
    /// <summary>Разрешить выполнять команды, которые предложила модель.</summary>
    public bool AllowModelCommands { get; set; } = false;
}

public class AppSettings
{
    public BotSettings Bot { get; set; } = new();
    public LlamaSettings Llama { get; set; } = new();
    public ModelSupportSettings ModelSupport { get; set; } = new();
    public StorageSettings Storage { get; set; } = new();
    public ModelsSettings Models { get; set; } = new();
    public WelcomeSettings Welcome { get; set; } = new();
    public PromptsSettings Prompts { get; set; } = new();
    public AdminSettings Admin { get; set; } = new();
    public AccessSettings Access { get; set; } = new();
    public GroupsSettings Groups { get; set; } = new();
    public RandomChatterSettings RandomChatter { get; set; } = new();
    public AdsSettings Ads { get; set; } = new();
    public ChannelSettings Channel { get; set; } = new();
    public SandboxSettings Sandbox { get; set; } = new();
}
