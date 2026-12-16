namespace AITelegramBot;

/// <summary>
/// Фоновая синхронизация списка моделей: раз в несколько минут спрашивает у сервера
/// /v1/models и записывает найденные модели в базу (включённость и цену задаёт админ).
/// </summary>
public sealed class ModelSyncService(ModelCatalog catalog, AppSettings settings)
{
    private readonly ModelCatalog _catalog = catalog;
    private readonly AppSettings _settings = settings;

    public async Task RunAsync(CancellationToken ct)
    {
        if (!_settings.Models.Enabled || !_settings.Models.AutoFromServer) return;

        // первый опрос — сразу после старта
        try
        {
            var count = await _catalog.SyncFromServerAsync(ct);
            if (count > 0)
                Console.WriteLine($"🧠 Найдено моделей на сервере: {count}");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"⚠️ Первый опрос моделей: {ex.Message}");
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await _catalog.SyncFromServerAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"⚠️ Синхронизация моделей: {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // штатная остановка
        }
    }
}
