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
/// Объединяет модели из конфига (Models.List) и модели, которые отдаёт сам сервер
/// (/v1/models). Ключ модели короткий — он хранится в профиле и в callback-кнопках.
/// </summary>
public sealed class ModelCatalog(AppSettings settings, LlamaClient llama)
{
    private readonly AppSettings _settings = settings;
    private readonly LlamaClient _llama = llama;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<ModelOption>? _cache;
    private DateTime _cacheAt;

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
            foreach (var id in await _llama.ListModelsAsync(null, null, ct))
            {
                if (result.Any(r => string.Equals(r.Model, id, StringComparison.Ordinal))) continue;
                if (result.Any(r => string.Equals(r.Name, id, StringComparison.Ordinal))) continue;
                result.Add(new ModelOption(
                    Key: KeyFor(id),
                    Name: ShortName(id),
                    Description: "",
                    BaseUrl: defaultUrl,
                    ApiKey: "",
                    Model: id,
                    PriceStars: 0,
                    FromServer: true));
            }
        }

        return result;
    }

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
        if (name.EndsWith("-00001-of-00002", StringComparison.OrdinalIgnoreCase)) name = name[..^16];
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
