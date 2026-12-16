using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace AITelegramBot;

public static class Program
{
    public const string Version = "1.3.0";

    // Telegram-токен: <цифры>:<35+ символов>
    private static readonly Regex TokenRegex = new(@"^\d{6,}:[A-Za-z0-9_-]{30,}$", RegexOptions.Compiled);

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var baseDir = AppContext.BaseDirectory;

        // ── служебные команды ──
        if (args.Length >= 1)
        {
            switch (args[0])
            {
                case "--help" or "-h" or "help":
                    PrintUsage();
                    return 0;
                case "--version" or "-v" or "version":
                    Console.WriteLine($"ai-telegram-bot {Version}");
                    return 0;
                case "--setup" or "setup":
                    return SetupWizard.Run(baseDir);
            }
        }

        // ── конфигурация ──
        // appsettings.json — шаблон (в репозитории, без секретов)
        // appsettings.local.json — твои личные настройки (создаётся --setup, в git не попадает)
        var settings = LoadSettings(baseDir);
        ApplyEnvironmentOverrides(settings);
        ResolveStoragePaths(settings, baseDir);

        if (!ValidateSettings(settings))
            return 2;

        // ── диагностика: статистика машины и llama.cpp ──
        if (args.Length >= 1 && args[0] == "--test-stats")
        {
            var stats = await new AdminService(settings.Admin, settings.Llama,
                new LlamaClient(settings.Llama)).GetStatsAsync();
            Console.WriteLine(stats);
            return 0;
        }

        // ── диагностика: прогнать фото через тот же путь, что и в бою ──
        if (args.Length >= 2 && args[0] == "--test-photo")
        {
            var testBot = new TelegramBotClient(settings.Bot.Token);
            var testMedia = new MediaService(testBot);
            var testLlama = new LlamaClient(settings.Llama);
            var sizes = new[] { new PhotoSize { FileId = args[1], FileUniqueId = "test", Width = 100, Height = 100 } };
            var url = await testMedia.PhotoToDataUrlAsync(sizes, default);
            Console.WriteLine($"✅ фото скачано и сконвертировано: data-url {url.Length} символов");
            var answer = await testLlama.CompleteAsync(
            [
                new() { Role = "system", Parts = [MessagePart.FromText("Отвечай кратко.")] },
                new()
                {
                    Role = "user",
                    Parts =
                    [
                        MessagePart.FromText("Что на картинке? Опиши коротко: цвет и форма."),
                        new MessagePart { ImageUrl = url },
                    ],
                },
            ], default);
            Console.WriteLine($"🧠 ОТВЕТ МОДЕЛИ: {answer}");
            return 0;
        }

        // ── диагностика: извлечь кадры из локального видеофайла ──
        if (args.Length >= 2 && args[0] == "--test-video")
        {
            var frames = await MediaService.FramesFromFileAsync(args[1], 4, default);
            Console.WriteLine($"🎬 кадров получено: {frames.Count}");
            foreach (var frame in frames)
                Console.WriteLine($"   {frame.Length / 1024} КБ data-url");
            return frames.Count > 0 ? 0 : 1;
        }

        // ── сервисы ──
        var crypto = new EncryptionService(settings.Storage.KeyPath);
        var store = new ChatStore(settings.Storage, crypto);
        var llama = new LlamaClient(settings.Llama);
        var catalog = new ModelCatalog(settings, llama, store);
        var admin = new AdminService(settings.Admin, settings.Llama, llama);

        var botClient = new TelegramBotClient(settings.Bot.Token);
        var media = new MediaService(botClient);
        var channels = new ChannelService(botClient, store, llama, settings);
        var sandbox = new SandboxService(botClient, store, llama, settings);
        var router = new UpdateRouter(botClient, llama, store, media, catalog, admin, channels, sandbox, settings);

        // уточняем, поддерживает ли загруженная модель картинки
        var vision = await llama.SupportsImagesAsync();
        if (vision.HasValue) router.SetModelVision(vision.Value);

