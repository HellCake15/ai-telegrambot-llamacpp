using System.Globalization;
using Microsoft.Data.Sqlite;

namespace AITelegramBot;

/// <summary>Пользовательские настройки: роль, выбранная модель, доступ, рандом в группах.</summary>
public sealed class UserProfile
{
    public long UserId { get; set; }
    public string? Prompt { get; set; }
    public string? Model { get; set; }
    public DateTime? AccessUntil { get; set; }
    public bool Lifetime { get; set; }
    public bool RandomChatter { get; set; }
}

/// <summary>Настройки группового чата (рандомные сообщения).</summary>
public sealed class GroupChatSettings
{
    public long ChatId { get; set; }
    public string Title { get; set; } = "";
    public bool RandomChatter { get; set; }
    public long? EnabledBy { get; set; }
    public DateTime? LastRandom { get; set; }
    public int RandomCount { get; set; }
    public DateTime? RandomDay { get; set; }
}

/// <summary>Профили, покупки, группы и реклама — продолжение ChatStore.</summary>
public sealed partial class ChatStore
{
    private static DateTime? ParseDate(object? value)
    {
        if (value is not string s || string.IsNullOrWhiteSpace(s)) return null;
        return DateTime.TryParse(s, null, DateTimeStyles.RoundtripKind, out var dt)
            ? dt.ToUniversalTime()
            : null;
    }

    private static void EnsureProfile(SqliteConnection conn, long userId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR IGNORE INTO profiles (user_id) VALUES ($u)";
        cmd.Parameters.AddWithValue("$u", userId);
        cmd.ExecuteNonQuery();
    }

