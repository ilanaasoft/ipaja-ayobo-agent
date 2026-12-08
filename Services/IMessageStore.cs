using ServerBot.Models;

namespace ServerBot.Services;

public interface IMessageStore
{
    Task<bool> ExistsAsync(string messageId, CancellationToken cancellationToken = default);
    Task<bool> EnqueueAsync(QueuedMessage message, CancellationToken cancellationToken = default);
    Task<QueuedMessage?> GetByIdAsync(string messageId, CancellationToken cancellationToken = default);
    Task<QueuedMessage?> GetByConfirmationMessageAsync(string channel, long chatId, int confirmationMessageId, CancellationToken cancellationToken = default);
    Task<QueuedMessage?> GetLatestAwaitingConfirmationForUserAsync(string channel, long chatId, long? senderId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QueuedMessage>> GetAllAsync(MessageDeliveryStatus? status = null, int? limit = null, string? channel = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QueuedMessage>> GetAwaitingConfirmationAsync(string? channel = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QueuedMessage>> GetUnreadAsync(string? channel = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<QueuedMessage>> GetReadAsync(int limit = 50, string? channel = null, CancellationToken cancellationToken = default);
    Task SetConfirmationMessageIdAsync(string messageId, int confirmationMessageId, CancellationToken cancellationToken = default);
    Task SaveExtractionAsync(QueuedMessage message, ExtractedFormData formData, string? updatedText = null, CancellationToken cancellationToken = default);
    Task UpdateFormDataAsync(string messageId, ExtractedFormData formData, string? updatedText = null, CancellationToken cancellationToken = default);
    Task<QueuedMessage?> ConfirmFormAsync(string messageId, long? confirmedByUserId, string? confirmedByName, CancellationToken cancellationToken = default);
    Task<QueuedMessage?> CancelFormAsync(string messageId, CancellationToken cancellationToken = default);
    Task RecordExtractionErrorAsync(QueuedMessage message, string error, CancellationToken cancellationToken = default);
    Task<MarkAsReadResult> MarkAsReadAsync(string messageId, CancellationToken cancellationToken = default);
    Task<QueueStats> GetStatsAsync(string? channel = null, CancellationToken cancellationToken = default);
    Task<IReadOnlyDictionary<string, QueueStats>> GetStatsByChannelAsync(CancellationToken cancellationToken = default);
}
