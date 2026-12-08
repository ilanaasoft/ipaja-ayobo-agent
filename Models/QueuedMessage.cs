using System.Text.Json.Serialization;

namespace ServerBot.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MessageDeliveryStatus
{
    Unread = 0,
    Read = 1,
    AwaitingConfirmation = 2,
    Cancelled = 3
}

public sealed class QueuedMessage
{
    public required string Id { get; init; }
    public string Channel { get; init; } = TelegramChannels.Ipaja;
    public string MessageType { get; init; } = "text";
    public int TelegramUpdateId { get; init; }
    public int TelegramMessageId { get; init; }
    public long ChatId { get; init; }
    public string? ChatTitle { get; init; }
    public long? SenderId { get; init; }
    public string? SenderUsername { get; init; }
    public string? SenderName { get; init; }
    public string Text { get; set; } = string.Empty;
    public string? Caption { get; init; }

    public string? TelegramFileId { get; init; }
    public string? ImageFileName { get; init; }
    public string? ImageMimeType { get; init; }
    public int? ImageSizeBytes { get; init; }
    public string? ImageBase64 { get; init; }

    public ExtractedFormData? FormData { get; set; }
    public string? FormExtractionError { get; set; }

    public int? ConfirmationMessageId { get; set; }
    public DateTimeOffset? ConfirmedAtUtc { get; set; }
    public long? ConfirmedByUserId { get; set; }
    public string? ConfirmedByName { get; set; }

    public DateTimeOffset ReceivedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public MessageDeliveryStatus Status { get; set; } = MessageDeliveryStatus.Unread;
    public DateTimeOffset? ReadAtUtc { get; set; }

    public int AttemptCount { get; set; }
    public DateTimeOffset? LastAttemptAtUtc { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset? AcknowledgedAtUtc { get; set; }
    public string? AckResponse { get; set; }
}

public sealed record QueueStats(
    long AwaitingConfirmationCount,
    long UnreadCount,
    long ReadCount,
    long CancelledCount);

public enum MarkAsReadOutcome
{
    MarkedAsRead,
    AlreadyRead,
    NotFound,
    InvalidState
}

public sealed record MarkAsReadResult(
    MarkAsReadOutcome Outcome,
    QueuedMessage? Message = null,
    string? Error = null);
