using System.Security.Cryptography;
using CampusLink.Core;

namespace CampusLink.App;

internal sealed partial class CampusService
{
    public event Action<string, double>? TransferProgress;

    public async Task SendFileAsync(string chatId, string sourcePath, string? displayName = null)
    {
        if (!File.Exists(sourcePath)) throw new FileNotFoundException("File not found.", sourcePath);
        var broadcast = _state.Broadcasts.SingleOrDefault(item => item.Id == chatId);
        if (broadcast is not null)
        {
            var targets = broadcast.ChatIds.Distinct(StringComparer.Ordinal).ToArray();
            if (targets.Length == 0) throw new ArgumentException("Add a group or friend to this broadcast.");
            foreach (var target in targets) RecipientsFor(target);
            foreach (var target in targets) await SendFileAsync(target, sourcePath, displayName);
            await _stateGate.WaitAsync();
            try
            {
                var broadcastFileName = Path.GetFileName(displayName ?? sourcePath);
                _state.Messages.Add(new ChatItem(Guid.NewGuid(), chatId, Fingerprint,
                    DateTimeOffset.UtcNow, "broadcast", $"Sent {broadcastFileName}"));
                await _storage.SaveAsync(_state);
            }
            finally { _stateGate.Release(); }
            Changed?.Invoke();
            return;
        }
        var recipients = RecipientsFor(chatId);
        var info = new FileInfo(sourcePath);
        var fileName = Path.GetFileName(displayName ?? sourcePath);
        if (fileName.Length is 0 or > 240) throw new ArgumentException("Invalid file name.");
        await using var source = File.OpenRead(sourcePath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(source));
        var fileId = Guid.NewGuid().ToString("N");
        var files = recipients.Select(recipient => new OutgoingFile(fileId, recipient, chatId,
            sourcePath, fileName, info.Length, hash)).ToArray();

        await _stateGate.WaitAsync();
        try
        {
            _state.OutgoingFiles.AddRange(files);
            _state.Messages.Add(new ChatItem(Guid.NewGuid(), chatId, Fingerprint,
                DateTimeOffset.UtcNow, "file", $"Sent {fileName}", fileName));
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        foreach (var file in files) await SendOfferAsync(file);
    }

    private async Task SendOfferAsync(OutgoingFile file)
    {
        var offer = new WireMessage(Guid.NewGuid(), "file-offer", file.ChatId, Fingerprint,
            DateTimeOffset.UtcNow, FileId: file.FileId, FileName: file.FileName,
            FileLength: file.FileLength, Sha256: file.Sha256);
        await TrySendAsync(file.RecipientFingerprint, offer);
    }

    private static string TransferKey(string peerFingerprint, string fileId) =>
        peerFingerprint + ":" + fileId;

    private static bool ValidOffer(WireMessage offer) =>
        Guid.TryParseExact(offer.FileId, "N", out _) &&
        offer.FileName is { Length: > 0 and <= 240 } &&
        Path.GetFileName(offer.FileName) == offer.FileName &&
        offer.FileLength is >= 0 and <= 10_000_000_000 &&
        offer.Sha256 is { Length: 64 } && offer.Sha256.All(Uri.IsHexDigit);

    private async Task ReceiveFileOfferAsync(TrustedPeer peer, WireMessage offer)
    {
        if (!ValidOffer(offer) || !RecipientsFor(offer.ChatId).Contains(peer.Fingerprint))
            throw new InvalidDataException("Invalid file offer.");
        var key = TransferKey(peer.Fingerprint, offer.FileId!);
        if (!_offered.TryAdd(key, (peer, offer))) return;
        var partial = PartialPath(peer, offer.FileId!);
        if (File.Exists(partial)) await AcceptFileAsync(peer.Fingerprint, offer.FileId!);
        else FileOffered?.Invoke(peer, offer);
    }

    public async Task AcceptFileAsync(string peerFingerprint, string fileId)
    {
        var key = TransferKey(peerFingerprint, fileId);
        if (!_offered.TryRemove(key, out var entry))
            throw new InvalidOperationException("This file offer is no longer available.");
        var path = PartialPath(entry.Peer, fileId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) await File.WriteAllBytesAsync(path, []);
        var length = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (length > entry.Offer.FileLength)
            throw new InvalidDataException("Partial file exceeds offered size.");
        var transfer = new IncomingTransfer(entry.Peer, entry.Offer, path);
        _incoming[key] = transfer;
        if (length == entry.Offer.FileLength)
        {
            await CompleteIncomingAsync(key, transfer);
            return;
        }
        var ready = new WireMessage(Guid.NewGuid(), "file-ready", entry.Offer.ChatId,
            Fingerprint, DateTimeOffset.UtcNow, FileId: fileId, Offset: length);
        await TrySendAsync(peerFingerprint, ready);
    }

    public void DeclineFile(string peerFingerprint, string fileId) =>
        _offered.TryRemove(TransferKey(peerFingerprint, fileId), out _);

    private static string PartialPath(TrustedPeer peer, string fileId) =>
        Path.Combine(FileSystem.AppDataDirectory, "CampusCalc", "partial",
            peer.Fingerprint + "-" + fileId + ".part");

    private async Task ReceiveFileReadyAsync(TrustedPeer peer, WireMessage ready)
    {
        var file = _state.OutgoingFiles.SingleOrDefault(item =>
            item.RecipientFingerprint == peer.Fingerprint && item.FileId == ready.FileId);
        if (file is null || ready.Offset is null || ready.Offset < 0 || ready.Offset > file.FileLength)
            throw new InvalidDataException("Unexpected file resume request.");
        _ = StreamFileSafeAsync(file, ready.Offset.Value);
        await Task.CompletedTask;
    }

    private async Task StreamFileSafeAsync(OutgoingFile file, long offset)
    {
        var key = TransferKey(file.RecipientFingerprint, file.FileId);
        if (!_sending.TryAdd(key, 0)) return;
        try
        {
            await using var source = File.OpenRead(file.SourcePath);
            if (source.Length != file.FileLength)
                throw new InvalidDataException("Source file changed since it was offered.");
            source.Position = offset;
            var buffer = new byte[48 * 1024];
            while (source.Position < source.Length && !_stopping.IsCancellationRequested)
            {
                var position = source.Position;
                var read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, source.Length - position)), _stopping.Token);
                if (read == 0) throw new EndOfStreamException();
                var chunk = new WireMessage(Guid.NewGuid(), "file-chunk", file.ChatId, Fingerprint,
                    DateTimeOffset.UtcNow, FileId: file.FileId, Offset: position,
                    Data: Convert.ToBase64String(buffer, 0, read));
                await _node.SendAsync(file.RecipientFingerprint, chunk, _stopping.Token);
                TransferProgress?.Invoke(file.FileName, (double)source.Position / Math.Max(1, source.Length));
            }
            if (source.Length == 0)
            {
                var empty = new WireMessage(Guid.NewGuid(), "file-chunk", file.ChatId, Fingerprint,
                    DateTimeOffset.UtcNow, FileId: file.FileId, Offset: 0, Data: "");
                await _node.SendAsync(file.RecipientFingerprint, empty, _stopping.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or InvalidOperationException)
        {
            if (!_stopping.IsCancellationRequested) Notice?.Invoke($"Transfer paused: {ex.Message}");
        }
        finally { _sending.TryRemove(key, out _); }
    }

