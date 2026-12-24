using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using CampusLink.Core;

namespace CampusLink.App;

internal sealed partial class CampusService : IAsyncDisposable
{
    private readonly PeerDirectory _peers;
    private readonly EncryptedStateStore _storage;
    private readonly DeviceIdentity _identity;
    private readonly SecureLanNode _node;
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly ConcurrentDictionary<string, IncomingTransfer> _incoming = new();
    private readonly ConcurrentDictionary<string, (TrustedPeer Peer, WireMessage Offer)> _offered = new();
    private readonly ConcurrentDictionary<string, byte> _sending = new();
    private readonly CancellationTokenSource _stopping = new();
    private ChatState _state;
    private Task? _reconnectTask;

    private CampusService(PeerDirectory peers, EncryptedStateStore storage,
        DeviceIdentity identity, ChatState state)
    {
        _peers = peers;
        _storage = storage;
        _identity = identity;
        _state = state;
        _node = new SecureLanNode(identity);
        foreach (var peer in peers.Peers) _node.Trust(peer);
        _node.PeerConnected += peer =>
        {
            Changed?.Invoke();
            _ = SendPendingAsync(peer);
        };
        _node.PeerDisconnected += _ => Changed?.Invoke();
        _node.MessageReceived += ReceiveSafeAsync;
        _node.Error += message => Notice?.Invoke(message);
    }

    public event Action? Changed;
    public event Action<string>? Notice;
    public event Action<TrustedPeer, WireMessage>? FileOffered;

    public string Fingerprint => _identity.Fingerprint;
    public string HostName => Environment.MachineName + ".local";
    public string Invite => $"{HostName}|{Fingerprint}";
    public IReadOnlyList<TrustedPeer> Peers => _peers.Peers;
    public IReadOnlyList<GroupChat> Groups => _state.Groups.ToArray();
    public IReadOnlyList<BroadcastList> Broadcasts => _state.Broadcasts.ToArray();
    public IReadOnlyList<ChatItem> Messages => _state.Messages.ToArray();
    public IReadOnlyList<MessageReceipt> Receipts => _state.Receipts.ToArray();
    public IReadOnlyCollection<string> ConnectedFingerprints => _node.ConnectedFingerprints;

    public int UnreadCount(string chatId) => _state.Messages.Count(message =>
        message.ChatId == chatId && message.SenderFingerprint != Fingerprint &&
        !_state.ReadMessageIds.Contains(message.Id));

    public static async Task<CampusService> CreateAsync()
    {
        var directory = Path.Combine(FileSystem.AppDataDirectory, "CampusCalc");
        var secrets = new MauiSecretStore();
        var identity = await DeviceIdentity.LoadOrCreateAsync(secrets);
        var peers = new PeerDirectory(Path.Combine(directory, "peers.json"));
        await peers.LoadAsync();
        var storage = new EncryptedStateStore(Path.Combine(directory, "state.enc"), secrets);
        var state = await storage.LoadAsync();
        var service = new CampusService(peers, storage, identity, state);
        service._node.Start();
        service._reconnectTask = service.ReconnectLoopAsync();
        return service;
    }

    public async Task AddPeerAsync(string name, string invite)
    {
        var parts = invite.Trim().Split('|', 2);
        if (parts.Length != 2) throw new ArgumentException("Invite must be HOST|FINGERPRINT.");
        var peer = new TrustedPeer(name, parts[0], parts[1]).Normalize();
        if (!peer.IsValid) throw new ArgumentException("Invalid invite or name.");
        _node.Trust(peer);
        await _peers.SavePeerAsync(peer);
        Changed?.Invoke();
        await ConnectPeerAsync(peer);
    }

    public async Task RenamePeerAsync(string fingerprint, string name)
    {
        name = name.Trim();
        if (name.Length is 0 or > 80) throw new ArgumentException("Name must contain 1–80 characters.");
        var peer = _peers.Peers.SingleOrDefault(item => item.Fingerprint == fingerprint)
            ?? throw new ArgumentException("Friend was not found.");
        var renamed = peer with { Name = name };
        await _peers.SavePeerAsync(renamed);
        _node.Trust(renamed);
        Changed?.Invoke();
    }

