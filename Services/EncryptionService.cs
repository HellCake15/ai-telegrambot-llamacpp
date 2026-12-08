using System.Security.Cryptography;
using System.Text;

namespace AITelegramBot;

/// <summary>
/// Шифрование чатов AES-256-GCM. Ключ хранится в отдельном файле
/// (создаётся автоматически при первом запуске, права 600).
/// </summary>
public sealed class EncryptionService
{
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly byte[] _key;

    public EncryptionService(string keyPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(keyPath))!);

        if (File.Exists(keyPath))
        {
            var stored = File.ReadAllText(keyPath).Trim();
            var bytes = Convert.FromBase64String(stored);
            if (bytes.Length != 32)
                throw new InvalidOperationException($"Ключ шифрования {keyPath} повреждён (ожидалось 32 байта).");
            _key = bytes;
        }
        else
        {
            _key = RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(keyPath, Convert.ToBase64String(_key));
            if (!OperatingSystem.IsWindows())
            {
                // на Linux закрываем ключ от лишних глаз (chmod 600)
                File.SetUnixFileMode(keyPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
    }

    public string Encrypt(string plaintext)
    {
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plainBytes.Length];
        var tag = new byte[TagSize];

        using var aes = new AesGcm(_key, TagSize);
        aes.Encrypt(nonce, plainBytes, cipher, tag);

        // формат: nonce | tag | cipher
        var payload = new byte[NonceSize + TagSize + cipher.Length];
        nonce.CopyTo(payload, 0);
        tag.CopyTo(payload, NonceSize);
        cipher.CopyTo(payload, NonceSize + TagSize);
        return Convert.ToBase64String(payload);
    }

    public string Decrypt(string base64)
    {
        var payload = Convert.FromBase64String(base64);
        if (payload.Length < NonceSize + TagSize)
            throw new CryptographicException("Некорректный зашифрованный блок.");

        var nonce = payload[..NonceSize];
        var tag = payload[NonceSize..(NonceSize + TagSize)];
        var cipher = payload[(NonceSize + TagSize)..];
        var plain = new byte[cipher.Length];

        using var aes = new AesGcm(_key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }
}