namespace AITelegramBot;

/// <summary>Проект в песочнице (бета-функция «код/проекты»).</summary>
public sealed class CodeProjectInfo
{
    public long Id { get; set; }
    public long ChatId { get; set; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string? Kind { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed partial class ChatStore
{
    public async Task<CodeProjectInfo> CreateCodeProjectAsync(long chatId, string name, string path,
        string? kind, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO code_projects (chat_id, name, path, kind, created_at, updated_at)
                VALUES ($c, $n, $p, $k, $now, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$c", chatId);
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$p", path);
            cmd.Parameters.AddWithValue("$k", (object?)kind ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            var id = (long)(cmd.ExecuteScalar() ?? 0L);
            return new CodeProjectInfo
            {
                Id = id, ChatId = chatId, Name = name, Path = path, Kind = kind,
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            };
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<CodeProjectInfo?> GetCodeProjectAsync(long id, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, chat_id, name, path, kind, created_at, updated_at
                FROM code_projects WHERE id = $id
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var rdr = cmd.ExecuteReader();
            return rdr.Read() ? ReadCodeProject(rdr) : null;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task<List<CodeProjectInfo>> ListCodeProjectsAsync(long chatId, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT id, chat_id, name, path, kind, created_at, updated_at
                FROM code_projects WHERE chat_id = $c ORDER BY updated_at DESC
                """;
            cmd.Parameters.AddWithValue("$c", chatId);
            using var rdr = cmd.ExecuteReader();
            var list = new List<CodeProjectInfo>();
            while (rdr.Read()) list.Add(ReadCodeProject(rdr));
            return list;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SetCodeProjectKindAsync(long id, string? kind, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE code_projects SET kind = $k, updated_at = $now WHERE id = $id";
            cmd.Parameters.AddWithValue("$k", (object?)kind ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task TouchCodeProjectAsync(long id, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE code_projects SET updated_at = $now WHERE id = $id";
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task DeleteCodeProjectAsync(long id, CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct);
        try
        {
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM code_projects WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private static CodeProjectInfo ReadCodeProject(Microsoft.Data.Sqlite.SqliteDataReader rdr) => new()
    {
        Id = rdr.GetInt64(0),
        ChatId = rdr.GetInt64(1),
        Name = rdr.GetString(2),
        Path = rdr.GetString(3),
        Kind = rdr.IsDBNull(4) ? null : rdr.GetString(4),
        CreatedAt = ParseDate(rdr.GetValue(5)) ?? DateTime.UtcNow,
        UpdatedAt = ParseDate(rdr.GetValue(6)) ?? DateTime.UtcNow,
    };
}