        // ── проверка соединения ──
        var me = await botClient.GetMe();
        router.SetBotIdentity(me.Id, me.Username);
        Console.WriteLine($"✅ Бот @{me.Username} запущен. ID в белом списке: {settings.Bot.Whitelist.Length} шт.");
        Console.WriteLine($"🧠 llama.cpp: {settings.Llama.BaseUrl}");
        var model = await llama.GetModelInfoAsync();
        Console.WriteLine(model is null
            ? "⚠️ Сервер llama.cpp пока не отвечает (бот всё равно работает)."
            : $"🧠 Модель: {model}");
        Console.WriteLine($"⭐ Доступ: {(settings.Access.IsPaid ? settings.Access.NormalizedMode : "free")}" +
                          (settings.Access.IsPaid ? $", подписка {settings.Access.SubscriptionDays} дн." : ""));
        Console.WriteLine($"👑 Админов: {(settings.Admin.Ids.Length > 0 ? settings.Admin.Ids.Length : 1)}");

        // гарантированный long-polling (убираем webhook, если кто-то ставил)
        await botClient.DeleteWebhook();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        // рекламный API и фоновые сервисы
        var ads = new AdsServer(settings.Ads, botClient, store);
        ads.Start(cts.Token);
        _ = new RandomChatterService(botClient, store, llama, settings).RunAsync(cts.Token);
        _ = new ModelSyncService(catalog, settings).RunAsync(cts.Token);
        _ = channels.RunAsync(cts.Token);

        var receiverOptions = new ReceiverOptions
        {
            AllowedUpdates =
            [
                UpdateType.Message,
                UpdateType.CallbackQuery,
                UpdateType.PreCheckoutQuery,
                UpdateType.MyChatMember,
            ],
            DropPendingUpdates = true,
        };

        // Обновления обрабатываем параллельно: пока модель думает над длинным
        // ответом в одном чате, бот продолжает принимать сообщения из других.
        using var updateSlots = new SemaphoreSlim(8, 8);

        botClient.StartReceiving(
            updateHandler: (bot, update, ct) =>
            {
                // возвращаем управление сразу, чтобы polling не ждал генерацию
                _ = HandleUpdateSafeAsync(router, update, ct, updateSlots);
                return Task.CompletedTask;
            },
            errorHandler: (bot, ex, ct) =>
            {
                Console.WriteLine($"Ошибка polling: {ex.Message}");
                return Task.CompletedTask;
            },
            receiverOptions: receiverOptions,
            cancellationToken: cts.Token);