    public async Task DeleteChatAsync(string chatId)
    {
        if (!_peers.Peers.Any(peer => PrivateChatId(Fingerprint, peer.Fingerprint) == chatId) &&
            !_state.Groups.Any(group => group.Id == chatId) &&
            !_state.Broadcasts.Any(broadcast => broadcast.Id == chatId))
            throw new ArgumentException("Chat was not found.");
        await _stateGate.WaitAsync();
        try
        {
            RemoveChatData(new HashSet<string> { chatId });
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
    }

    public async Task DeleteBroadcastAsync(string broadcastId)
    {
        await _stateGate.WaitAsync();
        try
        {
            if (_state.Broadcasts.RemoveAll(item => item.Id == broadcastId) == 0)
                throw new ArgumentException("Broadcast was not found.");
            RemoveChatData(new HashSet<string> { broadcastId });
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
    }

    public async Task DeleteGroupAsync(string groupId)
    {
        await _stateGate.WaitAsync();
        try
        {
            if (_state.Groups.RemoveAll(group => group.Id == groupId) == 0)
                throw new ArgumentException("Group was not found.");
            if (!_state.DeletedGroupIds.Contains(groupId)) _state.DeletedGroupIds.Add(groupId);
            RemoveChatData(new HashSet<string> { groupId }, removeGroupInvites: true);
            foreach (var broadcast in _state.Broadcasts)
                broadcast.ChatIds.RemoveAll(id => id == groupId);
            var emptyBroadcasts = _state.Broadcasts.Where(broadcast => broadcast.ChatIds.Count == 0)
                .Select(broadcast => broadcast.Id).ToHashSet();
            if (emptyBroadcasts.Count > 0) RemoveChatData(emptyBroadcasts);
            _state.Broadcasts.RemoveAll(broadcast => emptyBroadcasts.Contains(broadcast.Id));
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
    }

    public async Task RemovePeerAsync(string fingerprint)
    {
        var peer = _peers.Peers.SingleOrDefault(item => item.Fingerprint == fingerprint)
            ?? throw new ArgumentException("Friend was not found.");
        await _node.UntrustAsync(fingerprint);
        await _peers.RemovePeerAsync(fingerprint);
        await _stateGate.WaitAsync();
        try
        {
            var groups = _state.Groups.Where(group => group.Members.Contains(fingerprint)).ToArray();
            var chatIds = groups.Select(group => group.Id)
                .Append(PrivateChatId(Fingerprint, peer.Fingerprint)).ToHashSet();
            RemoveChatData(chatIds, removeGroupInvites: true);
            _state.Groups.RemoveAll(group => chatIds.Contains(group.Id));
            foreach (var broadcast in _state.Broadcasts)
                broadcast.ChatIds.RemoveAll(chatIds.Contains);
            var emptyBroadcasts = _state.Broadcasts.Where(broadcast => broadcast.ChatIds.Count == 0)
                .Select(broadcast => broadcast.Id).ToHashSet();
            if (emptyBroadcasts.Count > 0) RemoveChatData(emptyBroadcasts);
            _state.Broadcasts.RemoveAll(broadcast => emptyBroadcasts.Contains(broadcast.Id));
            _state.Outbox.RemoveAll(item => item.RecipientFingerprint == fingerprint);
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
    }

    private void RemoveChatData(IReadOnlySet<string> chatIds, bool removeGroupInvites = false)
    {
        var removedIds = _state.Messages.Where(item => chatIds.Contains(item.ChatId))
            .Select(item => item.Id).ToHashSet();
        _state.Messages.RemoveAll(item => chatIds.Contains(item.ChatId));
        _state.Outbox.RemoveAll(item => chatIds.Contains(item.Message.ChatId) &&
            (removeGroupInvites || item.Message.Kind != "group"));
        _state.OutgoingFiles.RemoveAll(item => chatIds.Contains(item.ChatId));
        _state.Receipts.RemoveAll(item => removedIds.Contains(item.MessageId));
        _state.ReadMessageIds.RemoveAll(id => removedIds.Contains(id));
    }

    public async Task ConnectPeerAsync(TrustedPeer peer)
    {
        try { await _node.ConnectAsync(peer, cancellationToken: _stopping.Token); }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or OperationCanceledException)
        {
            if (_stopping.IsCancellationRequested) return;
            try
            {
                // Earlier CampusLink builds listen on 5050. The calculator build listens on 5051.
                await _node.ConnectAsync(peer, 5050, _stopping.Token);
            }
            catch (Exception oldPortError) when (oldPortError is IOException or
                System.Net.Sockets.SocketException or OperationCanceledException)
            {
                if (!_stopping.IsCancellationRequested)
                    Notice?.Invoke($"Could not connect to {peer.Name}: {oldPortError.Message}");
            }
        }
    }

    public static string PrivateChatId(string first, string second)
    {
        var names = new[] { first, second };
        Array.Sort(names, StringComparer.Ordinal);
        return $"private:{names[0]}:{names[1]}";
    }

    public async Task SendTextAsync(string chatId, string text)
    {
        text = text.Trim();
        if (text.Length is 0 or > 8000) throw new ArgumentException("Message must contain 1–8000 characters.");
        if (_state.Broadcasts.Any(broadcast => broadcast.Id == chatId))
        {
            await SendBroadcastTextAsync(chatId, text);
            return;
        }
        var recipients = RecipientsFor(chatId);
        var message = new WireMessage(Guid.NewGuid(), "text", chatId, Fingerprint, DateTimeOffset.UtcNow, text);
        await _stateGate.WaitAsync();
        try
        {
            _state.Messages.Add(new ChatItem(message.Id, chatId, Fingerprint, message.SentAt, "text", text));
            foreach (var recipient in recipients)
            {
                _state.Outbox.Add(new PendingDelivery(recipient, message));
                _state.Receipts.Add(new MessageReceipt(message.Id, recipient));
            }
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        foreach (var recipient in recipients) await TrySendAsync(recipient, message);
    }

    private async Task SendBroadcastTextAsync(string broadcastId, string text)
    {
        List<(string Recipient, WireMessage Message)> sends = [];
        await _stateGate.WaitAsync();
        try
        {
            var broadcast = _state.Broadcasts.SingleOrDefault(item => item.Id == broadcastId)
                ?? throw new ArgumentException("Broadcast was not found.");
            var targets = broadcast.ChatIds.Distinct(StringComparer.Ordinal).ToArray();
            if (targets.Length == 0) throw new ArgumentException("Add a group or friend to this broadcast.");
            var deliveries = targets.Select(id => (Id: id, Recipients: RecipientsFor(id))).ToArray();
            var sentAt = DateTimeOffset.UtcNow;
            foreach (var (targetId, recipients) in deliveries)
            {
                var message = new WireMessage(Guid.NewGuid(), "text", targetId, Fingerprint, sentAt, text);
                _state.Messages.Add(new ChatItem(message.Id, targetId, Fingerprint, sentAt, "text", text));
                foreach (var recipient in recipients.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    _state.Outbox.Add(new PendingDelivery(recipient, message));
                    _state.Receipts.Add(new MessageReceipt(message.Id, recipient));
                    sends.Add((recipient, message));
                }
            }
            _state.Messages.Add(new ChatItem(Guid.NewGuid(), broadcastId, Fingerprint,
                sentAt, "broadcast", text));
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        foreach (var (recipient, message) in sends) await TrySendAsync(recipient, message);
    }

    public async Task<BroadcastList> CreateBroadcastAsync(string name, IEnumerable<string> chatIds)
    {
        name = name.Trim();
        if (name.Length is 0 or > 80) throw new ArgumentException("Name must contain 1–80 characters.");
        var targets = chatIds.Distinct(StringComparer.Ordinal).ToList();
        if (targets.Count == 0) throw new ArgumentException("Select at least one group or friend.");
        foreach (var target in targets) RecipientsFor(target);
        var broadcast = new BroadcastList("broadcast:" + Guid.NewGuid().ToString("N"), name, targets);
        await _stateGate.WaitAsync();
        try
        {
            _state.Broadcasts.Add(broadcast);
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        return broadcast;
    }

    public async Task<GroupChat> CreateGroupAsync(string name, IEnumerable<string> memberFingerprints)
    {
        name = name.Trim();
        if (name.Length is 0 or > 80) throw new ArgumentException("Group name must contain 1–80 characters.");
        var members = memberFingerprints.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (members.Count < 1 || members.Any(id => !_peers.Peers.Any(peer => peer.Fingerprint == id)))
            throw new ArgumentException("Select at least one paired friend.");
        members.Add(Fingerprint);
        var group = new GroupChat(Guid.NewGuid().ToString("N"), name, members);
        var message = new WireMessage(Guid.NewGuid(), "group", group.Id, Fingerprint,
            DateTimeOffset.UtcNow, JsonSerializer.Serialize(group));
        await _stateGate.WaitAsync();
        try
        {
            _state.Groups.Add(group);
            foreach (var member in members.Where(id => id != Fingerprint))
                _state.Outbox.Add(new PendingDelivery(member, message));
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        foreach (var member in members.Where(id => id != Fingerprint)) await TrySendAsync(member, message);
        return group;
    }

    private List<string> RecipientsFor(string chatId)
    {
        if (chatId.StartsWith("private:", StringComparison.Ordinal))
        {
            var peer = _peers.Peers.SingleOrDefault(p => chatId == PrivateChatId(Fingerprint, p.Fingerprint));
            return peer is null ? throw new ArgumentException("Unknown private chat.") : [peer.Fingerprint];
        }
        var group = _state.Groups.SingleOrDefault(g => g.Id == chatId)
            ?? throw new ArgumentException("Unknown group.");
        return group.Members.Where(id => id != Fingerprint).ToList();
    }

    private async Task ReconnectLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(_stopping.Token))
                foreach (var peer in _peers.Peers)
                    if (!_node.ConnectedFingerprints.Contains(peer.Fingerprint))
                        _ = ConnectPeerAsync(peer);
        }
        catch (OperationCanceledException) { }
    }

    private async Task SendPendingAsync(TrustedPeer peer)
    {
        var messages = _state.Outbox.Where(item => item.RecipientFingerprint == peer.Fingerprint).Select(item => item.Message).ToArray();
        foreach (var message in messages) await TrySendAsync(peer.Fingerprint, message);
        var files = _state.OutgoingFiles.Where(item => item.RecipientFingerprint == peer.Fingerprint).ToArray();
        foreach (var file in files) await SendOfferAsync(file);
    }

    private async Task TrySendAsync(string peerFingerprint, WireMessage message)
    {
        if (!_node.ConnectedFingerprints.Contains(peerFingerprint)) return;
        try
        {
            await _node.SendAsync(peerFingerprint, message, _stopping.Token);
            if (message.Kind == "text")
            {
                await _stateGate.WaitAsync(_stopping.Token);
                try
                {
                    var index = _state.Receipts.FindIndex(receipt => receipt.MessageId == message.Id &&
                        receipt.RecipientFingerprint == peerFingerprint && receipt.SentAt is null);
                    if (index >= 0)
                    {
                        _state.Receipts[index] = _state.Receipts[index] with { SentAt = DateTimeOffset.UtcNow };
                        await _storage.SaveAsync(_state);
                    }
                }
                finally { _stateGate.Release(); }
                Changed?.Invoke();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
        {
            if (!_stopping.IsCancellationRequested) Notice?.Invoke($"Delivery paused: {ex.Message}");
        }
    }

    private async Task ReceiveSafeAsync(TrustedPeer peer, WireMessage message)
    {
        try
        {
            if (!_peers.Peers.Any(item => item.Fingerprint == peer.Fingerprint))
                throw new InvalidDataException("Friend has been removed.");
            if (!string.Equals(message.Sender, peer.Fingerprint, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Message sender did not match the TLS identity.");
            switch (message.Kind)
            {
                case "ack": await ReceiveAckAsync(peer, message); break;
                case "seen": await ReceiveSeenAsync(peer, message); break;
                case "text": await ReceiveTextAsync(peer, message); break;
                case "group": await ReceiveGroupAsync(peer, message); break;
                case "file-offer": await ReceiveFileOfferAsync(peer, message); break;
                case "file-ready": await ReceiveFileReadyAsync(peer, message); break;
                case "file-chunk": await ReceiveFileChunkAsync(peer, message); break;
                case "file-complete": await ReceiveFileCompleteAsync(peer, message); break;
            }
        }
        catch (Exception ex)
        {
            Notice?.Invoke($"Rejected data from {peer.Name}: {ex.Message}");
        }
    }

    private async Task ReceiveAckAsync(TrustedPeer peer, WireMessage ack)
    {
        await _stateGate.WaitAsync();
        try
        {
            var pending = _state.Outbox.FirstOrDefault(item => item.RecipientFingerprint == peer.Fingerprint &&
                item.Message.Id == ack.Id);
            if (pending is not null)
            {
                if (pending.Message.Kind == "text")
                {
                    var index = _state.Receipts.FindIndex(receipt => receipt.MessageId == ack.Id &&
                        receipt.RecipientFingerprint == peer.Fingerprint);
                    if (index >= 0)
                        _state.Receipts[index] = _state.Receipts[index] with
                        {
                            SentAt = _state.Receipts[index].SentAt ?? DateTimeOffset.UtcNow,
                            DeliveredAt = _state.Receipts[index].DeliveredAt ?? DateTimeOffset.UtcNow
                        };
                }
                _state.Outbox.RemoveAll(item => item.RecipientFingerprint == peer.Fingerprint && item.Message.Id == ack.Id);
                await _storage.SaveAsync(_state);
            }
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
    }

    private Task SendAckAsync(TrustedPeer peer, WireMessage message) =>
        TrySendAsync(peer.Fingerprint, new WireMessage(message.Id, "ack", message.ChatId,
            Fingerprint, DateTimeOffset.UtcNow));

    public async Task MarkSeenAsync(string chatId)
    {
        List<(string Recipient, WireMessage Message)> notices = [];
        await _stateGate.WaitAsync();
        try
        {
            foreach (var message in _state.Messages.Where(item => item.ChatId == chatId &&
                         item.Kind == "text" && item.SenderFingerprint != Fingerprint &&
                         !_state.ReadMessageIds.Contains(item.Id)))
            {
                _state.ReadMessageIds.Add(message.Id);
                var notice = new WireMessage(message.Id, "seen", chatId, Fingerprint, DateTimeOffset.UtcNow);
                _state.Outbox.Add(new PendingDelivery(message.SenderFingerprint, notice));
                notices.Add((message.SenderFingerprint, notice));
            }
            if (notices.Count > 0) await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        if (notices.Count > 0) Changed?.Invoke();
        foreach (var (recipient, notice) in notices) await TrySendAsync(recipient, notice);
    }

    private async Task ReceiveSeenAsync(TrustedPeer peer, WireMessage message)
    {
        await _stateGate.WaitAsync();
        try
        {
            var original = _state.Messages.FirstOrDefault(item => item.Id == message.Id &&
                item.ChatId == message.ChatId && item.Kind == "text" && item.SenderFingerprint == Fingerprint);
            if (original is null) throw new InvalidDataException("Unknown seen receipt.");
            var index = _state.Receipts.FindIndex(receipt => receipt.MessageId == message.Id &&
                receipt.RecipientFingerprint == peer.Fingerprint);
            if (index < 0)
            {
                var expected = original.ChatId.StartsWith("private:", StringComparison.Ordinal)
                    ? original.ChatId == PrivateChatId(Fingerprint, peer.Fingerprint)
                    : _state.Groups.Any(group => group.Id == original.ChatId && group.Members.Contains(peer.Fingerprint));
                if (!expected) throw new InvalidDataException("Unexpected seen recipient.");
                _state.Receipts.Add(new MessageReceipt(message.Id, peer.Fingerprint,
                    DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
                await _storage.SaveAsync(_state);
            }
            else
            {
                var receipt = _state.Receipts[index];
                if (receipt.SeenAt is null)
                {
                    var now = DateTimeOffset.UtcNow;
                    _state.Receipts[index] = receipt with
                    {
                        SentAt = receipt.SentAt ?? now,
                        DeliveredAt = receipt.DeliveredAt ?? now,
                        SeenAt = now
                    };
                    await _storage.SaveAsync(_state);
                }
            }
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        await SendAckAsync(peer, message);
    }

    private async Task ReceiveTextAsync(TrustedPeer peer, WireMessage message)
    {
        if (string.IsNullOrWhiteSpace(message.Text) || message.Text.Length > 8000)
            throw new InvalidDataException("Invalid text message.");
        if (message.ChatId.StartsWith("private:", StringComparison.Ordinal))
        {
            if (message.ChatId != PrivateChatId(Fingerprint, peer.Fingerprint))
                throw new InvalidDataException("Invalid private chat.");
        }
        else if (!_state.Groups.Any(g => g.Id == message.ChatId && g.Members.Contains(peer.Fingerprint)))
            throw new InvalidDataException("Sender is not in this group.");

        await _stateGate.WaitAsync();
        try
        {
            if (!_state.Messages.Any(item => item.Id == message.Id))
            {
                _state.Messages.Add(new ChatItem(message.Id, message.ChatId, peer.Fingerprint,
                    message.SentAt, "text", message.Text));
                await _storage.SaveAsync(_state);
            }
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        await SendAckAsync(peer, message);
    }

    private async Task ReceiveGroupAsync(TrustedPeer peer, WireMessage message)
    {
        var group = JsonSerializer.Deserialize<GroupChat>(message.Text ?? "")
            ?? throw new InvalidDataException("Invalid group invite.");
        if (group.Id != message.ChatId || group.Name.Length is 0 or > 80 ||
            !group.Members.Contains(Fingerprint) || !group.Members.Contains(peer.Fingerprint))
            throw new InvalidDataException("Invalid group members.");
        await _stateGate.WaitAsync();
        try
        {
            if (!_state.DeletedGroupIds.Contains(group.Id) && !_state.Groups.Any(g => g.Id == group.Id))
            {
                _state.Groups.Add(group);
                await _storage.SaveAsync(_state);
            }
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        await SendAckAsync(peer, message);
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        if (_reconnectTask is not null) await _reconnectTask;
        await _node.DisposeAsync();
        _identity.Dispose();
        _stopping.Dispose();
        _stateGate.Dispose();
    }

    private sealed record IncomingTransfer(TrustedPeer Peer, WireMessage Offer, string PartialPath)
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }
}
