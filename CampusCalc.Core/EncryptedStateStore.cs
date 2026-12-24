using System.Security.Cryptography;
using System.Text.Json;

namespace CampusLink.Core;

public sealed class EncryptedStateStore
{
    private const string KeyName = "chat-state-key-v1";
    private readonly string _path;
    private readonly ISecretStore _secrets;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte[]? _key;

    public EncryptedStateStore(string path, ISecretStore secrets)
    {
        _path = path;
        _secrets = secrets;
    }

    private async Task<byte[]> GetKeyAsync()
    {
        if (_key is not null) return _key;
        var saved = await _secrets.GetAsync(KeyName);
        if (saved is not null)
        {
            var loaded = Convert.FromBase64String(saved);
            if (loaded.Length != 32) throw new CryptographicException("Invalid chat storage key.");
            return _key = loaded;
        }
        if (File.Exists(_path))
            throw new CryptographicException("The chat storage key is missing; existing history cannot be decrypted.");
        var created = RandomNumberGenerator.GetBytes(32);
        await _secrets.SetAsync(KeyName, Convert.ToBase64String(created));
        return _key = created;
    }

    public async Task<ChatState> LoadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var key = await GetKeyAsync();
            if (!File.Exists(_path)) return new ChatState();
            var bytes = await File.ReadAllBytesAsync(_path);
            if (bytes.Length < 29 || bytes[0] != 1)
                throw new InvalidDataException("Unsupported or damaged chat state.");
            var plain = new byte[bytes.Length - 29];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(bytes.AsSpan(1, 12), bytes.AsSpan(29), bytes.AsSpan(13, 16), plain);
            return JsonSerializer.Deserialize<ChatState>(plain)
                ?? throw new InvalidDataException("Invalid chat state.");
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync(ChatState state)
    {
        await _gate.WaitAsync();
        try
        {
            var key = await GetKeyAsync();
            var plain = JsonSerializer.SerializeToUtf8Bytes(state);
            var bytes = new byte[29 + plain.Length];
            bytes[0] = 1;
            RandomNumberGenerator.Fill(bytes.AsSpan(1, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(bytes.AsSpan(1, 12), plain, bytes.AsSpan(29), bytes.AsSpan(13, 16));
            CryptographicOperations.ZeroMemory(plain);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            await File.WriteAllBytesAsync(temp, bytes);
            File.Move(temp, _path, true);
        }
        finally { _gate.Release(); }
    }
}
