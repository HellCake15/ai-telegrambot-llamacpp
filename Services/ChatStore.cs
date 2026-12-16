using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace AITelegramBot;

/// <summary>Одно сообщение контекста: роль + части (текст / картинки / видео / аудио в data-URL).</summary>
public sealed class StoredMessage
{
    [JsonPropertyName("r")] public string Role { get; set; } = "user";
    [JsonPropertyName("p")] public List<MessagePart> Parts { get; set; } = [];

    public string TextOnly => string.Join("\n", Parts.Where(p => p.Text is not null).Select(p => p.Text));
}

public sealed class MessagePart
{
    [JsonPropertyName("t")] public string? Text { get; set; }
    [JsonPropertyName("i")] public string? ImageUrl { get; set; }   // data:image/...;base64,...
    [JsonPropertyName("v")] public string? VideoUrl { get; set; }   // data:video/...;base64,...
    [JsonPropertyName("a")] public string? AudioUrl { get; set; }   // data:audio/...;base64,...

    public static MessagePart FromText(string text) => new() { Text = text };
}

/// <summary>Содержимое одного чата-сессии: заголовок + история сообщений.</summary>
public sealed class SessionData
{
    [JsonPropertyName("t")] public string Title { get; set; } = "";
    [JsonPropertyName("m")] public List<StoredMessage> Messages { get; set; } = [];
}

/// <summary>Краткая информация о сессии для списка чатов.</summary>
public sealed record ChatSessionInfo(long Id, string Title, DateTime Updated, int MessageCount);

/// <summary>
/// Хранилище чатов: SQLite. Каждый пользователь может держать несколько чатов-сессий;
/// содержимое каждой сессии шифруется AES-256-GCM — в базе только зашифрованный blob.
/// </summary>
public sealed partial class ChatStore
{
    private static readonly JsonSerializerOptions JsonOpts = new();
    private readonly string _connString;
    private readonly EncryptionService _crypto;
    private readonly SemaphoreSlim _ioLock = new(1, 1);