    public async Task<UserProfile?> GetProfileAsync(long userId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT user_id, prompt, model, access_until, lifetime, random_chatter
                FROM profiles WHERE user_id = $u
                """;
            cmd.Parameters.AddWithValue("$u", userId);
            using var rdr = cmd.ExecuteReader();
            if (!rdr.Read()) return null;
            return new UserProfile
            {
                UserId = rdr.GetInt64(0),
                Prompt = rdr.IsDBNull(1) ? null : rdr.GetString(1),
                Model = rdr.IsDBNull(2) ? null : rdr.GetString(2),
                AccessUntil = rdr.IsDBNull(3) ? null : ParseDate(rdr.GetValue(3)),
                Lifetime = rdr.GetInt64(4) != 0,
                RandomChatter = rdr.GetInt64(5) != 0,
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetUserPromptAsync(long userId, string? prompt, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            EnsureProfile(conn, userId);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE profiles SET prompt = $p, last_seen = $now WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$p", (object?)prompt ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetUserModelAsync(long userId, string? modelKey, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            EnsureProfile(conn, userId);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE profiles SET model = $m, last_seen = $now WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$m", (object?)modelKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetUserRandomChatterAsync(long userId, bool enabled, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            EnsureProfile(conn, userId);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE profiles SET random_chatter = $r WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$r", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>Продлить подписку на N дней (от текущей даты окончания, если она ещё не прошла).</summary>
    public async Task<DateTime> GrantSubscriptionAsync(long userId, int days, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            EnsureProfile(conn, userId);

            DateTime start = DateTime.UtcNow;
            using (var get = conn.CreateCommand())
            {
                get.CommandText = "SELECT access_until FROM profiles WHERE user_id = $u";
                get.Parameters.AddWithValue("$u", userId);
                var existing = ParseDate(get.ExecuteScalar());
                if (existing is { } e && e > start) start = e;
            }

            var until = start.AddDays(Math.Max(1, days));
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE profiles SET access_until = $d, last_seen = $now WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$d", until.ToString("O"));
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.ExecuteNonQuery();
            return until;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task GrantLifetimeAsync(long userId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            EnsureProfile(conn, userId);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE profiles SET lifetime = 1, last_seen = $now WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<bool> HasModelPurchaseAsync(long userId, string modelKey, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM model_purchases WHERE user_id = $u AND model_key = $k";
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.Parameters.AddWithValue("$k", modelKey);
            return cmd.ExecuteScalar() is not null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task AddModelPurchaseAsync(long userId, string modelKey, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO model_purchases (user_id, model_key, purchased_at)
                VALUES ($u, $k, $now)
                """;
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.Parameters.AddWithValue("$k", modelKey);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task AddPaymentAsync(long userId, string kind, string? target, int stars,
        string? chargeId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO payments (user_id, kind, target, stars, charge_id, created_at)
                VALUES ($u, $k, $t, $s, $c, $now)
                """;
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$t", (object?)target ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$s", stars);
            cmd.Parameters.AddWithValue("$c", (object?)chargeId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ─────────────────────────── группы ───────────────────────────

    public async Task<GroupChatSettings?> GetGroupSettingsAsync(long chatId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chat_id, title, random_chatter, enabled_by, last_random, random_count, random_day
                FROM group_settings WHERE chat_id = $c
                """;
            cmd.Parameters.AddWithValue("$c", chatId);
            using var rdr = cmd.ExecuteReader();
            if (!rdr.Read()) return null;
            return new GroupChatSettings
            {
                ChatId = rdr.GetInt64(0),
                Title = rdr.IsDBNull(1) ? "" : rdr.GetString(1),
                RandomChatter = rdr.GetInt64(2) != 0,
                EnabledBy = rdr.IsDBNull(3) ? null : rdr.GetInt64(3),
                LastRandom = ParseDate(rdr.GetValue(4)),
                RandomCount = (int)rdr.GetInt64(5),
                RandomDay = ParseDate(rdr.GetValue(6)),
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetGroupRandomAsync(long chatId, string title, bool enabled, long byUserId,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO group_settings (chat_id, title, random_chatter, enabled_by)
                VALUES ($c, $t, $r, $b)
                ON CONFLICT(chat_id) DO UPDATE SET
                    title = excluded.title,
                    random_chatter = excluded.random_chatter,
                    enabled_by = excluded.enabled_by;
                """;
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.Parameters.AddWithValue("$t", title);
            cmd.Parameters.AddWithValue("$r", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$b", byUserId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>Отметить, что бот написал случайное сообщение (счётчик за день).</summary>
    public async Task MarkRandomSentAsync(long chatId, CancellationToken ct = default)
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
                get.CommandText = "SELECT random_count, random_day FROM group_settings WHERE chat_id = $c";
                get.Parameters.AddWithValue("$c", chatId);
                using var rdr = get.ExecuteReader();
                if (rdr.Read())
                {
                    count = (int)rdr.GetInt64(0);
                    day = ParseDate(rdr.GetValue(1));
                }
            }
            if (day?.Date != now.Date) count = 0;

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE group_settings
                SET last_random = $l, random_count = $n, random_day = $d
                WHERE chat_id = $c
                """;
            cmd.Parameters.AddWithValue("$l", now.ToString("O"));
            cmd.Parameters.AddWithValue("$n", count + 1);
            cmd.Parameters.AddWithValue("$d", now.ToString("O"));
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<List<GroupChatSettings>> ListRandomGroupsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT chat_id, title, random_chatter, enabled_by, last_random, random_count, random_day
                FROM group_settings WHERE random_chatter = 1
                """;
            using var rdr = cmd.ExecuteReader();
            var list = new List<GroupChatSettings>();
            while (rdr.Read())
            {
                list.Add(new GroupChatSettings
                {
                    ChatId = rdr.GetInt64(0),
                    Title = rdr.IsDBNull(1) ? "" : rdr.GetString(1),
                    RandomChatter = true,
                    EnabledBy = rdr.IsDBNull(3) ? null : rdr.GetInt64(3),
                    LastRandom = ParseDate(rdr.GetValue(4)),
                    RandomCount = (int)rdr.GetInt64(5),
                    RandomDay = ParseDate(rdr.GetValue(6)),
                });
            }
            return list;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ─────────────────────────── купленный белый список ───────────────────────────

    /// <summary>Все, кто когда-либо купил whitelist звёздами.</summary>
    public async Task<List<long>> ListPurchasedWhitelistAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT user_id FROM whitelist";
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

    public async Task<bool> IsPurchasedWhitelistedAsync(long userId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM whitelist WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$u", userId);
            return cmd.ExecuteScalar() is not null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>Купить whitelist: пользователь навсегда попадает в белый список.</summary>
    public async Task AddPurchasedWhitelistAsync(long userId, string source, int stars,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO whitelist (user_id, added_at, source, stars)
                VALUES ($u, $now, $s, $st)
                ON CONFLICT(user_id) DO UPDATE SET source = excluded.source
                """;
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$s", source);
            cmd.Parameters.AddWithValue("$st", stars);
            cmd.ExecuteNonQuery();

            // белый список = доступ навсегда и без подписки
            EnsureProfile(conn, userId);
            using var upd = conn.CreateCommand();
            upd.CommandText = "UPDATE profiles SET lifetime = 1, last_seen = $now WHERE user_id = $u";
            upd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            upd.Parameters.AddWithValue("$u", userId);
            upd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    // ─────────────────────────── известные чаты (для рекламы) ───────────────────────────
    public async Task RememberChatAsync(long chatId, string kind, string title, long? addedBy,
        CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO known_chats (chat_id, kind, title, added_by, added_at)
                VALUES ($c, $k, $t, $b, $now)
                ON CONFLICT(chat_id) DO UPDATE SET title = excluded.title, kind = excluded.kind;
                """;
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.Parameters.AddWithValue("$k", kind);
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

    public async Task<List<long>> ListKnownChatIdsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT chat_id FROM known_chats";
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

    public async Task<List<long>> ListGroupChatIdsAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT chat_id FROM known_chats WHERE kind IN ('group', 'supergroup')";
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
}
