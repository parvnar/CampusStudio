using System.Security.Cryptography;
using System.Text;

namespace CampusLink.App;

internal sealed record SequenceRecord(int Count, byte[] Salt, byte[] Hash);

internal static class SequenceGate
{
    private const string StorageKey = "campuscalc.sequence.v1";
    private const int Iterations = 210_000;

    public static async Task<SequenceRecord?> LoadAsync()
    {
        var saved = await SecureStorage.Default.GetAsync(StorageKey);
        if (saved is null) return null;
        var parts = saved.Split(':');
        if (parts.Length != 3 || !int.TryParse(parts[0], out var count) || count is < 5 or > 12)
            return null;
        try
        {
            var salt = Convert.FromBase64String(parts[1]);
            var hash = Convert.FromBase64String(parts[2]);
            return salt.Length == 16 && hash.Length == 32 ? new SequenceRecord(count, salt, hash) : null;
        }
        catch (FormatException) { return null; }
    }

    public static async Task<SequenceRecord> SaveAsync(IReadOnlyList<string> keys)
    {
        if (keys.Count is < 5 or > 12 || keys.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Choose 5 to 12 calculator buttons.");
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Derive(keys, salt);
        var record = new SequenceRecord(keys.Count, salt, hash);
        await SecureStorage.Default.SetAsync(StorageKey,
            $"{record.Count}:{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}");
        return record;
    }

    public static bool Matches(SequenceRecord record, IReadOnlyList<string> keys)
    {
        if (keys.Count != record.Count) return false;
        var actual = Derive(keys, record.Salt);
        try { return CryptographicOperations.FixedTimeEquals(actual, record.Hash); }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }

    private static byte[] Derive(IReadOnlyList<string> keys, byte[] salt)
    {
        var text = string.Join("\u001F", keys);
        var bytes = Encoding.UTF8.GetBytes(text);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(bytes, salt, Iterations, HashAlgorithmName.SHA256, 32);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
