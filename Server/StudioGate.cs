using System.Security.Cryptography;
using System.Text;

namespace CampusLink.App;

internal sealed class StudioGate(MauiSecretStore secrets)
{
    private const string Key = "studio-view-key-v1";
    private const int Iterations = 210_000;
    private GateRecord? _record;

    public async Task<int> CountAsync()
    {
        await LoadAsync();
        return _record?.Count ?? 0;
    }

    public async Task<bool> VerifyAsync(IReadOnlyList<string> keys)
    {
        await LoadAsync();
        if (_record is not { } record || keys.Count != record.Count) return false;
        var actual = Derive(keys, record.Salt);
        try { return CryptographicOperations.FixedTimeEquals(actual, record.Hash); }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }

    public async Task SetAsync(IReadOnlyList<string> first, IReadOnlyList<string> repeat)
    {
        await LoadAsync();
        if (_record is not null) throw new InvalidOperationException("A view key is already set.");
        if (first.Count is < 5 or > 12 || !first.SequenceEqual(repeat) ||
            first.Any(key => key.Length is < 1 or > 16))
            throw new ArgumentException("Choose 5 to 12 matching keys.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Derive(first, salt);
        _record = new GateRecord(first.Count, salt, hash);
        await secrets.SetAsync(Key, $"{first.Count}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}");
    }

    private async Task LoadAsync()
    {
        if (_record is not null) return;
        var saved = await secrets.GetAsync(Key);
        if (saved is null) return;
        var parts = saved.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var count) || count is < 5 or > 12)
            throw new CryptographicException("Invalid view key record.");
        var salt = Convert.FromBase64String(parts[1]);
        var hash = Convert.FromBase64String(parts[2]);
        if (salt.Length != 16 || hash.Length != 32)
            throw new CryptographicException("Invalid view key record.");
        _record = new GateRecord(count, salt, hash);
    }

    private static byte[] Derive(IReadOnlyList<string> keys, byte[] salt)
    {
        var input = Encoding.UTF8.GetBytes(string.Join("\u001F", keys));
        try { return Rfc2898DeriveBytes.Pbkdf2(input, salt, Iterations, HashAlgorithmName.SHA256, 32); }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    private sealed record GateRecord(int Count, byte[] Salt, byte[] Hash);
}
