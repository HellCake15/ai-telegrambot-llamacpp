using System.Text.Json;
using System.Text.Json.Nodes;

namespace AITelegramBot;

/// <summary>
/// Мастер настройки: спрашивает токен, белый список и адрес llama.cpp,
/// затем сохраняет их в appsettings.local.json рядом с ботом.
/// Файл не попадает в git и перекрывает appsettings.json.
/// </summary>
public static class SetupWizard
{
    public static int Run(string baseDir)
    {
        var localPath = Path.Combine(baseDir, "appsettings.local.json");
        Console.WriteLine("🛠  Мастер настройки ai-telegram-bot");
        Console.WriteLine($"   Файл: {localPath}");
        Console.WriteLine("   Enter — оставить значение по умолчанию / текущее.\n");

        JsonObject root;
        if (File.Exists(localPath))
        {
            try
            {
                root = JsonNode.Parse(File.ReadAllText(localPath)) as JsonObject ?? new JsonObject();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"⚠️  Не удалось прочитать существующий файл ({ex.Message}), начну с чистого.");
                root = new JsonObject();
            }
        }
        else
        {
            root = new JsonObject();
        }

        var bot = Section(root, "Bot");
        var llama = Section(root, "Llama");
        var server = Section(root, "Server");

        // ── токен ──
        var token = Ask(
            "Токен бота от @BotFather",
            Str(bot["Token"]),
            required: true,
            validate: v => v.Contains(':') && v.Length > 20,
            error: "токен должен выглядеть как 123456789:AA...");

        // ── белый список ──
        var whitelist = AskLongList(
            "Telegram ID с доступом (через запятую, узнать у @userinfobot)",
            LongList(bot["Whitelist"]),
            required: true);

        // ── llama.cpp ──
        var baseUrl = Ask(
            "Адрес llama.cpp (OpenAI-совместимый API)",
            Str(llama["BaseUrl"]) is { Length: > 0 } current ? current : "http://127.0.0.1:9931",
            required: true,
            validate: v => v.StartsWith("http://") || v.StartsWith("https://"),
            error: "адрес должен начинаться с http:// или https://");

        var apiKey = Ask(
            "API-ключ llama.cpp (если сервер требует, иначе пусто)",
            Str(llama["ApiKey"]),
            required: false);

        // ── управление моделями ──
        var manage = AskBool(
            "Управлять моделями из Telegram (кнопка «Модели»)?",
            Bool(server["Enabled"]) ?? false);

        if (manage)
        {
            var mode = Ask(
                "Режим управления: local (бот и llama на одной машине) или ssh",
                Str(server["Mode"]) is { Length: > 0 } m ? m : "local",
                required: true,
                validate: v => v is "local" or "ssh",
                error: "допустимо только local или ssh");

            server["Enabled"] = true;
            server["Mode"] = mode;
            server["ScriptPath"] = Ask(
                "Путь к скрипту управления моделями на сервере",
                Str(server["ScriptPath"]) is { Length: > 0 } s ? s : "~/start_qwen4.sh",
                required: true);

            if (mode == "ssh")
            {
                server["Host"] = Ask("SSH-хост llama-сервера", Str(server["Host"]), required: true);
                server["User"] = Ask("SSH-пользователь", Str(server["User"]), required: true);
                server["Port"] = AskInt("SSH-порт", (int)(Int(server["Port"]) ?? 22));
                server["KeyPath"] = Ask(
                    "Путь к приватному SSH-ключу (пусто — системный ~/.ssh/id_*)",
                    Str(server["KeyPath"]),
                    required: false);
            }
        }
        else
        {
            server["Enabled"] = false;
        }

        // ── запись ──
        bot["Token"] = token;
        bot["Whitelist"] = new JsonArray(whitelist.Select(id => (JsonNode)JsonValue.Create(id)).ToArray());
        llama["BaseUrl"] = baseUrl;
        if (apiKey.Length > 0) llama["ApiKey"] = apiKey;
        else llama.Remove("ApiKey");

        var json = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(localPath, json);

        // на Linux файл с секретом не должен быть читаем всем
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(localPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // не критично
            }
        }

        Console.WriteLine($"\n✅ Сохранено: {localPath}");
        Console.WriteLine("   Запускай бота: ./ai-telegram-bot");
        return 0;
    }

    // ─────────────────────────── помощники ───────────────────────────

    private static JsonObject Section(JsonObject root, string name)
    {
        if (root[name] is JsonObject existing) return existing;
        var created = new JsonObject();
        root[name] = created;
        return created;
    }

    private static string? Str(JsonNode? node)
    {
        try { return node?.GetValue<string>(); }
        catch { return null; }
    }

    private static long? Int(JsonNode? node)
    {
        try { return node?.GetValue<long>(); }
        catch { return null; }
    }

    private static bool? Bool(JsonNode? node)
    {
        try { return node?.GetValue<bool>(); }
        catch { return null; }
    }

    private static long[] LongList(JsonNode? node)
    {
        if (node is not JsonArray array) return [];
        var result = new List<long>();
        foreach (var item in array)
        {
            var value = Int(item);
            if (value.HasValue) result.Add(value.Value);
        }
        return [.. result];
    }

    private static string Ask(string question, string? current, bool required, Func<string, bool>? validate = null, string? error = null)
    {
        var hint = string.IsNullOrEmpty(current) ? "" : $" [{current}]";
        while (true)
        {
            Console.Write($"{question}{hint}: ");
            var input = Console.ReadLine()?.Trim() ?? "";
            if (input.Length == 0)
            {
                if (!string.IsNullOrEmpty(current)) return current;
                if (!required) return "";
                Console.WriteLine("   ⚠️  Это поле обязательно.");
                continue;
            }
            if (validate is not null && !validate(input))
            {
                Console.WriteLine($"   ⚠️  {error ?? "некорректное значение"}");
                continue;
            }
            return input;
        }
    }

    private static long[] AskLongList(string question, long[] current, bool required)
    {
        var hint = current.Length == 0 ? "" : $" [{string.Join(", ", current)}]";
        while (true)
        {
            Console.Write($"{question}{hint}: ");
            var input = Console.ReadLine()?.Trim() ?? "";
            if (input.Length == 0)
            {
                if (current.Length > 0) return current;
                if (!required) return [];
                Console.WriteLine("   ⚠️  Нужен хотя бы один ID.");
                continue;
            }

            var ids = input
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => long.TryParse(s, out var id) ? id : (long?)null)
                .Where(id => id.HasValue)
                .Select(id => id!.Value)
                .ToArray();

            if (ids.Length == 0)
            {
                Console.WriteLine("   ⚠️  Не похоже на числовые ID.");
                continue;
            }
            return ids;
        }
    }

    private static bool AskBool(string question, bool current)
    {
        Console.Write($"{question} [{(current ? "Y/n" : "y/N")}]: ");
        var input = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(input)) return current;
        return input is "y" or "yes" or "д" or "да" or "1";
    }

    private static int AskInt(string question, int current)
    {
        while (true)
        {
            Console.Write($"{question} [{current}]: ");
            var input = Console.ReadLine()?.Trim() ?? "";
            if (input.Length == 0) return current;
            if (int.TryParse(input, out var value) && value > 0) return value;
            Console.WriteLine("   ⚠️  Введи положительное число.");
        }
    }
}
