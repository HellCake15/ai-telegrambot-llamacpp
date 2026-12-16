using Microsoft.Data.Sqlite;

namespace AITelegramBot;

/// <summary>Модель, которую бот нашёл на сервере или которую добавил админ вручную.</summary>
public sealed class ServerModel
{
    public string ModelId { get; set; } = "";
    public string Name { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public int PriceStars { get; set; }
    public bool Enabled { get; set; } = true;
    public bool Manual { get; set; }
    public string Description { get; set; } = "";
    public DateTime? LastSeen { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Telegram-канал, в который бот умеет писать.</summary>
public sealed class ChannelInfo
{
    public long ChatId { get; set; }
    public string Title { get; set; } = "";
    public long? AddedBy { get; set; }
    public bool AutoPost { get; set; }
    public bool Memes { get; set; } = true;
    public bool Texts { get; set; } = true;
    public DateTime? LastPost { get; set; }
    public int PostCount { get; set; }
    public DateTime? PostDay { get; set; }
    public DateTime AddedAt { get; set; }
}

/// <summary>Один мем в коллекции бота.</summary>
public sealed class MemeInfo
{
    public long Id { get; set; }
    public string File { get; set; } = "";
    public string Kind { get; set; } = "photo";
    public string? Caption { get; set; }
    public long? AddedBy { get; set; }
    public DateTime AddedAt { get; set; }
}

/// <summary>Серверные модели, каналы, редакторы каналов, мемы и настройки «ключ-значение».</summary>
public sealed partial class ChatStore
{
    // ─────────────────────────── модели сервера ───────────────────────────

    /// <summary>
    /// Обновляет список моделей по результату опроса сервера: новые добавляются,
    /// у известных обновляется last_seen/имя. Пользовательские цена и вкл/выкл
    /// и ручные модели не затрагиваются.
    /// </summary>
    public async Task SyncServerModelsAsync(IReadOnlyCollection<ServerModel> found, CancellationToken ct = default)
    {
        if (found.Count == 0) return;
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var tx = conn.BeginTransaction();
            var now = DateTime.UtcNow.ToString("O");
            foreach (var m in found)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO server_models
                        (model_id, name, base_url, price_stars, enabled, manual, description, last_seen, created_at)
                    VALUES ($id, $name, $url, 0, 1, 0, '', $now, $now)
                    ON CONFLICT(model_id) DO UPDATE SET
                        name      = CASE WHEN excluded.name <> '' THEN excluded.name ELSE server_models.name END,
                        base_url  = excluded.base_url,
                        last_seen = excluded.last_seen
                    """;
                cmd.Parameters.AddWithValue("$id", m.ModelId);
                cmd.Parameters.AddWithValue("$name", m.Name);
                cmd.Parameters.AddWithValue("$url", m.BaseUrl);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<List<ServerModel>> ListServerModelsAsync(bool onlyEnabled = false,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT model_id, name, base_url, price_stars, enabled, manual, description, last_seen, created_at
                FROM server_models
                """ + (onlyEnabled ? " WHERE enabled = 1" : "") + " ORDER BY manual DESC, name COLLATE NOCASE";
            using var rdr = cmd.ExecuteReader();
            var list = new List<ServerModel>();
            while (rdr.Read())
            {
                list.Add(new ServerModel
                {
                    ModelId = rdr.GetString(0),
                    Name = rdr.IsDBNull(1) ? "" : rdr.GetString(1),
                    BaseUrl = rdr.IsDBNull(2) ? "" : rdr.GetString(2),
                    PriceStars = (int)rdr.GetInt64(3),
                    Enabled = rdr.GetInt64(4) != 0,
                    Manual = rdr.GetInt64(5) != 0,
                    Description = rdr.IsDBNull(6) ? "" : rdr.GetString(6),
                    LastSeen = rdr.IsDBNull(7) ? null : ParseDate(rdr.GetValue(7)),
                    CreatedAt = ParseDate(rdr.GetValue(8)) ?? DateTime.UtcNow,
                });
            }
            return list;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<ServerModel?> GetServerModelAsync(string modelId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT model_id, name, base_url, price_stars, enabled, manual, description, last_seen, created_at
                FROM server_models WHERE model_id = $id
                """;
            cmd.Parameters.AddWithValue("$id", modelId);
            using var rdr = cmd.ExecuteReader();
            if (!rdr.Read()) return null;
            return new ServerModel
            {
                ModelId = rdr.GetString(0),
                Name = rdr.IsDBNull(1) ? "" : rdr.GetString(1),
                BaseUrl = rdr.IsDBNull(2) ? "" : rdr.GetString(2),
                PriceStars = (int)rdr.GetInt64(3),
                Enabled = rdr.GetInt64(4) != 0,
                Manual = rdr.GetInt64(5) != 0,
                Description = rdr.IsDBNull(6) ? "" : rdr.GetString(6),
                LastSeen = rdr.IsDBNull(7) ? null : ParseDate(rdr.GetValue(7)),
                CreatedAt = ParseDate(rdr.GetValue(8)) ?? DateTime.UtcNow,
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetServerModelEnabledAsync(string modelId, bool enabled, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE server_models SET enabled = $e WHERE model_id = $id";
            cmd.Parameters.AddWithValue("$e", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", modelId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetServerModelPriceAsync(string modelId, int priceStars, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE server_models SET price_stars = $p WHERE model_id = $id";
            cmd.Parameters.AddWithValue("$p", Math.Max(0, priceStars));
            cmd.Parameters.AddWithValue("$id", modelId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetServerModelDescriptionAsync(string modelId, string description,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE server_models SET description = $d WHERE model_id = $id";
            cmd.Parameters.AddWithValue("$d", description);
            cmd.Parameters.AddWithValue("$id", modelId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>
    /// Добавить модель вручную (которой нет в ответе сервера или которая живёт
    /// на другом адресе). Возвращает false, если такая модель уже есть.
    /// </summary>
    public async Task<bool> AddManualServerModelAsync(ServerModel model, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO server_models
                    (model_id, name, base_url, price_stars, enabled, manual, description, last_seen, created_at)
                VALUES ($id, $name, $url, $price, 1, 1, $desc, NULL, $now)
                """;
            cmd.Parameters.AddWithValue("$id", model.ModelId);
            cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(model.Name) ? model.ModelId : model.Name);
            cmd.Parameters.AddWithValue("$url", model.BaseUrl);
            cmd.Parameters.AddWithValue("$price", Math.Max(0, model.PriceStars));
            cmd.Parameters.AddWithValue("$desc", model.Description ?? "");
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            return cmd.ExecuteNonQuery() > 0;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteServerModelAsync(string modelId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM server_models WHERE model_id = $id";
            cmd.Parameters.AddWithValue("$id", modelId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ─────────────────────────── каналы ───────────────────────────

    public async Task UpsertChannelAsync(long chatId, string title, long? addedBy,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO channels (chat_id, title, added_by, added_at)
                VALUES ($c, $t, $b, $now)
                ON CONFLICT(chat_id) DO UPDATE SET title = excluded.title
                """;
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.Parameters.AddWithValue("$t", title);
            cmd.Parameters.AddWithValue("$b", (object?)addedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<ChannelInfo?> GetChannelAsync(long chatId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chat_id, title, added_by, autopost, memes, texts, last_post, post_count, post_day, added_at
                FROM channels WHERE chat_id = $c
                """;
            cmd.Parameters.AddWithValue("$c", chatId);
            using var rdr = cmd.ExecuteReader();
            if (!rdr.Read()) return null;
            return ReadChannel(rdr);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<List<ChannelInfo>> ListChannelsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chat_id, title, added_by, autopost, memes, texts, last_post, post_count, post_day, added_at
                FROM channels ORDER BY added_at
                """;
            using var rdr = cmd.ExecuteReader();
            var list = new List<ChannelInfo>();
            while (rdr.Read()) list.Add(ReadChannel(rdr));
            return list;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteChannelAsync(long chatId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM channels WHERE chat_id = $c";
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetChannelOptionsAsync(long chatId, bool? autoPost, bool? memes, bool? texts,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE channels SET
                    autopost = COALESCE($a, autopost),
                    memes    = COALESCE($m, memes),
                    texts    = COALESCE($t, texts)
                WHERE chat_id = $c
                """;
            cmd.Parameters.AddWithValue("$a", autoPost is null ? DBNull.Value : (autoPost.Value ? 1 : 0));
            cmd.Parameters.AddWithValue("$m", memes is null ? DBNull.Value : (memes.Value ? 1 : 0));
            cmd.Parameters.AddWithValue("$t", texts is null ? DBNull.Value : (texts.Value ? 1 : 0));
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>Отметить публикацию и вернуть счётчик постов за текущий день.</summary>
    public async Task<int> MarkChannelPostedAsync(long chatId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var now = DateTime.UtcNow;
            using var conn = Open();
            int count = 0;
            DateTime? day = null;
            using (var get = conn.CreateCommand())
            {
                get.CommandText = "SELECT post_count, post_day FROM channels WHERE chat_id = $c";
                get.Parameters.AddWithValue("$c", chatId);
                using var rdr = get.ExecuteReader();
                if (rdr.Read())
                {
                    count = (int)rdr.GetInt64(0);
                    day = ParseDate(rdr.GetValue(1));
                }
            }
            if (day?.Date != now.Date) count = 0;
            var next = count + 1;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE channels SET last_post = $l, post_count = $n, post_day = $d
                WHERE chat_id = $c
                """;
            cmd.Parameters.AddWithValue("$l", now.ToString("O"));
            cmd.Parameters.AddWithValue("$n", next);
            cmd.Parameters.AddWithValue("$d", now.ToString("O"));
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.ExecuteNonQuery();
            return next;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static ChannelInfo ReadChannel(SqliteDataReader rdr) => new()
    {
        ChatId = rdr.GetInt64(0),
        Title = rdr.IsDBNull(1) ? "" : rdr.GetString(1),
        AddedBy = rdr.IsDBNull(2) ? null : rdr.GetInt64(2),
        AutoPost = rdr.GetInt64(3) != 0,
        Memes = rdr.GetInt64(4) != 0,
        Texts = rdr.GetInt64(5) != 0,
        LastPost = rdr.IsDBNull(6) ? null : ParseDate(rdr.GetValue(6)),
        PostCount = (int)rdr.GetInt64(7),
        PostDay = rdr.IsDBNull(8) ? null : ParseDate(rdr.GetValue(8)),
        AddedAt = ParseDate(rdr.GetValue(9)) ?? DateTime.UtcNow,
    };

    // ─────────────────────────── редакторы каналов ───────────────────────────

    public async Task AddChannelEditorAsync(long userId, long addedBy, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO channel_editors (user_id, added_by, added_at)
                VALUES ($u, $b, $now)
                """;
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.Parameters.AddWithValue("$b", addedBy);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task RemoveChannelEditorAsync(long userId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM channel_editors WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> IsChannelEditorAsync(long userId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM channel_editors WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$u", userId);
            return cmd.ExecuteScalar() is not null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<List<long>> ListChannelEditorsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT user_id FROM channel_editors ORDER BY added_at";
            using var rdr = cmd.ExecuteReader();
            var list = new List<long>();
            while (rdr.Read()) list.Add(rdr.GetInt64(0));
            return list;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ─────────────────────────── мемы ───────────────────────────

    public async Task<long> AddMemeAsync(string file, string kind, string? caption, long? addedBy,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO memes (file, kind, caption, added_by, added_at)
                VALUES ($f, $k, $c, $b, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$f", file);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$c", (object?)caption ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$b", (object?)addedBy ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            return (long)(cmd.ExecuteScalar() ?? 0L);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<List<MemeInfo>> ListMemesAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, file, kind, caption, added_by, added_at FROM memes ORDER BY id";
            using var rdr = cmd.ExecuteReader();
            var list = new List<MemeInfo>();
            while (rdr.Read())
            {
                list.Add(new MemeInfo
                {
                    Id = rdr.GetInt64(0),
                    File = rdr.GetString(1),
                    Kind = rdr.IsDBNull(2) ? "photo" : rdr.GetString(2),
                    Caption = rdr.IsDBNull(3) ? null : rdr.GetString(3),
                    AddedBy = rdr.IsDBNull(4) ? null : rdr.GetInt64(4),
                    AddedAt = ParseDate(rdr.GetValue(5)) ?? DateTime.UtcNow,
                });
            }
            return list;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<MemeInfo?> GetMemeAsync(long id, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, file, kind, caption, added_by, added_at FROM memes WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            using var rdr = cmd.ExecuteReader();
            if (!rdr.Read()) return null;
            return new MemeInfo
            {
                Id = rdr.GetInt64(0),
                File = rdr.GetString(1),
                Kind = rdr.IsDBNull(2) ? "photo" : rdr.GetString(2),
                Caption = rdr.IsDBNull(3) ? null : rdr.GetString(3),
                AddedBy = rdr.IsDBNull(4) ? null : rdr.GetInt64(4),
                AddedAt = ParseDate(rdr.GetValue(5)) ?? DateTime.UtcNow,
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteMemeAsync(long id, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM memes WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<int> CountMemesAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM memes";
            return (int)(long)(cmd.ExecuteScalar() ?? 0L);
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ─────────────────────────── настройки «ключ-значение» ───────────────────────────

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM kv_settings WHERE key = $k";
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteScalar() as string;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetSettingAsync(string key, string? value, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            if (value is null)
            {
                cmd.CommandText = "DELETE FROM kv_settings WHERE key = $k";
                cmd.Parameters.AddWithValue("$k", key);
            }
            else
            {
                cmd.CommandText = """
                    INSERT INTO kv_settings (key, value) VALUES ($k, $v)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value
                    """;
                cmd.Parameters.AddWithValue("$k", key);
                cmd.Parameters.AddWithValue("$v", value);
            }
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }
}
