using Microsoft.EntityFrameworkCore;
using Npgsql;
using ServerBot.Data;
using ServerBot.Models;

namespace ServerBot.Services;

public sealed class PostgresMessageStore : IMessageStore
{
    private readonly IDbContextFactory<ServerBotDbContext> _dbFactory;
    private readonly DatabaseService _database;
    private readonly ILogger<PostgresMessageStore> _logger;

    public PostgresMessageStore(
        IDbContextFactory<ServerBotDbContext> dbFactory,
        DatabaseService database,
        ILogger<PostgresMessageStore> logger)
    {
        _dbFactory = dbFactory;
        _database = database;
        _logger = logger;
    }

    public async Task<bool> ExistsAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Messages.AnyAsync(m => m.Id == messageId, cancellationToken);
    }

    public async Task<bool> EnqueueAsync(QueuedMessage message, CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        if (await db.Messages.AnyAsync(m => m.Id == message.Id, cancellationToken))
        {
            return false;
        }

        // Preserve caller-assigned status (e.g. AwaitingConfirmation for form images, Unread for plain text).
        db.Messages.Add(message);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    public async Task<QueuedMessage?> GetByIdAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
    }

    public async Task<QueuedMessage?> GetByConfirmationMessageAsync(
        string channel,
        long chatId,
        int confirmationMessageId,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        return await db.Messages
            .AsNoTracking()
            .FirstOrDefaultAsync(
                m => m.Channel == channel &&
                     m.ChatId == chatId &&
                     (m.ConfirmationMessageId == confirmationMessageId || m.TelegramMessageId == confirmationMessageId),
                cancellationToken);
    }

    public async Task<QueuedMessage?> GetLatestAwaitingConfirmationForUserAsync(
        string channel,
        long chatId,
        long? senderId,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        return await db.Messages
            .AsNoTracking()
            .Where(m => m.Channel == channel &&
                        m.ChatId == chatId &&
                        m.MessageType == "image_form" &&
                        m.Status == MessageDeliveryStatus.AwaitingConfirmation &&
                        (senderId == null || m.SenderId == null || m.SenderId == senderId))
            .OrderByDescending(m => m.ReceivedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<QueuedMessage>> GetAllAsync(
        MessageDeliveryStatus? status = null,
        int? limit = null,
        string? channel = null,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        IQueryable<QueuedMessage> query = db.Messages.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(channel))
        {
            query = query.Where(m => m.Channel == channel);
        }

        if (status.HasValue)
        {
            query = query.Where(m => m.Status == status.Value);
            if (status.Value == MessageDeliveryStatus.Unread)
            {
                query = query.Where(m => m.MessageType != "image_form" || m.ConfirmedAtUtc != null);
            }
        }

        query = query.OrderByDescending(m => m.ReceivedAtUtc);

        if (limit.HasValue)
        {
            query = query.Take(Math.Max(1, limit.Value));
        }

        return await query.ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<QueuedMessage>> GetAwaitingConfirmationAsync(
        string? channel = null,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        IQueryable<QueuedMessage> query = db.Messages
            .AsNoTracking()
            .Where(m => m.Status == MessageDeliveryStatus.AwaitingConfirmation);

        if (!string.IsNullOrWhiteSpace(channel))
        {
            query = query.Where(m => m.Channel == channel);
        }

        return await query
            .OrderByDescending(m => m.ReceivedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<QueuedMessage>> GetUnreadAsync(
        string? channel = null,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        IQueryable<QueuedMessage> query = db.Messages
            .AsNoTracking()
            .Where(m => m.Status == MessageDeliveryStatus.Unread &&
                        (m.MessageType != "image_form" || m.ConfirmedAtUtc != null));

        if (!string.IsNullOrWhiteSpace(channel))
        {
            query = query.Where(m => m.Channel == channel);
        }

        return await query
            .OrderBy(m => m.ReceivedAtUtc)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<QueuedMessage>> GetReadAsync(
        int limit = 50,
        string? channel = null,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        IQueryable<QueuedMessage> query = db.Messages
            .AsNoTracking()
            .Where(m => m.Status == MessageDeliveryStatus.Read);

        if (!string.IsNullOrWhiteSpace(channel))
        {
            query = query.Where(m => m.Channel == channel);
        }

        return await query
            .OrderByDescending(m => m.ReadAtUtc)
            .ThenByDescending(m => m.ReceivedAtUtc)
            .Take(Math.Max(1, limit))
            .ToListAsync(cancellationToken);
    }

    public async Task SetConfirmationMessageIdAsync(
        string messageId,
        int confirmationMessageId,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
        if (entity is not null)
        {
            entity.ConfirmationMessageId = confirmationMessageId;
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task SaveExtractionAsync(
        QueuedMessage message,
        ExtractedFormData formData,
        string? updatedText = null,
        CancellationToken cancellationToken = default)
    {
        await UpdateFormDataAsync(message.Id, formData, updatedText, cancellationToken);

        message.FormData = formData;
        message.FormExtractionError = null;
        if (updatedText is not null)
        {
            message.Text = updatedText;
        }
    }

    public async Task UpdateFormDataAsync(
        string messageId,
        ExtractedFormData formData,
        string? updatedText = null,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
        if (entity is not null)
        {
            entity.FormData = formData;
            entity.FormExtractionError = null;
            if (updatedText is not null)
            {
                entity.Text = updatedText;
            }

            await db.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<QueuedMessage?> ConfirmFormAsync(
        string messageId,
        long? confirmedByUserId,
        string? confirmedByName,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        if (entity.Status == MessageDeliveryStatus.AwaitingConfirmation)
        {
            entity.Status = MessageDeliveryStatus.Unread;
            entity.ConfirmedAtUtc = DateTimeOffset.UtcNow;
            entity.ConfirmedByUserId = confirmedByUserId;
            entity.ConfirmedByName = confirmedByName;
            await db.SaveChangesAsync(cancellationToken);
        }

        return entity;
    }

    public async Task<QueuedMessage?> CancelFormAsync(
        string messageId,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
        if (entity is null)
        {
            return null;
        }

        if (entity.Status == MessageDeliveryStatus.AwaitingConfirmation)
        {
            entity.Status = MessageDeliveryStatus.Cancelled;
            await db.SaveChangesAsync(cancellationToken);
        }

        return entity;
    }

    public async Task RecordExtractionErrorAsync(
        QueuedMessage message,
        string error,
        CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.Messages.FirstOrDefaultAsync(m => m.Id == message.Id, cancellationToken);
        if (entity is not null)
        {
            entity.FormExtractionError = error;
            await db.SaveChangesAsync(cancellationToken);
        }

        message.FormExtractionError = error;
    }

    public async Task<MarkAsReadResult> MarkAsReadAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await _database.EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var entity = await db.Messages.FirstOrDefaultAsync(m => m.Id == messageId, cancellationToken);
        if (entity is null)
        {
            return new MarkAsReadResult(MarkAsReadOutcome.NotFound, Error: $"Message '{messageId}' was not found.");
        }

        if (entity.Status == MessageDeliveryStatus.Read)
        {
            return new MarkAsReadResult(MarkAsReadOutcome.AlreadyRead, entity);
        }

        if (entity.Status == MessageDeliveryStatus.AwaitingConfirmation)
        {
            return new MarkAsReadResult(
                MarkAsReadOutcome.InvalidState,
                entity,
                "Message is still awaiting confirmation on Telegram and cannot be marked as read yet.");
        }

        if (entity.Status == MessageDeliveryStatus.Cancelled)
        {
            return new MarkAsReadResult(
                MarkAsReadOutcome.InvalidState,
                entity,
                "Cancelled messages cannot be marked as read.");
        }

        var now = DateTimeOffset.UtcNow;
        entity.Status = MessageDeliveryStatus.Read;
        entity.ReadAtUtc = now;
        entity.AcknowledgedAtUtc = now;
        entity.AckResponse = "READ";

        await db.SaveChangesAsync(cancellationToken);
        return new MarkAsReadResult(MarkAsReadOutcome.MarkedAsRead, entity);
    }

    public async Task<QueueStats> GetStatsAsync(string? channel = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await _database.EnsureMigratedAsync(cancellationToken);
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

            IQueryable<QueuedMessage> query = db.Messages;
            if (!string.IsNullOrWhiteSpace(channel))
            {
                query = query.Where(m => m.Channel == channel);
            }

            var counts = await query
                .GroupBy(m => m.Status)
                .Select(g => new { Status = g.Key, Count = g.LongCount() })
                .ToListAsync(cancellationToken);

            var awaitingConfirmation = counts.FirstOrDefault(x => x.Status == MessageDeliveryStatus.AwaitingConfirmation)?.Count ?? 0L;
            var unread = counts.FirstOrDefault(x => x.Status == MessageDeliveryStatus.Unread)?.Count ?? 0L;
            var read = counts.FirstOrDefault(x => x.Status == MessageDeliveryStatus.Read)?.Count ?? 0L;
            var cancelled = counts.FirstOrDefault(x => x.Status == MessageDeliveryStatus.Cancelled)?.Count ?? 0L;
            return new QueueStats(awaitingConfirmation, unread, read, cancelled);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not query queue stats from PostgreSQL.");
            return new QueueStats(0, 0, 0, 0);
        }
    }

    public async Task<IReadOnlyDictionary<string, QueueStats>> GetStatsByChannelAsync(CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<string, QueueStats>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in TelegramChannels.All)
        {
            result[ch] = new QueueStats(0, 0, 0, 0);
        }

        try
        {
            await _database.EnsureMigratedAsync(cancellationToken);
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

            var counts = await db.Messages
                .GroupBy(m => new { m.Channel, m.Status })
                .Select(g => new { g.Key.Channel, g.Key.Status, Count = g.LongCount() })
                .ToListAsync(cancellationToken);

            foreach (var group in counts.GroupBy(x => x.Channel, StringComparer.OrdinalIgnoreCase))
            {
                var awaitingConfirmation = group.FirstOrDefault(x => x.Status == MessageDeliveryStatus.AwaitingConfirmation)?.Count ?? 0L;
                var unread = group.FirstOrDefault(x => x.Status == MessageDeliveryStatus.Unread)?.Count ?? 0L;
                var read = group.FirstOrDefault(x => x.Status == MessageDeliveryStatus.Read)?.Count ?? 0L;
                var cancelled = group.FirstOrDefault(x => x.Status == MessageDeliveryStatus.Cancelled)?.Count ?? 0L;
                result[group.Key] = new QueueStats(awaitingConfirmation, unread, read, cancelled);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not query per-channel queue stats from PostgreSQL.");
        }

        return result;
    }
}
