using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using ServerBot.Data.Entities;
using ServerBot.Models;

namespace ServerBot.Data;

public sealed class ServerBotDbContext : DbContext
{
    private static readonly JsonSerializerOptions FormJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public ServerBotDbContext(DbContextOptions<ServerBotDbContext> options)
        : base(options)
    {
    }

    public DbSet<QueuedMessage> Messages => Set<QueuedMessage>();
    public DbSet<BotSettingEntity> Settings => Set<BotSettingEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var utcConverter = new ValueConverter<DateTimeOffset, DateTimeOffset>(
            v => v.ToUniversalTime(),
            v => v.ToUniversalTime());

        var nullableUtcConverter = new ValueConverter<DateTimeOffset?, DateTimeOffset?>(
            v => v.HasValue ? v.Value.ToUniversalTime() : null,
            v => v.HasValue ? v.Value.ToUniversalTime() : null);

        var formDataConverter = new ValueConverter<ExtractedFormData?, string?>(
            v => v == null ? null : JsonSerializer.Serialize(v, FormJsonOptions),
            v => string.IsNullOrWhiteSpace(v) ? null : JsonSerializer.Deserialize<ExtractedFormData>(v, FormJsonOptions));

        var formDataComparer = new ValueComparer<ExtractedFormData?>(
            (l, r) => JsonSerializer.Serialize(l, FormJsonOptions) == JsonSerializer.Serialize(r, FormJsonOptions),
            v => v == null ? 0 : JsonSerializer.Serialize(v, FormJsonOptions).GetHashCode(StringComparison.Ordinal),
            v => v == null ? null : JsonSerializer.Deserialize<ExtractedFormData>(JsonSerializer.Serialize(v, FormJsonOptions), FormJsonOptions));

        modelBuilder.Entity<BotSettingEntity>(entity =>
        {
            entity.ToTable("serverbot_settings");
            entity.HasKey(e => e.Key).HasName("serverbot_settings_pkey");

            entity.Property(e => e.Key)
                .HasColumnName("key")
                .IsRequired();

            entity.Property(e => e.Value)
                .HasColumnName("value")
                .IsRequired();

            entity.Property(e => e.UpdatedAt)
                .HasColumnName("updated_at")
                .HasConversion(utcConverter)
                .HasDefaultValueSql("NOW()")
                .IsRequired();
        });

        modelBuilder.Entity<QueuedMessage>(entity =>
        {
            entity.ToTable("serverbot_messages");
            entity.HasKey(e => e.Id).HasName("serverbot_messages_pkey");

            entity.Property(e => e.Id)
                .HasColumnName("id")
                .IsRequired();

            entity.Property(e => e.Channel)
                .HasColumnName("channel")
                .HasDefaultValue(TelegramChannels.Ipaja)
                .IsRequired();

            entity.Property(e => e.MessageType)
                .HasColumnName("message_type")
                .HasDefaultValue("text")
                .IsRequired();

            entity.Property(e => e.TelegramUpdateId)
                .HasColumnName("telegram_update_id")
                .IsRequired();

            entity.Property(e => e.TelegramMessageId)
                .HasColumnName("telegram_message_id")
                .IsRequired();

            entity.Property(e => e.ChatId)
                .HasColumnName("chat_id")
                .IsRequired();

            entity.Property(e => e.ChatTitle)
                .HasColumnName("chat_title");

            entity.Property(e => e.SenderId)
                .HasColumnName("sender_id");

            entity.Property(e => e.SenderUsername)
                .HasColumnName("sender_username");

            entity.Property(e => e.SenderName)
                .HasColumnName("sender_name");

            entity.Property(e => e.Text)
                .HasColumnName("text")
                .IsRequired();

            entity.Property(e => e.Caption)
                .HasColumnName("caption");

            entity.Property(e => e.TelegramFileId)
                .HasColumnName("telegram_file_id");

            entity.Property(e => e.ImageFileName)
                .HasColumnName("image_file_name");

            entity.Property(e => e.ImageMimeType)
                .HasColumnName("image_mime_type");

            entity.Property(e => e.ImageSizeBytes)
                .HasColumnName("image_size_bytes");

            entity.Property(e => e.ImageBase64)
                .HasColumnName("image_base64");

            entity.Property(e => e.FormData)
                .HasColumnName("form_data")
                .HasColumnType("jsonb")
                .HasConversion(formDataConverter, formDataComparer);

            entity.Property(e => e.FormExtractionError)
                .HasColumnName("form_extraction_error");

            entity.Property(e => e.ConfirmationMessageId)
                .HasColumnName("confirmation_message_id");

            entity.Property(e => e.ConfirmedAtUtc)
                .HasColumnName("confirmed_at_utc")
                .HasConversion(nullableUtcConverter);

            entity.Property(e => e.ConfirmedByUserId)
                .HasColumnName("confirmed_by_user_id");

            entity.Property(e => e.ConfirmedByName)
                .HasColumnName("confirmed_by_name");

            entity.Property(e => e.ReceivedAtUtc)
                .HasColumnName("received_at_utc")
                .HasConversion(utcConverter)
                .IsRequired();

            entity.Property(e => e.Status)
                .HasColumnName("status")
                .HasConversion<string>()
                .ValueGeneratedNever()
                .IsRequired();

            entity.Property(e => e.ReadAtUtc)
                .HasColumnName("read_at_utc")
                .HasConversion(nullableUtcConverter);

            entity.Property(e => e.AttemptCount)
                .HasColumnName("attempt_count")
                .HasDefaultValue(0)
                .IsRequired();

            entity.Property(e => e.LastAttemptAtUtc)
                .HasColumnName("last_attempt_at_utc")
                .HasConversion(nullableUtcConverter);

            entity.Property(e => e.LastError)
                .HasColumnName("last_error");

            entity.Property(e => e.AcknowledgedAtUtc)
                .HasColumnName("acknowledged_at_utc")
                .HasConversion(nullableUtcConverter);

            entity.Property(e => e.AckResponse)
                .HasColumnName("ack_response");

            entity.HasIndex(e => new { e.Channel, e.Status, e.ReceivedAtUtc })
                .HasDatabaseName("idx_serverbot_messages_channel_status_received");

            entity.HasIndex(e => e.ReceivedAtUtc)
                .HasDatabaseName("idx_serverbot_messages_unread")
                .HasFilter("status = 'Unread'");

            entity.HasIndex(e => new { e.Channel, e.ChatId, e.ConfirmationMessageId })
                .HasDatabaseName("idx_serverbot_messages_confirmation_msg")
                .HasFilter("confirmation_message_id IS NOT NULL");

            entity.HasIndex(e => e.ReadAtUtc)
                .IsDescending()
                .HasDatabaseName("idx_serverbot_messages_read")
                .HasFilter("status = 'Read'");
        });
    }
}