    private async Task ReceiveFileChunkAsync(TrustedPeer peer, WireMessage chunk)
    {
        if (chunk.FileId is null || chunk.Offset is null || chunk.Data is null || chunk.Data.Length > 65536)
            throw new InvalidDataException("Invalid file chunk.");
        var key = TransferKey(peer.Fingerprint, chunk.FileId);
        if (!_incoming.TryGetValue(key, out var transfer))
            throw new InvalidDataException("File was not accepted.");
        await transfer.Gate.WaitAsync();
        try
        {
            var data = Convert.FromBase64String(chunk.Data);
            await using (var file = new FileStream(transfer.PartialPath, FileMode.OpenOrCreate,
                FileAccess.Write, FileShare.None, 65536, true))
            {
                if (chunk.Offset != file.Length || file.Length + data.Length > transfer.Offer.FileLength)
                    throw new InvalidDataException("Unexpected file offset or size.");
                file.Position = file.Length;
                await file.WriteAsync(data);
                await file.FlushAsync();
            }
            var length = new FileInfo(transfer.PartialPath).Length;
            TransferProgress?.Invoke(transfer.Offer.FileName!, (double)length / Math.Max(1, transfer.Offer.FileLength!.Value));
            if (length == transfer.Offer.FileLength)
                await CompleteIncomingAsync(key, transfer);
        }
        finally
        {
            transfer.Gate.Release();
        }
    }

    private async Task CompleteIncomingAsync(string key, IncomingTransfer transfer)
    {
        await using var verify = File.OpenRead(transfer.PartialPath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(verify));
        if (!string.Equals(hash, transfer.Offer.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            verify.Close();
            File.Delete(transfer.PartialPath);
            _incoming.TryRemove(key, out _);
            throw new InvalidDataException("File checksum did not match; partial download was discarded.");
        }
        verify.Close();
        var receivedDir = Path.Combine(FileSystem.AppDataDirectory, "CampusCalc", "Received");
        Directory.CreateDirectory(receivedDir);
        var destination = Path.Combine(receivedDir, transfer.Offer.FileId + "-" + transfer.Offer.FileName);
        File.Move(transfer.PartialPath, destination, true);
        _incoming.TryRemove(key, out _);

        await _stateGate.WaitAsync();
        try
        {
            _state.Messages.Add(new ChatItem(Guid.NewGuid(), transfer.Offer.ChatId,
                transfer.Peer.Fingerprint, DateTimeOffset.UtcNow, "file",
                $"Received {transfer.Offer.FileName}", transfer.Offer.FileName,
                destination));
            await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        Changed?.Invoke();
        Notice?.Invoke($"Received {transfer.Offer.FileName} in {receivedDir}");
        await TrySendAsync(transfer.Peer.Fingerprint, new WireMessage(Guid.NewGuid(), "file-complete",
            transfer.Offer.ChatId, Fingerprint, DateTimeOffset.UtcNow, FileId: transfer.Offer.FileId));
    }

    private async Task ReceiveFileCompleteAsync(TrustedPeer peer, WireMessage complete)
    {
        string? completedSource = null;
        await _stateGate.WaitAsync();
        try
        {
            completedSource = _state.OutgoingFiles.FirstOrDefault(file => file.FileId == complete.FileId &&
                file.RecipientFingerprint == peer.Fingerprint)?.SourcePath;
            if (_state.OutgoingFiles.RemoveAll(file => file.FileId == complete.FileId &&
                    file.RecipientFingerprint == peer.Fingerprint) > 0)
                await _storage.SaveAsync(_state);
        }
        finally { _stateGate.Release(); }
        var outgoingDirectory = Path.Combine(FileSystem.AppDataDirectory, "CampusCalc", "Outgoing") +
            Path.DirectorySeparatorChar;
        if (completedSource is not null &&
            completedSource.StartsWith(outgoingDirectory, StringComparison.OrdinalIgnoreCase) &&
            !_state.OutgoingFiles.Any(file => file.SourcePath == completedSource))
            File.Delete(completedSource);
        Changed?.Invoke();
    }
}
