using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Telegram.Bot;

namespace AITelegramBot;

/// <summary>Итог выполнения команды в песочнице.</summary>
public sealed record CommandResult(int ExitCode, bool TimedOut, string Output);

/// <summary>Правка одного файла от модели.</summary>
public sealed class CodeEdit
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("delete")] public bool Delete { get; set; }
}

/// <summary>Ответ модели на просьбу «создай/измени проект».</summary>
public sealed class CodePlan
{
    [JsonPropertyName("summary")] public string Summary { get; set; } = "";
    [JsonPropertyName("files")] public List<CodeEdit> Files { get; set; } = [];
    [JsonPropertyName("commands")] public List<string> Commands { get; set; } = [];
}

/// <summary>
/// Бета-функция: песочница для проектов и кода. Бот принимает архив,
/// распаковывает его, определяет тип проекта, собирает и меняет файлы по просьбе.
/// Всё живёт в отдельном каталоге Sandbox.RootDir, файлы за его пределы не пускаются.
/// </summary>
public sealed class SandboxService(
    ITelegramBotClient bot, ChatStore store, LlamaClient llama, AppSettings settings)
{
    private readonly ITelegramBotClient _bot = bot;
    private readonly ChatStore _store = store;
    private readonly LlamaClient _llama = llama;
    private readonly AppSettings _settings = settings;

    public bool Enabled => _settings.Sandbox.Enabled;

    // один проход модели на проект одновременно
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, SemaphoreSlim> _locks = new();

    private static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".7z", ".rar",
    };

    public static bool IsArchive(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var lower = fileName.ToLowerInvariant();
        if (lower.EndsWith(".tar.gz") || lower.EndsWith(".tar.bz2") || lower.EndsWith(".tar.xz"))
            return true;
        return ArchiveExtensions.Contains(Path.GetExtension(fileName));
    }

    private string Root()
    {
        var dir = string.IsNullOrWhiteSpace(_settings.Sandbox.RootDir)
            ? "sandbox"
            : _settings.Sandbox.RootDir;
        var full = Path.IsPathRooted(dir) ? dir : Path.GetFullPath(dir);
        Directory.CreateDirectory(full);
        return full;
    }

    private string ProjectDir(CodeProjectInfo project) => Path.GetFullPath(project.Path);

    /// <summary>Создаёт пустой проект (без архива).</summary>
    public async Task<CodeProjectInfo> CreateEmptyAsync(long chatId, string name, CancellationToken ct = default)
    {
        var safeName = SafeName(name);
        var dir = Path.Combine(Root(), $"{chatId}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{safeName}");
        Directory.CreateDirectory(dir);
        return await _store.CreateCodeProjectAsync(chatId, safeName, dir, "unknown", ct);
    }

    /// <summary>Распаковывает архив в новый проект и определяет тип.</summary>
    public async Task<CodeProjectInfo> CreateFromArchiveAsync(long chatId, string archivePath, string originalName,
        CancellationToken ct = default)
    {
        var safeName = SafeName(Path.GetFileNameWithoutExtension(originalName));
        var dir = Path.Combine(Root(), $"{chatId}_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{safeName}");
        Directory.CreateDirectory(dir);

        await ExtractAsync(archivePath, dir, ct);

        // если в архиве одна корневая папка — поднимаем её содержимое наверх
        dir = CollapseSingleRoot(dir);

        var (kind, _) = DetectProject(dir);
        var project = await _store.CreateCodeProjectAsync(chatId, safeName, dir, kind, ct);
        return project;
    }

    private static string CollapseSingleRoot(string dir)
    {
        try
        {
            var entries = Directory.GetFileSystemEntries(dir);
            if (entries.Length == 1 && Directory.Exists(entries[0]))
            {
                var inner = Directory.GetFileSystemEntries(entries[0]);
                if (inner.Length > 0) return entries[0];
            }
        }
        catch { /* оставляем как есть */ }
        return dir;
    }

    // ─────────────────────────── распаковка ───────────────────────────

    private async Task ExtractAsync(string archive, string dir, CancellationToken ct)
    {
        var name = archive.ToLowerInvariant();

        if (name.EndsWith(".zip"))
        {
            using var zip = ZipFile.OpenRead(archive);
            var root = Path.GetFullPath(dir) + Path.DirectorySeparatorChar;
            foreach (var entry in zip.Entries)
            {
                var target = Path.GetFullPath(Path.Combine(dir, entry.FullName));
                if (!target.StartsWith(root, StringComparison.Ordinal)) continue; // zip-slip
                if (entry.FullName.EndsWith('/') || string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
            return;
        }

        if (name.EndsWith(".tar") || name.EndsWith(".tar.gz") || name.EndsWith(".tgz")
            || name.EndsWith(".tar.bz2") || name.EndsWith(".tar.xz") || name.EndsWith(".tbz2")
            || name.EndsWith(".txz"))
        {
            var result = await RunProcessAsync("tar", ["-xf", archive, "-C", dir], dir,
                TimeSpan.FromMinutes(5), ct);
            if (result.ExitCode != 0)
                throw new InvalidOperationException("tar: " + Tail(result.Output, 500));
            return;
        }

        if (name.EndsWith(".7z") || name.EndsWith(".rar"))
        {
            CommandResult result;
            if (name.EndsWith(".rar"))
            {
                result = await RunProcessAsync("unrar", ["x", "-y", archive, dir + Path.DirectorySeparatorChar],
                    dir, TimeSpan.FromMinutes(5), ct);
            }
            else
            {
                result = await RunProcessAsync("7z", ["x", "-y", archive, "-o" + dir],
                    dir, TimeSpan.FromMinutes(5), ct);
            }
            if (result.ExitCode != 0)
                throw new InvalidOperationException((name.EndsWith(".rar") ? "unrar" : "7z") +
                                                    ": " + Tail(result.Output, 500));
            return;
        }

        throw new InvalidOperationException("Неизвестный формат архива.");
    }

    // ─────────────────────────── определение типа проекта ───────────────────────────

    public static (string Kind, string? BuildCommand) DetectProject(string dir)
    {
        bool Has(string pattern) => Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly).Any();
        bool HasFile(string name) => File.Exists(Path.Combine(dir, name));

        if (Has("*.sln") || Has("*.csproj"))
            return ("dotnet", "dotnet build -nologo -v q");
        if (HasFile("package.json"))
            return ("node", "npm install --no-audit --no-fund && npm run build --if-present");
        if (HasFile("pyproject.toml") || HasFile("requirements.txt") || HasFile("setup.py"))
            return ("python", "python3 -m compileall -q .");
        if (HasFile("Cargo.toml"))
            return ("rust", "cargo build");
        if (HasFile("go.mod"))
            return ("go", "go build ./...");
        if (HasFile("pom.xml"))
            return ("java", "mvn -q -DskipTests package");
        if (HasFile("build.gradle") || HasFile("build.gradle.kts"))
            return ("gradle", "gradle build -x test");
        if (HasFile("CMakeLists.txt"))
            return ("cmake", "cmake -S . -B build && cmake --build build");
        if (HasFile("Makefile") || HasFile("makefile"))
            return ("make", "make");
        if (HasFile("index.html"))
            return ("web", null);
        return ("unknown", null);
    }

    public static string KindLabel(string? kind) => kind switch
    {
        "dotnet" => ".NET (C#)",
        "node" => "Node.js / JavaScript",
        "python" => "Python",
        "rust" => "Rust",
        "go" => "Go",
        "java" => "Java (Maven)",
        "gradle" => "Java/Kotlin (Gradle)",
        "cmake" => "C/C++ (CMake)",
        "make" => "Makefile",
        "web" => "HTML/Web",
        _ => "не определён",
    };

    // ─────────────────────────── файлы проекта ───────────────────────────

    private static readonly HashSet<string> IgnoreDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", "target", "dist", "build", ".venv", "venv",
        "__pycache__", ".next", ".idea", ".vs", "vendor", ".gradle",
    };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".pdf", ".zip", ".gz",
        ".7z", ".rar", ".exe", ".dll", ".so", ".dylib", ".class", ".jar", ".wasm", ".mp3",
        ".mp4", ".woff", ".woff2", ".ttf", ".otf", ".db", ".sqlite", ".bin", ".o", ".a",
    };

    private static bool IsTextFile(string path) =>
        !BinaryExtensions.Contains(Path.GetExtension(path));

    /// <summary>Список текстовых файлов проекта (относительные пути, с ограничением).</summary>
    public List<string> ListFiles(CodeProjectInfo project)
    {
        var root = ProjectDir(project);
        if (!Directory.Exists(root)) return [];
        var files = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (files.Count >= _settings.Sandbox.MaxFiles) break;
            var rel = Path.GetRelativePath(root, file);
            if (rel.Split(Path.DirectorySeparatorChar).Any(IgnoreDirs.Contains)) continue;
            if (!IsTextFile(file)) continue;
            files.Add(rel);
        }
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    /// <summary>Короткое дерево для сообщения в Telegram.</summary>
    public string TreeText(CodeProjectInfo project, int maxLines = 60)
    {
        var files = ListFiles(project);
        if (files.Count == 0) return "(файлов нет)";
        var sb = new StringBuilder();
        foreach (var f in files.Take(maxLines)) sb.AppendLine(f);
        if (files.Count > maxLines) sb.AppendLine($"… и ещё {files.Count - maxLines}");
        return sb.ToString().TrimEnd();
    }

    // ─────────────────────────── работа модели ───────────────────────────

    /// <summary>
    /// Просит модель создать/изменить файлы. instruction — что нужно сделать.
    /// Возвращает план правок (уже применённый) и отчёт.
    /// </summary>
    public async Task<(bool Ok, string Report)> EditAsync(CodeProjectInfo project, string instruction,
        long ownerId, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(project.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var root = ProjectDir(project);
            if (!Directory.Exists(root)) return (false, "⚠️ Каталог проекта не найден.");

            var (kind, buildCmd) = DetectProject(root);
            if (!string.Equals(kind, project.Kind, StringComparison.Ordinal))
            {
                project.Kind = kind;
                await _store.SetCodeProjectKindAsync(project.Id, kind, ct);
            }

            var context = BuildContext(root, _settings.Sandbox.MaxContextChars);
            var history = new List<StoredMessage>
            {
                new()
                {
                    Role = "system",
                    Parts = [MessagePart.FromText(SystemPrompt())],
                },
                new()
                {
                    Role = "user",
                    Parts = [MessagePart.FromText(
                        $"Тип проекта: {KindLabel(kind)}\n" +
                        $"Задача: {instruction}\n\n" +
                        $"Текущие файлы (содержимое):\n{context}")],
                },
            };

            string raw;
            try
            {
                raw = await _llama.CompleteAsync(history, ct);
            }
            catch (Exception ex) when (ex is LlamaException or TaskCanceledException or HttpRequestException)
            {
                return (false, $"⚠️ Ошибка нейросети: {ex.Message}");
            }

            var plan = ParsePlan(raw);
            if (plan is null)
                return (false, "⚠️ Модель вернула ответ не в формате JSON. Попробуй переформулировать задачу.");

            if (plan.Files.Count == 0)
                return (false, "ℹ️ Модель не предложила изменений. " +
                               (string.IsNullOrWhiteSpace(plan.Summary) ? "" : plan.Summary));

            var (written, deleted, rejected) = ApplyPlan(root, plan.Files);
            await _store.TouchCodeProjectAsync(project.Id, ct);

            var report = new StringBuilder();
            report.AppendLine(string.IsNullOrWhiteSpace(plan.Summary) ? "✅ Готово." : "✅ " + plan.Summary.Trim());
            if (written.Count > 0)
                report.AppendLine("📝 Изменено: " + string.Join(", ", written.Take(12)) +
                                  (written.Count > 12 ? $" … (+{written.Count - 12})" : ""));
            if (deleted.Count > 0)
                report.AppendLine("🗑 Удалено: " + string.Join(", ", deleted.Take(12)));
            if (rejected.Count > 0)
                report.AppendLine("⛔ Отклонено (вне проекта): " + string.Join(", ", rejected.Take(5)));

            if (_settings.Sandbox.BuildAfterEdit && buildCmd is not null)
            {
                report.AppendLine();
                report.AppendLine("🔨 Сборка: " + buildCmd);
                var result = await RunAsync(project, buildCmd, ct);
                report.AppendLine(FormatCommandResult(result));
            }

            return (true, report.ToString().TrimEnd());
        }
        finally
        {
            gate.Release();
        }
    }

    private static string SystemPrompt() =>
        """
        Ты — инженер-программист, который работает с проектом в изолированной песочнице.
        Тебе дают тип проекта, задачу и содержимое файлов. Верни ТОЛЬКО один JSON-объект
        без markdown и пояснений вне JSON:
        {
          "summary": "кратко, что сделано",
          "files": [
            {"path": "относительный/путь/файла", "content": "полное новое содержимое"}
          ],
          "commands": []
        }
        Правила:
        - path всегда относительный, без "..", без ведущего "/";
        - чтобы удалить файл: {"path": "...", "delete": true};
        - переписывай файл целиком, не используй диффы;
        - если файл не меняется — не включай его;
        - код должен быть рабочим и соответствовать типу проекта;
        - не добавляй секреты, токены и сетевые вызовы без необходимости.
        """;

    private string BuildContext(string root, int maxChars)
    {
        var files = ListFiles(new CodeProjectInfo { Path = root });
        var sb = new StringBuilder();
        foreach (var rel in files)
        {
            if (sb.Length >= maxChars) break;
            var full = Path.Combine(root, rel);
            string text;
            try
            {
                var info = new FileInfo(full);
                if (info.Length > 120_000) continue;
                text = File.ReadAllText(full);
            }
            catch { continue; }

            var block = $"\n=== {rel} ===\n{text}\n";
            if (sb.Length + block.Length > maxChars)
                block = block[..Math.Max(0, maxChars - sb.Length)];
            sb.Append(block);
        }
        return sb.Length == 0 ? "(пусто)" : sb.ToString();
    }

    private static CodePlan? ParsePlan(string raw)
    {
        var text = raw.Trim();
        // срезаем markdown-ограждения, если модель их добавила
        if (text.StartsWith("```"))
        {
            var firstNewline = text.IndexOf('\n');
            if (firstNewline > 0) text = text[(firstNewline + 1)..];
            var fence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (fence >= 0) text = text[..fence];
        }

        // берём самый внешний JSON-объект
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        var json = text[start..(end + 1)];

        try
        {
            return JsonSerializer.Deserialize<CodePlan>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
        }
        catch
        {
            return null;
        }
    }

    private (List<string> Written, List<string> Deleted, List<string> Rejected) ApplyPlan(
        string root, IEnumerable<CodeEdit> edits)
    {
        var rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
        var written = new List<string>();
        var deleted = new List<string>();
        var rejected = new List<string>();

        foreach (var edit in edits)
        {
            var rel = (edit.Path ?? "").Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(rel) || rel.Contains("..", StringComparison.Ordinal))
            {
                rejected.Add(edit.Path ?? "(пусто)");
                continue;
            }

            var target = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(rootFull, StringComparison.Ordinal))
            {
                rejected.Add(rel);
                continue;
            }

            try
            {
                if (edit.Delete)
                {
                    if (File.Exists(target))
                    {
                        File.Delete(target);
                        deleted.Add(rel);
                    }
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.WriteAllText(target, edit.Content ?? "");
                written.Add(rel);
            }
            catch (Exception ex)
            {
                rejected.Add($"{rel} ({ex.Message})");
            }
        }

        return (written, deleted, rejected);
    }

    // ─────────────────────────── сборка и команды ───────────────────────────

    public async Task<CommandResult> RunAsync(CodeProjectInfo project, string command, CancellationToken ct)
    {
        var root = ProjectDir(project);
        var timeout = TimeSpan.FromMinutes(Math.Max(1, _settings.Sandbox.TimeoutMinutes));

        if (BwrapAvailable())
        {
            var args = BuildBwrapArgs(root, command);
            var result = await RunProcessAsync("bwrap", args, root, timeout, ct);
            if (result.ExitCode != 0 && result.Output.Contains("bwrap:", StringComparison.Ordinal))
            {
                // bubblewrap не смог — падаем в обычный режим
                return await RunPlainAsync(root, command, timeout, ct);
            }
            return result;
        }

        return await RunPlainAsync(root, command, timeout, ct);
    }

    private async Task<CommandResult> RunPlainAsync(string root, string command, TimeSpan timeout,
        CancellationToken ct)
    {
        return await RunProcessAsync("/bin/bash", ["-lc", command], root, timeout, ct);
    }

    private static bool BwrapAvailable()
    {
        try
        {
            var psi = new ProcessStartInfo("which", "bwrap")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            p.WaitForExit(2000);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private List<string> BuildBwrapArgs(string root, string command)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var args = new List<string>
        {
            "--die-with-parent", "--new-session", "--unshare-pid", "--unshare-ipc",
            "--unshare-uts", "--unshare-cgroup-try", "--proc", "/proc", "--dev", "/dev",
            "--tmpfs", "/tmp",
            "--ro-bind", "/usr", "/usr",
            "--ro-bind-try", "/bin", "/bin",
            "--ro-bind-try", "/sbin", "/sbin",
            "--ro-bind-try", "/lib", "/lib",
            "--ro-bind-try", "/lib64", "/lib64",
            "--ro-bind-try", "/etc", "/etc",
            // пользовательские тулчейны (dotnet, cargo, npm, go живёт в ~)
            "--ro-bind-try", Path.Combine(home, ".dotnet"), Path.Combine(home, ".dotnet"),
            "--ro-bind-try", Path.Combine(home, ".nuget"), Path.Combine(home, ".nuget"),
            "--ro-bind-try", Path.Combine(home, ".cargo"), Path.Combine(home, ".cargo"),
            "--ro-bind-try", Path.Combine(home, ".rustup"), Path.Combine(home, ".rustup"),
            "--ro-bind-try", Path.Combine(home, ".npm"), Path.Combine(home, ".npm"),
            "--ro-bind-try", Path.Combine(home, ".go"), Path.Combine(home, ".go"),
            "--bind", root, root,
            "--chdir", root,
            "--tmpfs", "/run",
            "--setenv", "HOME", root,
            "--setenv", "XDG_RUNTIME_DIR", "/tmp",
            "--setenv", "TMPDIR", "/tmp",
            "--setenv", "DOTNET_CLI_TELEMETRY_OPTOUT", "1",
            "--setenv", "DOTNET_NOLOGO", "1",
        };
        if (!_settings.Sandbox.Network)
        {
            args.Add("--unshare-net");
        }
        else
        {
            // /etc/resolv.conf часто симлинк в /run — кладём реальный файл
            try
            {
                var resolv = Path.Combine("/etc", "resolv.conf");
                if (File.Exists(resolv))
                {
                    var real = Path.GetFullPath(File.ResolveLinkTarget(resolv, returnFinalTarget: true)?.FullName ?? resolv);
                    if (File.Exists(real) && real.StartsWith("/run", StringComparison.Ordinal))
                        args.AddRange(["--ro-bind", real, "/etc/resolv.conf"]);
                }
            }
            catch { /* останется симлинк */ }
        }
        args.Add("/bin/bash");
        args.Add("-lc");
        args.Add(command);
        return args;
    }

    private static async Task<CommandResult> RunProcessAsync(string file, IEnumerable<string> args,
        string workDir, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file)
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        var output = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };

        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return new CommandResult(-1, true, Tail(output.ToString(), 4000));
            }
            return new CommandResult(process.ExitCode, false, Tail(output.ToString(), 4000));
        }
        catch (Exception ex)
        {
            return new CommandResult(-1, false, ex.Message);
        }
    }

    public static string FormatCommandResult(CommandResult result)
    {
        if (result.TimedOut) return "⏱ Таймаут выполнения. " + Tail(result.Output, 1200);
        var status = result.ExitCode == 0 ? "✅ успех" : $"❌ код {result.ExitCode}";
        var output = Tail(result.Output, 1500);
        return string.IsNullOrWhiteSpace(output) ? status : $"{status}\n{output}";
    }

    private static string Tail(string value, int max) =>
        value.Length <= max ? value : "…" + value[^max..];

    private static string SafeName(string name)
    {
        var safe = new string((name ?? "").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            .ToArray());
        safe = safe.Trim('.', '-', '_');
        if (safe.Length == 0) safe = "project";
        return safe.Length > 40 ? safe[..40] : safe;
    }

    /// <summary>Чистит временный файл архива.</summary>
    public static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { }
    }

    /// <summary>Проверяет, что путь проекта действительно внутри песочницы.</summary>
    public bool IsInsideSandbox(string path)
    {
        var root = Path.GetFullPath(Root()) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(path);
        return full.StartsWith(root, StringComparison.Ordinal);
    }
}
