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

public class AppSettings
{
    public BotSettings Bot { get; set; } = new();
    public LlamaSettings Llama { get; set; } = new();
    public ModelSupportSettings ModelSupport { get; set; } = new();
    public StorageSettings Storage { get; set; } = new();
}