        Console.WriteLine("⏳ Ожидаю сообщения… (Ctrl+C — остановка)");
        await Task.Delay(Timeout.Infinite, cts.Token);
        return 0;
    }

    /// <summary>
    /// Обрабатывает обновление в фоне. Ограничиваем число одновременных задач,
    /// чтобы не заваливать llama.cpp, и ловим все исключения — polling не должен падать.
    /// </summary>
    private static async Task HandleUpdateSafeAsync(UpdateRouter router, Update update,
        CancellationToken ct, SemaphoreSlim slots)
    {
        try
        {
            await slots.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            await router.HandleUpdateAsync(update, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // останавливаемся — штатное завершение
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Ошибка обновления: {ex}");
        }
        finally
        {
            slots.Release();
        }
    }

    // ─────────────────────────── конфигурация ───────────────────────────

    private static AppSettings LoadSettings(string baseDir)
    {
        var config = new ConfigurationBuilder()
            .SetBasePath(baseDir)
            .AddJsonFile("appsettings.json", optional: true)
            .AddJsonFile("appsettings.local.json", optional: true)
            .Build();

        var settings = new AppSettings();
        config.GetSection("Bot").Bind(settings.Bot);
        config.GetSection("Llama").Bind(settings.Llama);
        config.GetSection("ModelSupport").Bind(settings.ModelSupport);
        config.GetSection("Storage").Bind(settings.Storage);
        config.GetSection("Models").Bind(settings.Models);
        config.GetSection("Welcome").Bind(settings.Welcome);
        config.GetSection("Prompts").Bind(settings.Prompts);
        config.GetSection("Admin").Bind(settings.Admin);
        config.GetSection("Access").Bind(settings.Access);
        config.GetSection("Groups").Bind(settings.Groups);
        config.GetSection("RandomChatter").Bind(settings.RandomChatter);
        config.GetSection("Ads").Bind(settings.Ads);
        return settings;
    }

    /// <summary>Переменные окружения важнее файлов (удобно для systemd/Docker).</summary>
    private static void ApplyEnvironmentOverrides(AppSettings settings)
    {
        string? Env(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        if (Env("TELEGRAM_BOT_TOKEN") is { } token)
            settings.Bot.Token = token;

        if (Env("TELEGRAM_WHITELIST") is { } whitelist)
        {
            var ids = whitelist
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => long.TryParse(s, out var id) ? id : (long?)null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToArray();
            if (ids.Length > 0) settings.Bot.Whitelist = ids;
        }

        if (Env("LLAMA_BASE_URL") is { } url)
            settings.Llama.BaseUrl = url;

        if (Env("LLAMA_API_KEY") is { } apiKey)
            settings.Llama.ApiKey = apiKey;

        if (Env("TELEGRAM_ADMIN_IDS") is { } admins)
        {
            var ids = admins
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => long.TryParse(s, out var id) ? id : (long?)null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToArray();
            if (ids.Length > 0) settings.Admin.Ids = ids;
        }

        if (Env("ADS_API_KEY") is { } adsKey)
            settings.Ads.ApiKey = adsKey;
    }

    /// <summary>Относительные пути в конфиге считаем от каталога бота, а не от текущей папки.</summary>
    private static void ResolveStoragePaths(AppSettings settings, string baseDir)
    {
        if (!string.IsNullOrWhiteSpace(settings.Storage.DbPath) && !Path.IsPathRooted(settings.Storage.DbPath))
            settings.Storage.DbPath = Path.Combine(baseDir, settings.Storage.DbPath);

        if (!string.IsNullOrWhiteSpace(settings.Storage.KeyPath) && !Path.IsPathRooted(settings.Storage.KeyPath))
            settings.Storage.KeyPath = Path.Combine(baseDir, settings.Storage.KeyPath);
    }

    private static bool ValidateSettings(AppSettings settings)
    {
        var token = settings.Bot.Token?.Trim() ?? "";
        if (token.Length == 0 || token.StartsWith("ВСТАВЬ") || token.Contains(' '))
        {
            Console.WriteLine("❌ Токен бота не задан.\n");
            Console.WriteLine("Задай его любым способом:");
            Console.WriteLine("  1) мастер настройки:            ./ai-telegram-bot --setup");
            Console.WriteLine("  2) файл appsettings.local.json рядом с ботом:");
            Console.WriteLine("       { \"Bot\": { \"Token\": \"123456789:AA...\", \"Whitelist\": [ 123456789 ] } }");
            Console.WriteLine("  3) переменные окружения:        TELEGRAM_BOT_TOKEN=... TELEGRAM_WHITELIST=123456789");
            Console.WriteLine("\nТокен выдаёт @BotFather, свой Telegram ID можно узнать у @userinfobot.");
            return false;
        }

        if (!TokenRegex.IsMatch(token))
        {
            Console.WriteLine("❌ Токен выглядит некорректно (ожидается формат 123456789:AA...).");
            Console.WriteLine("   Проверь значение в appsettings.local.json или TELEGRAM_BOT_TOKEN.");
            return false;
        }

        if (settings.Bot.Whitelist.Length == 0)
        {
            Console.WriteLine("❌ Белый список пуст — бот не будет отвечать никому.");
            Console.WriteLine("   Добавь свой Telegram ID (узнать: @userinfobot) в Bot.Whitelist");
            Console.WriteLine("   или в переменную TELEGRAM_WHITELIST=123456789,111222333.");
            return false;
        }

        return true;
    }

    private static void PrintUsage()
    {
        Console.WriteLine($"""
            ai-telegram-bot {Version} — Telegram-бот с локальной llama.cpp

            Использование:
              ai-telegram-bot                 запустить бота
              ai-telegram-bot --setup         мастер настройки (создаст appsettings.local.json)
              ai-telegram-bot --test-photo <file_id>   прогнать фото через модель
              ai-telegram-bot --test-video <путь>      извлечь кадры из видеофайла
              ai-telegram-bot --test-stats             статистика машины и llama.cpp
              ai-telegram-bot --version       версия
              ai-telegram-bot --help          эта справка

            Настройка без файлов (переменные окружения):
              TELEGRAM_BOT_TOKEN, TELEGRAM_WHITELIST, LLAMA_BASE_URL, LLAMA_API_KEY

            Подробная инструкция — в README.md.
            """);
    }
}