    public ChatStore(StorageSettings storage, EncryptionService crypto)
    {
        _crypto = crypto;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(storage.DbPath))!);
        _connString = $"Data Source={Path.GetFullPath(storage.DbPath)}";
        InitDb();
    }

    private void InitDb()
    {
        using var conn = Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS sessions (
                    session_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id    INTEGER NOT NULL,
                    data       BLOB    NOT NULL,
                    updated_at TEXT    NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_sessions_user ON sessions(user_id);
                CREATE TABLE IF NOT EXISTS user_state (
                    user_id    INTEGER PRIMARY KEY,
                    session_id INTEGER NOT NULL
                );
                CREATE TABLE IF NOT EXISTS profiles (
                    user_id        INTEGER PRIMARY KEY,
                    prompt         TEXT,
                    model          TEXT,
                    access_until   TEXT,
                    lifetime       INTEGER NOT NULL DEFAULT 0,
                    random_chatter INTEGER NOT NULL DEFAULT 0,
                    last_seen      TEXT
                );
                CREATE TABLE IF NOT EXISTS model_purchases (
                    user_id      INTEGER NOT NULL,
                    model_key    TEXT    NOT NULL,
                    purchased_at TEXT    NOT NULL,
                    PRIMARY KEY (user_id, model_key)
                );
                CREATE TABLE IF NOT EXISTS group_settings (
                    chat_id        INTEGER PRIMARY KEY,
                    title          TEXT,
                    random_chatter INTEGER NOT NULL DEFAULT 0,
                    enabled_by     INTEGER,
                    last_random    TEXT,
                    random_count   INTEGER NOT NULL DEFAULT 0,
                    random_day     TEXT
                );
                CREATE TABLE IF NOT EXISTS known_chats (
                    chat_id  INTEGER PRIMARY KEY,
                    kind     TEXT    NOT NULL,
                    title    TEXT,
                    added_by INTEGER,
                    added_at TEXT    NOT NULL
                );
                CREATE TABLE IF NOT EXISTS payments (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id    INTEGER NOT NULL,
                    kind       TEXT    NOT NULL,
                    target     TEXT,
                    stars      INTEGER NOT NULL,
                    charge_id  TEXT,
                    created_at TEXT    NOT NULL
                );
                CREATE TABLE IF NOT EXISTS whitelist (
                    user_id  INTEGER PRIMARY KEY,
                    added_at TEXT    NOT NULL,
                    source   TEXT,
                    stars    INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS server_models (
                    model_id    TEXT    PRIMARY KEY,
                    name        TEXT    NOT NULL DEFAULT '',
                    base_url    TEXT    NOT NULL,
                    price_stars INTEGER NOT NULL DEFAULT 0,
                    enabled     INTEGER NOT NULL DEFAULT 1,
                    manual      INTEGER NOT NULL DEFAULT 0,
                    description TEXT    NOT NULL DEFAULT '',
                    last_seen   TEXT,
                    created_at  TEXT    NOT NULL
                );
                CREATE TABLE IF NOT EXISTS channels (
                    chat_id    INTEGER PRIMARY KEY,
                    title      TEXT,
                    added_by   INTEGER,
                    autopost   INTEGER NOT NULL DEFAULT 0,
                    memes      INTEGER NOT NULL DEFAULT 1,
                    texts      INTEGER NOT NULL DEFAULT 1,
                    last_post  TEXT,
                    post_count INTEGER NOT NULL DEFAULT 0,
                    post_day   TEXT,
                    added_at   TEXT    NOT NULL
                );
                CREATE TABLE IF NOT EXISTS channel_editors (
                    user_id  INTEGER PRIMARY KEY,
                    added_by INTEGER,
                    added_at TEXT    NOT NULL
                );
                CREATE TABLE IF NOT EXISTS memes (
                    id       INTEGER PRIMARY KEY AUTOINCREMENT,
                    file     TEXT    NOT NULL,
                    kind     TEXT    NOT NULL DEFAULT 'photo',
                    caption  TEXT,
                    added_by INTEGER,
                    added_at TEXT    NOT NULL
                );
                CREATE TABLE IF NOT EXISTS kv_settings (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS code_projects (
                    id         INTEGER PRIMARY KEY AUTOINCREMENT,
                    chat_id    INTEGER NOT NULL,
                    name       TEXT    NOT NULL,
                    path       TEXT    NOT NULL,
                    kind       TEXT,
                    created_at TEXT    NOT NULL,
                    updated_at TEXT    NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_code_projects_chat ON code_projects(chat_id);
                """;
            cmd.ExecuteNonQuery();
        }
        MigrateOldChats(conn);
    }

    /// <summary>
    /// Перенос истории из старой таблицы chats (ключ = Telegram chat_id)
    /// в новые сессии. Выполняется один раз: только если старая таблица есть,
    /// а новых сессий ещё нет.
    /// </summary>
    private void MigrateOldChats(SqliteConnection conn)
    {
        bool TableExists(string name)
        {
            using var c = conn.CreateCommand();
            c.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$n";
            c.Parameters.AddWithValue("$n", name);
            return c.ExecuteScalar() is not null;
        }

        long Count(string table)
        {
            using var c = conn.CreateCommand();
            c.CommandText = $"SELECT COUNT(*) FROM {table}";
            return (long)(c.ExecuteScalar() ?? 0L);
        }

        if (!TableExists("chats") || Count("sessions") > 0) return;

        using var tx = conn.BeginTransaction();
        using (var sel = conn.CreateCommand())
        {
            sel.CommandText = "SELECT chat_id, data FROM chats ORDER BY updated_at";
            using var rdr = sel.ExecuteReader();
            var pending = new List<(long chatId, byte[] blob)>();
            while (rdr.Read())
                pending.Add((rdr.GetInt64(0), (byte[])rdr.GetValue(1)));

            foreach (var (chatId, blob) in pending)
            {
                var messages = new List<StoredMessage>();
                try
                {
                    var json = _crypto.Decrypt(Convert.ToBase64String(blob));
                    messages = JsonSerializer.Deserialize<List<StoredMessage>>(json, JsonOpts) ?? [];
                }
                catch { /* повреждённая запись — переносим пустой сессией */ }

                var session = new SessionData { Title = "Импортированный чат", Messages = messages };
                var dataBlob = Convert.FromBase64String(_crypto.Encrypt(JsonSerializer.Serialize(session, JsonOpts)));

                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO sessions (user_id, data, updated_at) VALUES ($u, $d, $now);
                    """;
                ins.Parameters.AddWithValue("$u", chatId);
                ins.Parameters.AddWithValue("$d", dataBlob);
                ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
                ins.ExecuteNonQuery();

                // активным для этого пользователя делаем самый свежий перенесённый чат
                using var st = conn.CreateCommand();
                st.CommandText = """
                    INSERT INTO user_state (user_id, session_id)
                    SELECT $u, MAX(session_id) FROM sessions WHERE user_id = $u
                    ON CONFLICT(user_id) DO UPDATE SET session_id = excluded.session_id;
                    """;
                st.Parameters.AddWithValue("$u", chatId);
                st.ExecuteNonQuery();
            }
        }
        tx.Commit();

        using var drop = conn.CreateCommand();
        drop.CommandText = "DROP TABLE chats";
        drop.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connString);
        conn.Open();
        return conn;
    }

    // ─────────────────────────── сессии ───────────────────────────

    /// <summary>Активная сессия пользователя (создаётся при первом обращении).</summary>
    public async Task<long> GetOrCreateActiveSessionAsync(long userId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT session_id FROM user_state WHERE user_id = $u";
            cmd.Parameters.AddWithValue("$u", userId);
            var existing = cmd.ExecuteScalar() is long id && SessionExists(conn, id) ? id : 0;
            if (existing != 0) return existing;

            var session = new SessionData { Title = "Новый чат" };
            var blob = Convert.FromBase64String(_crypto.Encrypt(JsonSerializer.Serialize(session, JsonOpts)));
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO sessions (user_id, data, updated_at) VALUES ($u, $d, $now);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$u", userId);
            ins.Parameters.AddWithValue("$d", blob);
            ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            var newId = (long)(ins.ExecuteScalar() ?? 0L);

            using var st = conn.CreateCommand();
            st.CommandText = """
                INSERT INTO user_state (user_id, session_id) VALUES ($u, $s)
                ON CONFLICT(user_id) DO UPDATE SET session_id = excluded.session_id;
                """;
            st.Parameters.AddWithValue("$u", userId);
            st.Parameters.AddWithValue("$s", newId);
            st.ExecuteNonQuery();
            return newId;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static bool SessionExists(SqliteConnection conn, long sessionId)
    {
        using var c = conn.CreateCommand();
        c.CommandText = "SELECT 1 FROM sessions WHERE session_id = $s";
        c.Parameters.AddWithValue("$s", sessionId);
        return c.ExecuteScalar() is not null;
    }

    public async Task<SessionData?> LoadSessionAsync(long sessionId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT data FROM sessions WHERE session_id = $s";
            cmd.Parameters.AddWithValue("$s", sessionId);
            var blob = cmd.ExecuteScalar() as byte[];
            if (blob is null) return null;

            try
            {
                var json = _crypto.Decrypt(Convert.ToBase64String(blob));
                return JsonSerializer.Deserialize<SessionData>(json, JsonOpts) ?? new SessionData();
            }
            catch
            {
                return new SessionData();
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveSessionAsync(long sessionId, SessionData data, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            var blob = Convert.FromBase64String(_crypto.Encrypt(JsonSerializer.Serialize(data, JsonOpts)));
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE sessions SET data = $d, updated_at = $now WHERE session_id = $s;
                """;
            cmd.Parameters.AddWithValue("$d", blob);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$s", sessionId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    /// <summary>Список всех сессий пользователя (заголовки расшифровываются).</summary>
    public async Task<List<ChatSessionInfo>> ListSessionsAsync(long userId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT session_id, data, updated_at FROM sessions
                WHERE user_id = $u ORDER BY updated_at DESC;
                """;
            cmd.Parameters.AddWithValue("$u", userId);
            using var rdr = cmd.ExecuteReader();

            var list = new List<ChatSessionInfo>();
            while (rdr.Read())
            {
                var id = rdr.GetInt64(0);
                var blob = (byte[])rdr.GetValue(1);
                var updated = DateTime.TryParse(rdr.GetString(2), null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt)
                    ? dt : DateTime.MinValue;
                int count = 0;
                string title = "(без названия)";
                try
                {
                    var json = _crypto.Decrypt(Convert.ToBase64String(blob));
                    var s = JsonSerializer.Deserialize<SessionData>(json, JsonOpts);
                    if (s is not null)
                    {
                        title = string.IsNullOrWhiteSpace(s.Title) ? "(без названия)" : s.Title;
                        count = s.Messages.Count;
                    }
                }
                catch { /* повреждённая сессия — показываем как есть */ }
                list.Add(new ChatSessionInfo(id, title, updated, count));
            }
            return list;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<long> CreateSessionAsync(long userId, string title, bool setActive = true, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            var session = new SessionData { Title = title };
            var blob = Convert.FromBase64String(_crypto.Encrypt(JsonSerializer.Serialize(session, JsonOpts)));
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO sessions (user_id, data, updated_at) VALUES ($u, $d, $now);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$u", userId);
            ins.Parameters.AddWithValue("$d", blob);
            ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            var id = (long)(ins.ExecuteScalar() ?? 0L);

            if (setActive)
            {
                using var st = conn.CreateCommand();
                st.CommandText = """
                    INSERT INTO user_state (user_id, session_id) VALUES ($u, $s)
                    ON CONFLICT(user_id) DO UPDATE SET session_id = excluded.session_id;
                    """;
                st.Parameters.AddWithValue("$u", userId);
                st.Parameters.AddWithValue("$s", id);
                st.ExecuteNonQuery();
            }
            return id;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetActiveSessionAsync(long userId, long sessionId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO user_state (user_id, session_id) VALUES ($u, $s)
                ON CONFLICT(user_id) DO UPDATE SET session_id = excluded.session_id;
                """;
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.Parameters.AddWithValue("$s", sessionId);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteSessionAsync(long userId, long sessionId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM sessions WHERE session_id = $s AND user_id = $u";
            cmd.Parameters.AddWithValue("$s", sessionId);
            cmd.Parameters.AddWithValue("$u", userId);
            cmd.ExecuteNonQuery();

            // если удалили активную — переключаемся на самую свежую оставшуюся
            using var st = conn.CreateCommand();
            st.CommandText = """
                SELECT session_id FROM user_state WHERE user_id = $u;
                """;
            st.Parameters.AddWithValue("$u", userId);
            var active = st.ExecuteScalar() is long a ? a : 0;
            if (active == sessionId)
            {
                using var find = conn.CreateCommand();
                find.CommandText = """
                    SELECT session_id FROM sessions WHERE user_id = $u ORDER BY updated_at DESC LIMIT 1;
                    """;
                find.Parameters.AddWithValue("$u", userId);
                var next = find.ExecuteScalar();
                if (next is not null)
                {
                    using var sw = conn.CreateCommand();
                    sw.CommandText = "UPDATE user_state SET session_id = $s WHERE user_id = $u";
                    sw.Parameters.AddWithValue("$s", (long)next);
                    sw.Parameters.AddWithValue("$u", userId);
                    sw.ExecuteNonQuery();
                }
                else
                {
                    using var del = conn.CreateCommand();
                    del.CommandText = "DELETE FROM user_state WHERE user_id = $u";
                    del.Parameters.AddWithValue("$u", userId);
                    del.ExecuteNonQuery();
                }
            }
        }
        finally
        {
            _ioLock.Release();
        }
    }
}