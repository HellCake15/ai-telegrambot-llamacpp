using System.Security.Cryptography;
using System.Text;

namespace AITelegramBot;

/// <summary>Модель, доступная в меню «Модели».</summary>
public sealed record ModelOption(
    string Key,
    string Name,
    string Description,
    string BaseUrl,
    string ApiKey,
    string Model,
    int PriceStars,
    bool FromServer);

/// <summary>
/// Объединяет модели из конфига (Models.List) и модели из списка сервера
/// (таблица server_models, которую наполняет опрос /v1/models и ручное добавление).
/// Ключ модели короткий — он хранится в профиле и в callback-кнопках.
/// </summary>
public sealed class ModelCatalog(AppSettings settings, LlamaClient llama, ChatStore store)
{
    private readonly AppSettings _settings = settings;
    private readonly LlamaClient _llama = llama;
    private readonly ChatStore _store = store;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<ModelOption>? _cache;
    private DateTime _cacheAt;
    private DateTime _lastSync = DateTime.MinValue;

    public bool Enabled => _settings.Models.Enabled;

    public async Task<List<ModelOption>> GetAsync(CancellationToken ct = default)
    {
        // список моделей спрашиваем у сервера не чаще раза в 30 секунд
        if (_cache is { } cached && DateTime.UtcNow - _cacheAt < TimeSpan.FromSeconds(30))
            return cached;

        await _lock.WaitAsync(ct);
        try
        {
            if (_cache is { } cached2 && DateTime.UtcNow - _cacheAt < TimeSpan.FromSeconds(30))
                return cached2;

            var list = await BuildAsync(ct);
            _cache = list;
            _cacheAt = DateTime.UtcNow;
            return list;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Сбросить кэш (например, после синхронизации моделей).</summary>
    public void Invalidate()
    {
        _cache = null;
        _cacheAt = DateTime.MinValue;
    }

    /// <summary>
    /// Опрашивает сервер и сохраняет найденные модели в базу.
    /// Возвращает число моделей, которые вернул сервер.
    /// </summary>
    public async Task<int> SyncFromServerAsync(CancellationToken ct = default)
    {
        try
        {
            var ids = await _llama.ListModelsAsync(null, null, ct);
            if (ids.Count == 0) return 0;

            // группируем шарды одной модели (-00001-of-00002, ...) в одну запись
            var found = new List<ServerModel>(ids.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var id in ids)
            {
                // пропускаем mmproj — это не отдельная модель, а проектор зрения
                if (IsProjector(id)) continue;
                if (!seen.Add(StripShardSuffix(id))) continue;

                found.Add(new ServerModel
                {
                    ModelId = id,
                    Name = ShortName(id),
                    BaseUrl = _settings.Llama.BaseUrl,
                });
            }

            await _store.SyncServerModelsAsync(found, ct);
            Invalidate();
            _lastSync = DateTime.UtcNow;
            return ids.Count;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"⚠️ Синхронизация моделей: {ex.Message}");
            return 0;
        }
    }

    private static bool IsProjector(string id) =>
        id.Contains("mmproj", StringComparison.OrdinalIgnoreCase) ||
        id.Contains("projector", StringComparison.OrdinalIgnoreCase);

    /// <summary>Убирает «-00002-of-00002» из имени шарда.</summary>
    public static string StripShardSuffix(string id)
    {
        var marker = id.LastIndexOf("-of-", StringComparison.OrdinalIgnoreCase);
        if (marker <= 0) return id;
        var head = id[..marker];
        var lastDash = head.LastIndexOf('-');
        if (lastDash <= 0) return id;
        return head[(lastDash + 1)..].All(char.IsDigit) ? head[..lastDash] : id;
    }

    private async Task<List<ModelOption>> BuildAsync(CancellationToken ct)
    {
        var result = new List<ModelOption>();
        if (!_settings.Models.Enabled) return result;

        var defaultUrl = _settings.Llama.BaseUrl;

        for (int i = 0; i < _settings.Models.List.Count; i++)
        {
            var m = _settings.Models.List[i];
            var baseUrl = string.IsNullOrWhiteSpace(m.BaseUrl) ? defaultUrl : m.BaseUrl.Trim();
            var model = (m.Model ?? "").Trim();

            // имя можно не писать — возьмём из модели или из адреса
            var name = (m.Name ?? "").Trim();
            if (name.Length == 0)
                name = model.Length > 0 ? ShortName(model) : baseUrl;

            result.Add(new ModelOption(
                Key: $"cfg:{i}",
                Name: name,
                Description: m.Description ?? "",
                BaseUrl: baseUrl,
                ApiKey: (m.ApiKey ?? "").Trim(),
                Model: model,
                PriceStars: Math.Max(0, m.PriceStars),
                FromServer: false));
        }

        if (_settings.Models.AutoFromServer)
        {
            // ленивая синхронизация: не чаще раза в минуту (фоновый сервис делает это сам)
            if (DateTime.UtcNow - _lastSync > TimeSpan.FromMinutes(1))
                await SyncFromServerAsync(ct);

            foreach (var sm in await _store.ListServerModelsAsync(onlyEnabled: true, ct))
            {
                if (result.Any(r => SameModel(r.Model, r.BaseUrl, sm.ModelId, sm.BaseUrl))) continue;
                result.Add(new ModelOption(
                    Key: KeyFor(sm.ModelId),
                    Name: string.IsNullOrWhiteSpace(sm.Name) ? ShortName(sm.ModelId) : sm.Name,
                    Description: sm.Description,
                    BaseUrl: string.IsNullOrWhiteSpace(sm.BaseUrl) ? defaultUrl : sm.BaseUrl,
                    ApiKey: "",
                    Model: sm.ModelId,
                    PriceStars: Math.Max(0, sm.PriceStars),
                    FromServer: true));
            }
        }

        return result;
    }

    private static bool SameModel(string aModel, string aUrl, string bModel, string bUrl) =>
        string.Equals((aModel ?? "").Trim(), (bModel ?? "").Trim(), StringComparison.Ordinal) &&
        string.Equals((aUrl ?? "").TrimEnd('/'), (bUrl ?? "").TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>Короткий стабильный ключ для модели, которую вернул сервер.</summary>
    public static string KeyFor(string serverModelId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(serverModelId));
        return "srv:" + Convert.ToHexString(hash)[..10].ToLowerInvariant();
    }

    /// <summary>Человеческое имя из пути к GGUF.</summary>
    public static string ShortName(string id)
    {
        var name = id.Replace('\\', '/');
        var slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        if (name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) name = name[..^5];
        var shard = StripShardSuffix(name);
        if (!string.Equals(shard, name, StringComparison.Ordinal)) name = shard;
        return name.Length > 52 ? name[..52] + "…" : name;
    }

    /// <summary>Найти модель по ключу из профиля. null = ключ больше не существует.</summary>
    public async Task<ModelOption?> ResolveAsync(string? key, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var all = await GetAsync(ct);
        return all.FirstOrDefault(m => m.Key == key);
    }

    public static string CurrentLabel(ModelOption? model) => model?.Name ?? "по умолчанию";
}
