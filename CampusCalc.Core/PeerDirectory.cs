using System.Text.Json;

namespace CampusLink.Core;

public sealed class PeerDirectory
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<TrustedPeer> _peers = [];

    public PeerDirectory(string path) => _path = path;

    public IReadOnlyList<TrustedPeer> Peers => _peers.ToArray();

    public async Task LoadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!File.Exists(_path)) return;
            var json = await File.ReadAllTextAsync(_path);
            var loaded = JsonSerializer.Deserialize<List<TrustedPeer>>(json) ?? [];
            _peers = loaded.Select(peer => peer.Normalize()).Where(peer => peer.IsValid).ToList();
        }
        finally { _gate.Release(); }
    }

    public async Task SavePeerAsync(TrustedPeer peer)
    {
        var normalized = peer.Normalize();
        if (!normalized.IsValid) throw new ArgumentException("Invalid peer.", nameof(peer));
        await _gate.WaitAsync();
        try
        {
            _peers.RemoveAll(existing => existing.Fingerprint == normalized.Fingerprint);
            _peers.Add(normalized);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(_peers));
            File.Move(temp, _path, true);
        }
        finally { _gate.Release(); }
    }

    public async Task RemovePeerAsync(string fingerprint)
    {
        await _gate.WaitAsync();
        try
        {
            if (_peers.RemoveAll(peer => peer.Fingerprint == fingerprint) == 0) return;
            var temp = _path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(_peers));
            File.Move(temp, _path, true);
        }
        finally { _gate.Release(); }
    }
}
