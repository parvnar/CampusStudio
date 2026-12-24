namespace CampusLink.Core;

public sealed class ChatState
{
    public List<ChatItem> Messages { get; set; } = [];
    public List<PendingDelivery> Outbox { get; set; } = [];
    public List<GroupChat> Groups { get; set; } = [];
    public List<string> DeletedGroupIds { get; set; } = [];
    public List<BroadcastList> Broadcasts { get; set; } = [];
    public List<OutgoingFile> OutgoingFiles { get; set; } = [];
    public List<MessageReceipt> Receipts { get; set; } = [];
    public List<Guid> ReadMessageIds { get; set; } = [];
}

public sealed record ChatItem(
    Guid Id,
    string ChatId,
    string SenderFingerprint,
    DateTimeOffset SentAt,
    string Kind,
    string Text,
    string? FileName = null,
    string? LocalPath = null);

public sealed record PendingDelivery(string RecipientFingerprint, WireMessage Message);

public sealed record GroupChat(string Id, string Name, List<string> Members);

public sealed record BroadcastList(string Id, string Name, List<string> ChatIds);

public sealed record MessageReceipt(
    Guid MessageId,
    string RecipientFingerprint,
    DateTimeOffset? SentAt = null,
    DateTimeOffset? DeliveredAt = null,
    DateTimeOffset? SeenAt = null);

public sealed record OutgoingFile(
    string FileId,
    string RecipientFingerprint,
    string ChatId,
    string SourcePath,
    string FileName,
    long FileLength,
    string Sha256);
