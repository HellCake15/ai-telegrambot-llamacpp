namespace AITelegramBot;

public class BotSettings
{
    public string Token { get; set; } = "";
    public long[] Whitelist { get; set; } = [];
    public string SystemPrompt { get; set; } = "Ты — полезный ассистент. Отвечай кратко и по делу.";
    public bool DenyReplyEnabled { get; set; } = true;
}

public class LlamaSettings
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:9931";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";
    public int TimeoutMinutes { get; set; } = 10;
}

public class ModelSupportSettings
{
    public bool Images { get; set; } = true;
    public bool Videos { get; set; } = false;
    public bool Audio { get; set; } = false;
}

public class StorageSettings
{
    public string DbPath { get; set; } = "data/chats.db";
    public string KeyPath { get; set; } = "data/encryption.key";
    public int MaxContextMessages { get; set; } = 20;
}

/// <summary>Доступ к серверу llama.cpp для управления моделями.</summary>
public class ServerSettings
{
    public bool Enabled { get; set; } = false;

    // "local" — скрипт запускается на этой же машине (бот на сервере),
    // "ssh"   — бот на другом ПК и ходит на сервер по SSH.
    public string Mode { get; set; } = "ssh";

    public string Host { get; set; } = "127.0.0.1";
    public string User { get; set; } = "user";
    public int Port { get; set; } = 22;
    public string KeyPath { get; set; } = "";
    public string ScriptPath { get; set; } = "~/start_qwen4.sh";
    public int RestartTimeoutSeconds { get; set; } = 300;
}

public class AppSettings
{
    public BotSettings Bot { get; set; } = new();
    public LlamaSettings Llama { get; set; } = new();
    public ModelSupportSettings ModelSupport { get; set; } = new();
    public StorageSettings Storage { get; set; } = new();
    public ServerSettings Server { get; set; } = new();
}