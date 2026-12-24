namespace CampusLink.Core;

public sealed record WireMessage(
    Guid Id,
    string Kind,
    string ChatId,
    string Sender,
    DateTimeOffset SentAt,
    string? Text = null,
    string? FileId = null,
    string? FileName = null,
    long? FileLength = null,
    long? Offset = null,
    string? Data = null,
    string? Sha256 = null);
