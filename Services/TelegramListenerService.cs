using System.Collections.Concurrent;
using ServerBot.Configuration;
using ServerBot.Models;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

namespace ServerBot.Services;

public sealed record BotStatus(
    string Channel,
    bool IsActive,
    string Mode,
    string? WebhookUrl,
    bool HasWebhookSecret,
    long? BotId,
    string? Username,
    string? FirstName,
    string? LastError);

public sealed record BotTokenUpdateResult(
    bool Success,
    string Channel,
    string? Mode = null,
    string? WebhookUrl = null,
    bool HasWebhookSecret = false,
    long? BotId = null,
    string? Username = null,
    string? FirstName = null,
    string? Error = null);

public sealed class TelegramListenerService : BackgroundService
{
    public const string LegacyBotTokenSettingKey = "telegram_bot_token";

    public static string GetTokenSettingKey(string channel) => $"telegram_bot_token_{channel}";
    public static string GetWebhookUrlSettingKey(string channel) => $"telegram_webhook_url_{channel}";
    public static string GetWebhookSecretSettingKey(string channel) => $"telegram_webhook_secret_{channel}";

    private static readonly UpdateType[] AllowedUpdateTypes =
    [
        UpdateType.Message,
        UpdateType.ChannelPost,
        UpdateType.CallbackQuery
    ];

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".heic", ".heif", ".gif", ".bmp"
    };

    private static readonly HashSet<string> ConfirmKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "confirm", "confirmed", "yes", "ok", "okay", "approve", "approved", "submit", "send"
    };

    private static readonly HashSet<string> CancelKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "cancel", "discard", "abort"
    };

    private enum PendingEditKind
    {
        SingleField,
        FormTitle,
        AddField,
        FreeTextCorrection
    }

    private sealed record PendingEditSession(
        string MessageId,
        PendingEditKind Kind,
        int? FieldIndex,
        int PromptMessageId,
        DateTimeOffset CreatedAtUtc);

    private sealed class ChannelRuntime
    {
        public ChannelRuntime(string channel)
        {
            Channel = channel;
        }

        public string Channel { get; }
        public SemaphoreSlim SwitchLock { get; } = new(1, 1);
        public CancellationTokenSource? PollingCts { get; set; }
        public ITelegramBotClient? BotClient { get; set; }
        public string? ActiveToken { get; set; }

        public bool IsActive { get; set; }
        public string Mode { get; set; } = "inactive";
        public string? WebhookUrl { get; set; }
        public string? WebhookSecret { get; set; }
        public long? BotId { get; set; }
        public string? BotUsername { get; set; }
        public string? BotFirstName { get; set; }
        public string? LastError { get; set; }

        public BotStatus ToStatus() => new(
            Channel,
            IsActive,
            Mode,
            WebhookUrl,
            !string.IsNullOrWhiteSpace(WebhookSecret),
            BotId,
            BotUsername,
            BotFirstName,
            LastError);
    }

    private readonly ServerBotOptions _options;
    private readonly IMessageStore _store;
    private readonly DatabaseService _database;
    private readonly IGeminiFormExtractor _formExtractor;
    private readonly ILogger<TelegramListenerService> _logger;

    private readonly Dictionary<string, ChannelRuntime> _channels;
    private readonly ConcurrentDictionary<(string Channel, long ChatId, long UserId), PendingEditSession> _editSessions = new();
    private readonly ConcurrentDictionary<(string Channel, long ChatId, int PromptMsgId), PendingEditSession> _promptSessions = new();

    private CancellationToken _hostStoppingToken;

    public TelegramListenerService(
        ServerBotOptions options,
        IMessageStore store,
        DatabaseService database,
        IGeminiFormExtractor formExtractor,
        ILogger<TelegramListenerService> logger)
    {
        _options = options;
        _store = store;
        _database = database;
        _formExtractor = formExtractor;
        _logger = logger;

        _channels = new Dictionary<string, ChannelRuntime>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in TelegramChannels.All)
        {
            var runtime = new ChannelRuntime(ch);
            var chOptions = _options.GetChannelOptions(ch);
            runtime.WebhookUrl = ServerBotOptions.ResolveWebhookEndpointUrl(ch, chOptions.WebhookUrl);
            runtime.WebhookSecret = string.IsNullOrWhiteSpace(chOptions.WebhookSecret) ? null : chOptions.WebhookSecret;
            _channels[ch] = runtime;
        }
    }

    public IReadOnlyDictionary<string, BotStatus> GetAllStatuses()
    {
        var result = new Dictionary<string, BotStatus>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in TelegramChannels.All)
        {
            result[ch] = _channels[ch].ToStatus();
        }
        return result;
    }

    public BotStatus GetStatus(string channel = TelegramChannels.Ipaja)
    {
        var normalized = NormalizeChannelOrThrow(channel);
        return _channels[normalized].ToStatus();
    }

    public string? GetActiveWebhookSecret(string channel)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return null;
        }

        var runtime = _channels[normalized];
        if (runtime.WebhookSecret is not null)
        {
            return string.IsNullOrWhiteSpace(runtime.WebhookSecret) ? null : runtime.WebhookSecret;
        }

        var fallback = _options.GetChannelOptions(normalized).WebhookSecret;
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _hostStoppingToken = stoppingToken;

        foreach (var channel in TelegramChannels.All)
        {
            var runtime = _channels[channel];
            var (initialToken, initialWebhookUrl, initialWebhookSecret) = await ResolveChannelSettingsAsync(channel, stoppingToken);

            runtime.WebhookUrl = ServerBotOptions.ResolveWebhookEndpointUrl(channel, initialWebhookUrl);
            runtime.WebhookSecret = string.IsNullOrWhiteSpace(initialWebhookSecret) ? null : initialWebhookSecret;

            if (IsPlaceholderOrEmpty(initialToken))
            {
                _logger.LogWarning(
                    "No Telegram bot token configured yet for channel '{Channel}'. Set TELEGRAM_{Upper}_BOT_TOKEN in .env or call POST /bot/{Channel}/token.",
                    channel,
                    channel.ToUpperInvariant(),
                    channel);
                continue;
            }

            var result = await ConfigureChannelInternalAsync(
                channel,
                token: initialToken!,
                rawWebhookUrl: initialWebhookUrl,
                webhookSecret: initialWebhookSecret,
                persistToken: false,
                persistWebhookUrl: false,
                persistWebhookSecret: false,
                stoppingToken);

            if (!result.Success)
            {
                _logger.LogError(
                    "Initial Telegram bot startup failed for channel '{Channel}': {Error}",
                    channel,
                    result.Error);
            }
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("TelegramListenerService stopping.");
            foreach (var runtime in _channels.Values)
            {
                runtime.PollingCts?.Cancel();
                runtime.PollingCts?.Dispose();
            }
        }
    }

    public async Task<BotTokenUpdateResult> SetBotTokenAsync(
        string channel,
        string newToken,
        string? webhookUrl = null,
        string? webhookSecret = null,
        CancellationToken cancellationToken = default)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return new BotTokenUpdateResult(false, channel, Error: $"Invalid channel '{channel}'. Valid channels are: {string.Join(", ", TelegramChannels.All)}.");
        }

        if (IsPlaceholderOrEmpty(newToken))
        {
            return new BotTokenUpdateResult(false, normalized, Error: "Bot token cannot be empty.");
        }

        var (_, existingWebhookUrl, existingWebhookSecret) = await ResolveChannelSettingsAsync(normalized, cancellationToken);
        var effectiveWebhookUrl = webhookUrl is not null ? webhookUrl : existingWebhookUrl;
        var effectiveWebhookSecret = webhookSecret is not null ? webhookSecret : existingWebhookSecret;

        return await ConfigureChannelInternalAsync(
            normalized,
            token: newToken.Trim(),
            rawWebhookUrl: effectiveWebhookUrl,
            webhookSecret: effectiveWebhookSecret,
            persistToken: true,
            persistWebhookUrl: webhookUrl is not null,
            persistWebhookSecret: webhookSecret is not null,
            cancellationToken);
    }

    public async Task<BotTokenUpdateResult> SetWebhookConfigAsync(
        string channel,
        string? webhookUrl,
        string? webhookSecret = null,
        bool updateWebhookSecret = false,
        CancellationToken cancellationToken = default)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return new BotTokenUpdateResult(false, channel, Error: $"Invalid channel '{channel}'. Valid channels are: {string.Join(", ", TelegramChannels.All)}.");
        }

        if (!string.IsNullOrWhiteSpace(webhookUrl) &&
            ServerBotOptions.ResolveWebhookEndpointUrl(normalized, webhookUrl) is null)
        {
            return new BotTokenUpdateResult(false, normalized, Error: $"Invalid webhookUrl '{webhookUrl}'. Provide a valid absolute HTTP(S) URL or leave empty to use long polling.");
        }

        var (existingToken, _, existingWebhookSecret) = await ResolveChannelSettingsAsync(normalized, cancellationToken);
        var effectiveWebhookUrl = string.IsNullOrWhiteSpace(webhookUrl) ? string.Empty : webhookUrl.Trim();
        var effectiveWebhookSecret = updateWebhookSecret
            ? (webhookSecret?.Trim() ?? string.Empty)
            : (existingWebhookSecret ?? string.Empty);

        // If no bot token is configured yet for this channel, persist webhook settings now so they apply once the token is set.
        if (IsPlaceholderOrEmpty(existingToken))
        {
            var runtime = _channels[normalized];
            await runtime.SwitchLock.WaitAsync(cancellationToken);
            try
            {
                await _database.SetSettingAsync(GetWebhookUrlSettingKey(normalized), effectiveWebhookUrl, cancellationToken);
                if (updateWebhookSecret)
                {
                    await _database.SetSettingAsync(GetWebhookSecretSettingKey(normalized), effectiveWebhookSecret, cancellationToken);
                }

                var resolvedUrl = ServerBotOptions.ResolveWebhookEndpointUrl(normalized, effectiveWebhookUrl);
                runtime.WebhookUrl = resolvedUrl;
                runtime.WebhookSecret = string.IsNullOrWhiteSpace(effectiveWebhookSecret) ? null : effectiveWebhookSecret;

                return new BotTokenUpdateResult(
                    Success: true,
                    Channel: normalized,
                    Mode: "inactive",
                    WebhookUrl: resolvedUrl,
                    HasWebhookSecret: !string.IsNullOrWhiteSpace(runtime.WebhookSecret));
            }
            finally
            {
                runtime.SwitchLock.Release();
            }
        }

        return await ConfigureChannelInternalAsync(
            normalized,
            token: existingToken!.Trim(),
            rawWebhookUrl: effectiveWebhookUrl,
            webhookSecret: effectiveWebhookSecret,
            persistToken: false,
            persistWebhookUrl: true,
            persistWebhookSecret: updateWebhookSecret,
            cancellationToken);
    }

    public async Task<BotTokenUpdateResult> ConfigureChannelAsync(
        string channel,
        string? token,
        string? webhookUrl,
        bool updateWebhookUrl,
        string? webhookSecret,
        bool updateWebhookSecret,
        CancellationToken cancellationToken = default)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return new BotTokenUpdateResult(false, channel, Error: $"Invalid channel '{channel}'. Valid channels are: {string.Join(", ", TelegramChannels.All)}.");
        }

        if (updateWebhookUrl &&
            !string.IsNullOrWhiteSpace(webhookUrl) &&
            ServerBotOptions.ResolveWebhookEndpointUrl(normalized, webhookUrl) is null)
        {
            return new BotTokenUpdateResult(false, normalized, Error: $"Invalid webhookUrl '{webhookUrl}'. Provide a valid absolute HTTP(S) URL or leave empty to use long polling.");
        }

        var (existingToken, existingWebhookUrl, existingWebhookSecret) = await ResolveChannelSettingsAsync(normalized, cancellationToken);

        var hasNewToken = !string.IsNullOrWhiteSpace(token);
        var effectiveToken = hasNewToken ? token!.Trim() : existingToken;
        var effectiveWebhookUrl = updateWebhookUrl ? (webhookUrl?.Trim() ?? string.Empty) : existingWebhookUrl;
        var effectiveWebhookSecret = updateWebhookSecret ? (webhookSecret?.Trim() ?? string.Empty) : existingWebhookSecret;

        if (IsPlaceholderOrEmpty(effectiveToken))
        {
            if (hasNewToken)
            {
                return new BotTokenUpdateResult(false, normalized, Error: "Bot token cannot be empty or a placeholder.");
            }

            if (updateWebhookUrl || updateWebhookSecret)
            {
                return await SetWebhookConfigAsync(
                    normalized,
                    updateWebhookUrl ? effectiveWebhookUrl : existingWebhookUrl,
                    effectiveWebhookSecret,
                    updateWebhookSecret,
                    cancellationToken);
            }

            return new BotTokenUpdateResult(false, normalized, Error: $"No bot token configured for channel '{normalized}'. Provide 'token' first.");
        }

        return await ConfigureChannelInternalAsync(
            normalized,
            token: effectiveToken!,
            rawWebhookUrl: effectiveWebhookUrl,
            webhookSecret: effectiveWebhookSecret,
            persistToken: hasNewToken,
            persistWebhookUrl: updateWebhookUrl,
            persistWebhookSecret: updateWebhookSecret,
            cancellationToken);
    }

    public Task ProcessUpdateAsync(string channel, Update update, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeChannelOrThrow(channel);
        return HandleUpdateCoreAsync(normalized, update, cancellationToken);
    }

    private async Task<(string? Token, string? WebhookUrl, string? WebhookSecret)> ResolveChannelSettingsAsync(
        string channel,
        CancellationToken cancellationToken)
    {
        var chOptions = _options.GetChannelOptions(channel);

        string? dbToken = null;
        string? dbWebhookUrl = null;
        string? dbWebhookSecret = null;

        try
        {
            dbToken = await _database.GetSettingAsync(GetTokenSettingKey(channel), cancellationToken);
            if (IsPlaceholderOrEmpty(dbToken) && channel.Equals(TelegramChannels.Ipaja, StringComparison.OrdinalIgnoreCase))
            {
                dbToken = await _database.GetSettingAsync(LegacyBotTokenSettingKey, cancellationToken);
            }

            dbWebhookUrl = await _database.GetSettingAsync(GetWebhookUrlSettingKey(channel), cancellationToken);
            dbWebhookSecret = await _database.GetSettingAsync(GetWebhookSecretSettingKey(channel), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read Telegram settings for channel '{Channel}' from PostgreSQL; falling back to .env.", channel);
        }

        var token = !IsPlaceholderOrEmpty(dbToken) ? dbToken : chOptions.BotToken;
        // If a DB row exists (even empty string ""), it overrides env so users can explicitly switch to polling via API.
        var webhookUrl = dbWebhookUrl is not null ? dbWebhookUrl : chOptions.WebhookUrl;
        var webhookSecret = dbWebhookSecret is not null ? dbWebhookSecret : chOptions.WebhookSecret;

        return (token, webhookUrl, webhookSecret);
    }

    private async Task<ITelegramBotClient?> EnsureBotClientAsync(string channel, CancellationToken cancellationToken)
    {
        var runtime = _channels[channel];
        if (runtime.BotClient is not null)
        {
            return runtime.BotClient;
        }

        var (token, _, _) = await ResolveChannelSettingsAsync(channel, cancellationToken);
        if (IsPlaceholderOrEmpty(token))
        {
            return null;
        }

        runtime.BotClient = new TelegramBotClient(token!.Trim());
        runtime.ActiveToken = token.Trim();
        return runtime.BotClient;
    }

    private async Task<BotTokenUpdateResult> ConfigureChannelInternalAsync(
        string channel,
        string token,
        string? rawWebhookUrl,
        string? webhookSecret,
        bool persistToken,
        bool persistWebhookUrl,
        bool persistWebhookSecret,
        CancellationToken cancellationToken)
    {
        var runtime = _channels[channel];
        await runtime.SwitchLock.WaitAsync(cancellationToken);
        try
        {
            var botClient = new TelegramBotClient(token);
            User me;
            try
            {
                me = await botClient.GetMe(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                runtime.LastError = $"Telegram rejected token: {ex.Message}";
                return new BotTokenUpdateResult(false, channel, Error: runtime.LastError);
            }

            // Stop any active long-polling loop for this channel before switching modes or tokens.
            if (runtime.PollingCts is not null)
            {
                try
                {
                    await runtime.PollingCts.CancelAsync();
                }
                finally
                {
                    runtime.PollingCts.Dispose();
                    runtime.PollingCts = null;
                }
            }

            var resolvedWebhookUrl = ServerBotOptions.ResolveWebhookEndpointUrl(channel, rawWebhookUrl);
            var normalizedSecret = string.IsNullOrWhiteSpace(webhookSecret) ? null : webhookSecret.Trim();

            if (!string.IsNullOrWhiteSpace(resolvedWebhookUrl))
            {
                try
                {
                    await botClient.SetWebhook(
                        url: resolvedWebhookUrl,
                        allowedUpdates: AllowedUpdateTypes,
                        secretToken: normalizedSecret,
                        cancellationToken: cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    runtime.LastError = $"Failed to set Telegram webhook to '{resolvedWebhookUrl}': {ex.Message}";
                    return new BotTokenUpdateResult(false, channel, Error: runtime.LastError);
                }

                await PersistSettingsIfRequestedAsync(
                    channel,
                    token,
                    rawWebhookUrl ?? string.Empty,
                    normalizedSecret ?? string.Empty,
                    persistToken,
                    persistWebhookUrl,
                    persistWebhookSecret,
                    cancellationToken);

                runtime.BotClient = botClient;
                runtime.ActiveToken = token;
                runtime.IsActive = true;
                runtime.Mode = "webhook";
                runtime.WebhookUrl = resolvedWebhookUrl;
                runtime.WebhookSecret = normalizedSecret;
                runtime.BotId = me.Id;
                runtime.BotUsername = me.Username;
                runtime.BotFirstName = me.FirstName;
                runtime.LastError = null;

                _logger.LogInformation(
                    "Telegram channel '{Channel}' bot @{Username} (Id: {BotId}) configured in webhook mode -> {WebhookUrl}.",
                    channel,
                    me.Username,
                    me.Id,
                    resolvedWebhookUrl);

                return new BotTokenUpdateResult(
                    true,
                    channel,
                    "webhook",
                    resolvedWebhookUrl,
                    !string.IsNullOrWhiteSpace(normalizedSecret),
                    me.Id,
                    me.Username,
                    me.FirstName);
            }

            // Fallback: long polling when webhook URL is not configured for this channel.
            try
            {
                await botClient.DeleteWebhook(cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not delete existing webhook for channel '{Channel}' before starting polling.", channel);
            }

            await PersistSettingsIfRequestedAsync(
                channel,
                token,
                string.Empty,
                normalizedSecret ?? string.Empty,
                persistToken,
                persistWebhookUrl,
                persistWebhookSecret,
                cancellationToken);

            runtime.PollingCts = _hostStoppingToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_hostStoppingToken)
                : new CancellationTokenSource();

            var receiverOptions = new ReceiverOptions
            {
                AllowedUpdates = AllowedUpdateTypes
            };

            botClient.StartReceiving(
                updateHandler: (_, update, ct) => HandleUpdateCoreAsync(channel, update, ct),
                errorHandler: (client, ex, source, ct) => HandleErrorAsync(channel, client, ex, source, ct),
                receiverOptions: receiverOptions,
                cancellationToken: runtime.PollingCts.Token);

            runtime.BotClient = botClient;
            runtime.ActiveToken = token;
            runtime.IsActive = true;
            runtime.Mode = "polling";
            runtime.WebhookUrl = null;
            runtime.WebhookSecret = normalizedSecret;
            runtime.BotId = me.Id;
            runtime.BotUsername = me.Username;
            runtime.BotFirstName = me.FirstName;
            runtime.LastError = null;

            _logger.LogInformation(
                "Telegram channel '{Channel}' bot @{Username} (Id: {BotId}) connected in long-polling mode.",
                channel,
                me.Username,
                me.Id);

            return new BotTokenUpdateResult(
                true,
                channel,
                "polling",
                null,
                !string.IsNullOrWhiteSpace(normalizedSecret),
                me.Id,
                me.Username,
                me.FirstName);
        }
        finally
        {
            runtime.SwitchLock.Release();
        }
    }

    private async Task PersistSettingsIfRequestedAsync(
        string channel,
        string token,
        string webhookUrl,
        string webhookSecret,
        bool persistToken,
        bool persistWebhookUrl,
        bool persistWebhookSecret,
        CancellationToken cancellationToken)
    {
        if (persistToken)
        {
            await _database.SetSettingAsync(GetTokenSettingKey(channel), token, cancellationToken);
        }

        if (persistWebhookUrl)
        {
            await _database.SetSettingAsync(GetWebhookUrlSettingKey(channel), webhookUrl, cancellationToken);
        }

        if (persistWebhookSecret)
        {
            await _database.SetSettingAsync(GetWebhookSecretSettingKey(channel), webhookSecret, cancellationToken);
        }
    }

    private static string NormalizeChannelOrThrow(string channel)
    {
        if (TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return normalized;
        }

        throw new ArgumentException(
            $"Invalid channel '{channel}'. Valid values are: {string.Join(", ", TelegramChannels.All)}.",
            nameof(channel));
    }

    private static bool IsPlaceholderOrEmpty(string? token)
    {
        return string.IsNullOrWhiteSpace(token) ||
               token.Trim().StartsWith("your_", StringComparison.OrdinalIgnoreCase);
    }

    private async Task HandleUpdateCoreAsync(string channel, Update update, CancellationToken cancellationToken)
    {
        if (update.CallbackQuery is not null)
        {
            await HandleCallbackQueryAsync(channel, update.CallbackQuery, cancellationToken);
            return;
        }

        var message = update.Message ?? update.ChannelPost;
        if (message is null)
        {
            return;
        }

        var imageRef = TryResolveTelegramImage(message);
        var text = message.Text ?? message.Caption;

        if (imageRef is null && string.IsNullOrWhiteSpace(text))
        {
            _logger.LogDebug(
                "[{Channel}] Ignoring non-text/non-image Telegram message {MessageId} in chat {ChatId}.",
                channel,
                message.MessageId,
                message.Chat.Id);
            return;
        }

        // If this is a text message (not an image upload), check if it belongs to an active form edit/correction/confirmation flow.
        if (imageRef is null && !string.IsNullOrWhiteSpace(message.Text))
        {
            var handledAsFormInteraction = await TryHandleFormTextInteractionAsync(channel, message, cancellationToken);
            if (handledAsFormInteraction)
            {
                return;
            }
        }

        var messageId = $"tg:{channel}:{message.Chat.Id}:{message.MessageId}";
        if (await _store.ExistsAsync(messageId, cancellationToken))
        {
            _logger.LogDebug("[{Channel}] Message {MessageId} is already in PostgreSQL store; skipping duplicate update.", channel, messageId);
            return;
        }

        var senderName = FormatUserDisplayName(message.From);

        if (imageRef is not null)
        {
            await HandleFormImageUploadAsync(channel, update.Id, message, messageId, senderName, imageRef.Value, cancellationToken);
            return;
        }

        // Plain text message: save as Unread so it can be fetched via the HTTP API.
        var queuedTextMessage = new QueuedMessage
        {
            Id = messageId,
            Channel = channel,
            MessageType = "text",
            TelegramUpdateId = update.Id,
            TelegramMessageId = message.MessageId,
            ChatId = message.Chat.Id,
            ChatTitle = message.Chat.Title,
            SenderId = message.From?.Id,
            SenderUsername = message.From?.Username,
            SenderName = senderName,
            Text = text!,
            ReceivedAtUtc = DateTimeOffset.UtcNow,
            Status = MessageDeliveryStatus.Unread
        };

        var added = await _store.EnqueueAsync(queuedTextMessage, cancellationToken);
        if (!added)
        {
            _logger.LogDebug("[{Channel}] Message {MessageId} is already in PostgreSQL store; skipping duplicate enqueue.", channel, queuedTextMessage.Id);
            return;
        }

        _logger.LogInformation(
            "[{Channel}] Saved text message {MessageId} from chat {ChatId} into PostgreSQL as Unread.",
            channel,
            queuedTextMessage.Id,
            queuedTextMessage.ChatId);
    }

    private async Task HandleFormImageUploadAsync(
        string channel,
        int telegramUpdateId,
        Message message,
        string messageId,
        string? senderName,
        (string FileId, string? FileName, string? MimeType) imageRef,
        CancellationToken cancellationToken)
    {
        var botClient = await EnsureBotClientAsync(channel, cancellationToken)
            ?? throw new InvalidOperationException($"Cannot download Telegram image because Telegram bot token is not configured for channel '{channel}'.");

        Message? statusReply = null;
        try
        {
            statusReply = await botClient.SendMessage(
                chatId: message.Chat.Id,
                text: "⏳ <i>Processing.... please wait</i>",
                parseMode: ParseMode.Html,
                replyParameters: new ReplyParameters { MessageId = message.MessageId },
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "[{Channel}] Could not send initial extraction status reply in chat {ChatId}.", channel, message.Chat.Id);
        }

        _logger.LogInformation(
            "[{Channel}] Downloading uploaded image (fileId={FileId}) for Telegram message {MessageId} in chat {ChatId}...",
            channel,
            imageRef.FileId,
            messageId,
            message.Chat.Id);

        var tgFile = await botClient.GetFile(imageRef.FileId, cancellationToken);
        if (string.IsNullOrWhiteSpace(tgFile.FilePath))
        {
            throw new InvalidOperationException($"Telegram did not return a downloadable FilePath for file '{imageRef.FileId}'.");
        }

        await using var ms = new MemoryStream();
        await botClient.DownloadFile(tgFile.FilePath, ms, cancellationToken);
        var imageBytes = ms.ToArray();
        var imageBase64 = Convert.ToBase64String(imageBytes);

        var fileName = !string.IsNullOrWhiteSpace(imageRef.FileName)
            ? imageRef.FileName
            : Path.GetFileName(tgFile.FilePath);
        var mimeType = ResolveMimeType(imageRef.MimeType, fileName, tgFile.FilePath);
        var caption = string.IsNullOrWhiteSpace(message.Caption) ? null : message.Caption.Trim();

        ExtractedFormData? extractedForm = null;
        string? extractionError = null;

        try
        {
            _logger.LogInformation(
                "[{Channel}] Extracting form details and fields via Gemini ({Model}) for message {MessageId} ({SizeBytes} bytes)...",
                channel,
                _options.GeminiModel,
                messageId,
                imageBytes.Length);

            extractedForm = await _formExtractor.ExtractFormAsync(imageBase64, mimeType, caption, cancellationToken);

            _logger.LogInformation(
                "[{Channel}] Extracted {FieldCount} form field(s) (title='{FormTitle}') for message {MessageId}.",
                channel,
                extractedForm.Fields.Count,
                extractedForm.FormTitle ?? "n/a",
                messageId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            extractionError = ex.Message;
            _logger.LogError(ex, "[{Channel}] Gemini form extraction failed on upload for {MessageId}.", channel, messageId);
        }

        var resolvedText = extractedForm is not null
            ? extractedForm.ToFieldValueLines()
            : (caption ?? string.Empty);

        var queuedMessage = new QueuedMessage
        {
            Id = messageId,
            Channel = channel,
            MessageType = "image_form",
            TelegramUpdateId = telegramUpdateId,
            TelegramMessageId = message.MessageId,
            ChatId = message.Chat.Id,
            ChatTitle = message.Chat.Title,
            SenderId = message.From?.Id,
            SenderUsername = message.From?.Username,
            SenderName = senderName,
            Text = resolvedText,
            Caption = caption,
            TelegramFileId = imageRef.FileId,
            ImageFileName = string.IsNullOrWhiteSpace(fileName) ? null : fileName,
            ImageMimeType = mimeType,
            ImageSizeBytes = imageBytes.Length,
            ImageBase64 = imageBase64,
            FormData = extractedForm,
            FormExtractionError = extractionError,
            ConfirmationMessageId = statusReply?.MessageId,
            ReceivedAtUtc = DateTimeOffset.UtcNow,
            // Hold in AwaitingConfirmation until the user reviews & confirms on Telegram!
            Status = MessageDeliveryStatus.AwaitingConfirmation
        };

        var added = await _store.EnqueueAsync(queuedMessage, cancellationToken);
        if (!added)
        {
            _logger.LogDebug("[{Channel}] Form message {MessageId} is already in PostgreSQL store; skipping duplicate.", channel, queuedMessage.Id);
            return;
        }

        var reviewHtml = TelegramFormUiBuilder.BuildReviewHtml(queuedMessage);
        var keyboard = TelegramFormUiBuilder.BuildMainKeyboard(queuedMessage);

        if (statusReply is not null)
        {
            try
            {
                await botClient.EditMessageText(
                    chatId: message.Chat.Id,
                    messageId: statusReply.MessageId,
                    text: reviewHtml,
                    parseMode: ParseMode.Html,
                    replyMarkup: keyboard,
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "[{Channel}] Could not edit status message {StatusMsgId}; sending new review message.", channel, statusReply.MessageId);
                statusReply = null;
            }
        }

        if (statusReply is null)
        {
            var sentReview = await botClient.SendMessage(
                chatId: message.Chat.Id,
                text: reviewHtml,
                parseMode: ParseMode.Html,
                replyParameters: new ReplyParameters { MessageId = message.MessageId },
                replyMarkup: keyboard,
                cancellationToken: cancellationToken);

            queuedMessage.ConfirmationMessageId = sentReview.MessageId;
            await _store.SetConfirmationMessageIdAsync(queuedMessage.Id, sentReview.MessageId, cancellationToken);
        }

        _logger.LogInformation(
            "[{Channel}] Saved form image {MessageId} in PostgreSQL as AwaitingConfirmation (confirmationMsgId={ConfirmationMsgId}). Waiting for user confirmation before marking as Unread.",
            channel,
            queuedMessage.Id,
            queuedMessage.ConfirmationMessageId);
    }

    private async Task HandleCallbackQueryAsync(string channel, CallbackQuery callback, CancellationToken cancellationToken)
    {
        var botClient = await EnsureBotClientAsync(channel, cancellationToken);
        if (botClient is null || string.IsNullOrWhiteSpace(callback.Data))
        {
            return;
        }

        var parts = callback.Data.Split('|');
        if (parts.Length < 2)
        {
            await SafeAnswerCallbackAsync(botClient, callback.Id, null, cancellationToken);
            return;
        }

        var action = parts[0];
        var messageId = parts[1];
        var chatId = callback.Message?.Chat.Id;
        var userId = callback.From.Id;

        var record = await _store.GetByIdAsync(messageId, cancellationToken);
        if (record is null)
        {
            await SafeAnswerCallbackAsync(botClient, callback.Id, "Form record not found.", cancellationToken);
            return;
        }

        if (record.Status != MessageDeliveryStatus.AwaitingConfirmation)
        {
            var statusNotice = record.Status == MessageDeliveryStatus.Cancelled
                ? "This form was already cancelled."
                : "This form has already been confirmed and submitted.";
            await SafeAnswerCallbackAsync(botClient, callback.Id, statusNotice, cancellationToken);
            await RefreshReviewCardAsync(botClient, record, includeKeyboard: false, cancellationToken);
            return;
        }

        switch (action)
        {
            case "c": // Confirm & Send
            {
                if (record.FormData is null)
                {
                    await SafeAnswerCallbackAsync(botClient, callback.Id, "Please extract or add form fields before confirming.", cancellationToken);
                    return;
                }

                ClearSessionsForMessage(messageId);
                var confirmedBy = FormatUserDisplayName(callback.From) ?? callback.From.Username;
                var updated = await _store.ConfirmFormAsync(messageId, userId, confirmedBy, cancellationToken) ?? record;

                await SafeAnswerCallbackAsync(botClient, callback.Id, "✅ Form confirmed and saved!", cancellationToken);
                await RefreshReviewCardAsync(botClient, updated, includeKeyboard: false, cancellationToken);

                _logger.LogInformation(
                    "[{Channel}] Form {MessageId} confirmed on Telegram by user {UserId} ({UserName}). Marked as Unread.",
                    channel,
                    messageId,
                    userId,
                    confirmedBy);
                break;
            }

            case "x": // Cancel
            {
                ClearSessionsForMessage(messageId);
                var cancelled = await _store.CancelFormAsync(messageId, cancellationToken) ?? record;

                await SafeAnswerCallbackAsync(botClient, callback.Id, "Form cancelled.", cancellationToken);
                await RefreshReviewCardAsync(botClient, cancelled, includeKeyboard: false, cancellationToken);

                _logger.LogInformation("[{Channel}] Form {MessageId} cancelled on Telegram by user {UserId}.", channel, messageId, userId);
                break;
            }

            case "m": // Open field picker menu
            {
                var page = parts.Length >= 3 && int.TryParse(parts[2], out var p) ? p : 0;
                if (callback.Message is not null)
                {
                    var pickerKeyboard = TelegramFormUiBuilder.BuildEditFieldPickerKeyboard(record, page);
                    await SafeEditReplyMarkupAsync(botClient, callback.Message.Chat.Id, callback.Message.MessageId, pickerKeyboard, cancellationToken);
                }
                await SafeAnswerCallbackAsync(botClient, callback.Id, "Tap a field to edit its value", cancellationToken);
                break;
            }

            case "b": // Back to main keyboard
            {
                if (callback.Message is not null)
                {
                    var mainKeyboard = TelegramFormUiBuilder.BuildMainKeyboard(record);
                    await SafeEditReplyMarkupAsync(botClient, callback.Message.Chat.Id, callback.Message.MessageId, mainKeyboard, cancellationToken);
                }
                await SafeAnswerCallbackAsync(botClient, callback.Id, null, cancellationToken);
                break;
            }

            case "e": // Edit single field by index
            {
                if (chatId is null || parts.Length < 3 || !int.TryParse(parts[2], out var fieldIndex))
                {
                    await SafeAnswerCallbackAsync(botClient, callback.Id, "Invalid field selection.", cancellationToken);
                    return;
                }

                var form = record.FormData ?? new ExtractedFormData();
                form.RebuildFieldsDictionary();
                if (fieldIndex < 0 || fieldIndex >= form.FieldItems.Count)
                {
                    await SafeAnswerCallbackAsync(botClient, callback.Id, "Field not found.", cancellationToken);
                    return;
                }

                var targetField = form.FieldItems[fieldIndex];
                var currentVal = string.IsNullOrWhiteSpace(targetField.Value)
                    ? "(empty)"
                    : TelegramFormUiBuilder.Escape(targetField.Value);

                await SafeAnswerCallbackAsync(botClient, callback.Id, $"Editing: {targetField.Label}", cancellationToken);

                var promptMsg = await botClient.SendMessage(
                    chatId: chatId.Value,
                    text: $"✏️ Enter the new value for <b>{TelegramFormUiBuilder.Escape(targetField.Label)}</b>\nCurrent value: <code>{currentVal}</code>\n\n<i>Send <code>-</code> to clear it, or /cancel to abort:</i>",
                    parseMode: ParseMode.Html,
                    replyMarkup: new ForceReplyMarkup { Selective = true, InputFieldPlaceholder = $"New value for {targetField.Label}..." },
                    cancellationToken: cancellationToken);

                RegisterEditSession(channel, chatId.Value, userId, new PendingEditSession(
                    messageId,
                    PendingEditKind.SingleField,
                    fieldIndex,
                    promptMsg.MessageId,
                    DateTimeOffset.UtcNow));
                break;
            }

            case "t": // Edit Form Title
            {
                if (chatId is null)
                {
                    return;
                }

                var currentTitle = string.IsNullOrWhiteSpace(record.FormData?.FormTitle)
                    ? "(none)"
                    : TelegramFormUiBuilder.Escape(record.FormData!.FormTitle);

                await SafeAnswerCallbackAsync(botClient, callback.Id, "Editing Form Title", cancellationToken);

                var promptMsg = await botClient.SendMessage(
                    chatId: chatId.Value,
                    text: $"🏷 Enter the new <b>Form Title</b>\nCurrent: <code>{currentTitle}</code>\n\n<i>Send <code>-</code> to clear it, or /cancel to abort:</i>",
                    parseMode: ParseMode.Html,
                    replyMarkup: new ForceReplyMarkup { Selective = true, InputFieldPlaceholder = "New form title..." },
                    cancellationToken: cancellationToken);

                RegisterEditSession(channel, chatId.Value, userId, new PendingEditSession(
                    messageId,
                    PendingEditKind.FormTitle,
                    null,
                    promptMsg.MessageId,
                    DateTimeOffset.UtcNow));
                break;
            }

            case "a": // Add a new field
            {
                if (chatId is null)
                {
                    return;
                }

                await SafeAnswerCallbackAsync(botClient, callback.Id, "Add a new field", cancellationToken);

                var promptMsg = await botClient.SendMessage(
                    chatId: chatId.Value,
                    text: "➕ Send the new field as <code>Field Name: Value</code>\nExample: <code>PH Code: PH-1234</code> or <code>Occupation: Engineer</code>\n\n<i>Or send /cancel to abort:</i>",
                    parseMode: ParseMode.Html,
                    replyMarkup: new ForceReplyMarkup { Selective = true, InputFieldPlaceholder = "Field Name: Value" },
                    cancellationToken: cancellationToken);

                RegisterEditSession(channel, chatId.Value, userId, new PendingEditSession(
                    messageId,
                    PendingEditKind.AddField,
                    null,
                    promptMsg.MessageId,
                    DateTimeOffset.UtcNow));
                break;
            }

            case "r": // Correct by free text (Gemini)
            {
                if (chatId is null)
                {
                    return;
                }

                await SafeAnswerCallbackAsync(botClient, callback.Id, "Send your corrections", cancellationToken);

                var promptMsg = await botClient.SendMessage(
                    chatId: chatId.Value,
                    text: "💬 Type the corrections you want to make (you can change one or multiple fields at once).\nExample: <code>Change Full Name to Grace Okafor and Phone to 08031234567</code>\n\n<i>Or send /cancel to abort:</i>",
                    parseMode: ParseMode.Html,
                    replyMarkup: new ForceReplyMarkup { Selective = true, InputFieldPlaceholder = "Describe what to correct..." },
                    cancellationToken: cancellationToken);

                RegisterEditSession(channel, chatId.Value, userId, new PendingEditSession(
                    messageId,
                    PendingEditKind.FreeTextCorrection,
                    null,
                    promptMsg.MessageId,
                    DateTimeOffset.UtcNow));
                break;
            }

            case "k": // Retry Gemini extraction
            {
                if (string.IsNullOrWhiteSpace(record.ImageBase64))
                {
                    await SafeAnswerCallbackAsync(botClient, callback.Id, "No image data found to re-extract.", cancellationToken);
                    return;
                }

                await SafeAnswerCallbackAsync(botClient, callback.Id, "⏳ Re-extracting form details...", cancellationToken);
                try
                {
                    var extracted = await _formExtractor.ExtractFormAsync(
                        record.ImageBase64,
                        record.ImageMimeType ?? "image/jpeg",
                        record.Caption,
                        cancellationToken);

                    var updatedText = extracted.ToFieldValueLines();
                    await _store.SaveExtractionAsync(record, extracted, updatedText, cancellationToken);
                    await RefreshReviewCardAsync(botClient, record, includeKeyboard: true, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    await _store.RecordExtractionErrorAsync(record, ex.Message, cancellationToken);
                    await RefreshReviewCardAsync(botClient, record, includeKeyboard: true, cancellationToken);
                }
                break;
            }
        }
    }

    private async Task<bool> TryHandleFormTextInteractionAsync(string channel, Message message, CancellationToken cancellationToken)
    {
        var rawText = message.Text?.Trim();
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return false;
        }

        var chatId = message.Chat.Id;
        var userId = message.From?.Id;

        // 1. Check if replying to a specific prompt message or if the user has an active button-initiated edit session.
        PendingEditSession? session = null;
        if (message.ReplyToMessage is not null &&
            _promptSessions.TryRemove((channel, chatId, message.ReplyToMessage.MessageId), out var byPrompt))
        {
            session = byPrompt;
            if (userId.HasValue)
            {
                _editSessions.TryRemove((channel, chatId, userId.Value), out _);
            }
        }
        else if (userId.HasValue &&
                 _editSessions.TryGetValue((channel, chatId, userId.Value), out var byUser))
        {
            // Expire stale edit prompts older than 30 minutes
            if (DateTimeOffset.UtcNow - byUser.CreatedAtUtc > TimeSpan.FromMinutes(30))
            {
                _editSessions.TryRemove((channel, chatId, userId.Value), out _);
                _promptSessions.TryRemove((channel, chatId, byUser.PromptMessageId), out _);
            }
            else
            {
                session = byUser;
                _editSessions.TryRemove((channel, chatId, userId.Value), out _);
                _promptSessions.TryRemove((channel, chatId, byUser.PromptMessageId), out _);
            }
        }

        var botClient = await EnsureBotClientAsync(channel, cancellationToken);

        if (session is not null)
        {
            if (rawText.Equals("/cancel", StringComparison.OrdinalIgnoreCase))
            {
                if (botClient is not null)
                {
                    await botClient.SendMessage(
                        chatId: chatId,
                        text: "↩️ Edit cancelled. You can continue reviewing or tap <b>✅ Confirm &amp; Send</b> above.",
                        parseMode: ParseMode.Html,
                        replyParameters: new ReplyParameters { MessageId = message.MessageId },
                        cancellationToken: cancellationToken);
                }
                return true;
            }

            var targetRecord = await _store.GetByIdAsync(session.MessageId, cancellationToken);
            if (targetRecord is null || targetRecord.Status != MessageDeliveryStatus.AwaitingConfirmation)
            {
                return false;
            }

            await ApplySessionEditAsync(channel, botClient, message, targetRecord, session, rawText, cancellationToken);
            return true;
        }

        // 2. Check if the user replied directly to a Form Review card (or the original uploaded form photo),
        //    OR if the user has an open AwaitingConfirmation form in this chat and sent correction/confirm text directly.
        QueuedMessage? activeForm = null;
        var wasExplicitReply = false;

        if (message.ReplyToMessage is not null)
        {
            var candidate = await _store.GetByConfirmationMessageAsync(channel, chatId, message.ReplyToMessage.MessageId, cancellationToken);
            if (candidate is not null && candidate.MessageType == "image_form")
            {
                activeForm = candidate;
                wasExplicitReply = true;
            }
        }

        if (activeForm is null)
        {
            activeForm = await _store.GetLatestAwaitingConfirmationForUserAsync(channel, chatId, userId, cancellationToken);
        }

        if (activeForm is not null)
        {
            if (activeForm.Status != MessageDeliveryStatus.AwaitingConfirmation)
            {
                if (wasExplicitReply && botClient is not null)
                {
                    await botClient.SendMessage(
                        chatId: chatId,
                        text: "ℹ️ This form has already been finalized.",
                        replyParameters: new ReplyParameters { MessageId = message.MessageId },
                        cancellationToken: cancellationToken);
                    return true;
                }
                return false;
            }

            if (ConfirmKeywords.Contains(rawText))
            {
                ClearSessionsForMessage(activeForm.Id);
                var confirmedBy = FormatUserDisplayName(message.From) ?? message.From?.Username;
                var confirmed = await _store.ConfirmFormAsync(activeForm.Id, userId, confirmedBy, cancellationToken) ?? activeForm;
                if (botClient is not null)
                {
                    await RefreshReviewCardAsync(botClient, confirmed, includeKeyboard: false, cancellationToken);
                    await botClient.SendMessage(
                        chatId: chatId,
                        text: "✅ <b>Form confirmed and saved!</b>",
                        parseMode: ParseMode.Html,
                        replyParameters: new ReplyParameters { MessageId = message.MessageId },
                        cancellationToken: cancellationToken);
                }
                return true;
            }

            if (CancelKeywords.Contains(rawText))
            {
                ClearSessionsForMessage(activeForm.Id);
                var cancelled = await _store.CancelFormAsync(activeForm.Id, cancellationToken) ?? activeForm;
                if (botClient is not null)
                {
                    await RefreshReviewCardAsync(botClient, cancelled, includeKeyboard: false, cancellationToken);
                    await botClient.SendMessage(
                        chatId: chatId,
                        text: "❌ Form cancelled.",
                        replyParameters: new ReplyParameters { MessageId = message.MessageId },
                        cancellationToken: cancellationToken);
                }
                return true;
            }

            // Treat text as field correction(s) on the open AwaitingConfirmation form
            var adHocSession = new PendingEditSession(
                activeForm.Id,
                PendingEditKind.FreeTextCorrection,
                null,
                0,
                DateTimeOffset.UtcNow);

            await ApplySessionEditAsync(channel, botClient, message, activeForm, adHocSession, rawText, cancellationToken);
            return true;
        }

        return false;
    }

    private async Task ApplySessionEditAsync(
        string channel,
        ITelegramBotClient? botClient,
        Message userMessage,
        QueuedMessage record,
        PendingEditSession session,
        string input,
        CancellationToken cancellationToken)
    {
        var form = record.FormData ?? new ExtractedFormData();
        form.RebuildFieldsDictionary();

        switch (session.Kind)
        {
            case PendingEditKind.SingleField:
            {
                var idx = session.FieldIndex ?? -1;
                if (idx >= 0 && idx < form.FieldItems.Count)
                {
                    form.FieldItems[idx].Value = input == "-" ? null : input;
                    form.RebuildFieldsDictionary();
                }
                break;
            }

            case PendingEditKind.FormTitle:
            {
                form.FormTitle = input == "-" ? null : input;
                break;
            }

            case PendingEditKind.AddField:
            {
                var sepIndex = input.IndexOf(':');
                if (sepIndex <= 0)
                {
                    sepIndex = input.IndexOf('=');
                }

                if (sepIndex <= 0)
                {
                    if (botClient is not null)
                    {
                        var retryPrompt = await botClient.SendMessage(
                            chatId: userMessage.Chat.Id,
                            text: "⚠️ Please use the format <code>Field Name: Value</code> (for example, <code>PH Code: PH-1234</code> or <code>Branch: Ikeja</code>), or send /cancel:",
                            parseMode: ParseMode.Html,
                            replyParameters: new ReplyParameters { MessageId = userMessage.MessageId },
                            replyMarkup: new ForceReplyMarkup { Selective = true, InputFieldPlaceholder = "Field Name: Value" },
                            cancellationToken: cancellationToken);

                        if (userMessage.From is not null)
                        {
                            RegisterEditSession(channel, userMessage.Chat.Id, userMessage.From.Id, session with
                            {
                                PromptMessageId = retryPrompt.MessageId,
                                CreatedAtUtc = DateTimeOffset.UtcNow
                            });
                        }
                    }
                    return;
                }

                var label = ExtractedFormData.NormalizeLabel(input[..sepIndex]);
                var val = input[(sepIndex + 1)..].Trim();
                form.UpsertField(label, string.IsNullOrWhiteSpace(val) ? null : val);
                break;
            }

            case PendingEditKind.FreeTextCorrection:
            {
                try
                {
                    form = await _formExtractor.ApplyCorrectionsAsync(form, input, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "[{Channel}] Gemini correction call failed for {MessageId}; attempting local Key:Value parse fallback.", channel, record.Id);
                    if (!TryApplyLocalKeyValueCorrections(form, input))
                    {
                        if (botClient is not null)
                        {
                            await botClient.SendMessage(
                                chatId: userMessage.Chat.Id,
                                text: $"⚠️ Could not apply correction automatically: {TelegramFormUiBuilder.Escape(ex.Message)}\nYou can still use <b>✏️ Edit Field</b> on the form above.",
                                parseMode: ParseMode.Html,
                                replyParameters: new ReplyParameters { MessageId = userMessage.MessageId },
                                cancellationToken: cancellationToken);
                        }
                        return;
                    }
                }
                break;
            }
        }

        form.RebuildFieldsDictionary();
        var updatedText = form.ToFieldValueLines();
        record.FormData = form;
        record.FormExtractionError = null;
        record.Text = updatedText;
        record.Status = MessageDeliveryStatus.AwaitingConfirmation;

        await _store.UpdateFormDataAsync(record.Id, form, updatedText, cancellationToken);

        if (botClient is not null)
        {
            await SendUpdatedConfirmationCardAsync(botClient, record, userMessage.MessageId, cancellationToken);
        }
    }

    private static bool TryApplyLocalKeyValueCorrections(ExtractedFormData form, string input)
    {
        var anyApplied = false;
        var lines = input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var sepIndex = line.IndexOf(':');
            if (sepIndex <= 0)
            {
                sepIndex = line.IndexOf('=');
            }
            if (sepIndex <= 0)
            {
                continue;
            }

            var keyPart = line[..sepIndex].Trim();
            var valPart = line[(sepIndex + 1)..].Trim();
            var cleanVal = valPart == "-" || string.IsNullOrWhiteSpace(valPart) ? null : valPart;

            if (int.TryParse(keyPart.TrimStart('#'), out var oneBasedIdx) &&
                oneBasedIdx >= 1 &&
                oneBasedIdx <= form.FieldItems.Count)
            {
                form.FieldItems[oneBasedIdx - 1].Value = cleanVal;
                anyApplied = true;
                continue;
            }

            form.UpsertField(keyPart, cleanVal);
            anyApplied = true;
        }

        if (anyApplied)
        {
            form.RebuildFieldsDictionary();
        }
        return anyApplied;
    }

    private async Task SendUpdatedConfirmationCardAsync(
        ITelegramBotClient botClient,
        QueuedMessage record,
        int replyToMessageId,
        CancellationToken cancellationToken)
    {
        if (record.ConfirmationMessageId.HasValue)
        {
            try
            {
                await botClient.EditMessageReplyMarkup(
                    chatId: record.ChatId,
                    messageId: record.ConfirmationMessageId.Value,
                    replyMarkup: null,
                    cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not clear reply markup on previous review message {MsgId}.", record.ConfirmationMessageId);
            }
        }

        var html = TelegramFormUiBuilder.BuildReviewHtml(record, isUpdatedAfterEdit: true);
        var keyboard = TelegramFormUiBuilder.BuildMainKeyboard(record);

        var sent = await botClient.SendMessage(
            chatId: record.ChatId,
            text: html,
            parseMode: ParseMode.Html,
            replyParameters: new ReplyParameters { MessageId = replyToMessageId },
            replyMarkup: keyboard,
            cancellationToken: cancellationToken);

        record.ConfirmationMessageId = sent.MessageId;
        await _store.SetConfirmationMessageIdAsync(record.Id, sent.MessageId, cancellationToken);
    }

    private async Task RefreshReviewCardAsync(
        ITelegramBotClient botClient,
        QueuedMessage record,
        bool includeKeyboard,
        CancellationToken cancellationToken)
    {
        var html = TelegramFormUiBuilder.BuildReviewHtml(record);
        var keyboard = includeKeyboard ? TelegramFormUiBuilder.BuildMainKeyboard(record) : null;

        if (record.ConfirmationMessageId.HasValue)
        {
            try
            {
                await botClient.EditMessageText(
                    chatId: record.ChatId,
                    messageId: record.ConfirmationMessageId.Value,
                    text: html,
                    parseMode: ParseMode.Html,
                    replyMarkup: keyboard,
                    cancellationToken: cancellationToken);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (ex.Message.Contains("message is not modified", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _logger.LogDebug(ex, "Could not edit review card {MsgId} for {RecordId}.", record.ConfirmationMessageId, record.Id);
            }
        }
    }

    private void RegisterEditSession(string channel, long chatId, long userId, PendingEditSession session)
    {
        if (_editSessions.TryRemove((channel, chatId, userId), out var previous))
        {
            _promptSessions.TryRemove((channel, chatId, previous.PromptMessageId), out _);
        }

        _editSessions[(channel, chatId, userId)] = session;
        if (session.PromptMessageId > 0)
        {
            _promptSessions[(channel, chatId, session.PromptMessageId)] = session;
        }
    }

    private void ClearSessionsForMessage(string messageId)
    {
        foreach (var kvp in _editSessions)
        {
            if (kvp.Value.MessageId == messageId)
            {
                _editSessions.TryRemove(kvp.Key, out _);
            }
        }

        foreach (var kvp in _promptSessions)
        {
            if (kvp.Value.MessageId == messageId)
            {
                _promptSessions.TryRemove(kvp.Key, out _);
            }
        }
    }

    private static async Task SafeAnswerCallbackAsync(
        ITelegramBotClient botClient,
        string callbackQueryId,
        string? text,
        CancellationToken cancellationToken)
    {
        try
        {
            await botClient.AnswerCallbackQuery(callbackQueryId, text, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ignore expired callback query IDs
        }
    }

    private static async Task SafeEditReplyMarkupAsync(
        ITelegramBotClient botClient,
        long chatId,
        int messageId,
        InlineKeyboardMarkup replyMarkup,
        CancellationToken cancellationToken)
    {
        try
        {
            await botClient.EditMessageReplyMarkup(
                chatId: chatId,
                messageId: messageId,
                replyMarkup: replyMarkup,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Ignore harmless edit conflicts
        }
    }

    private static string? FormatUserDisplayName(User? user)
    {
        if (user is null)
        {
            return null;
        }

        var full = string.Join(' ', new[] { user.FirstName, user.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return string.IsNullOrWhiteSpace(full) ? null : full;
    }

    private static (string FileId, string? FileName, string? MimeType)? TryResolveTelegramImage(Message message)
    {
        if (message.Photo is { Length: > 0 })
        {
            var largestPhoto = message.Photo
                .OrderByDescending(p => p.FileSize ?? (long)p.Width * p.Height)
                .First();

            return (largestPhoto.FileId, null, "image/jpeg");
        }

        if (message.Document is not null && IsImageDocument(message.Document))
        {
            return (message.Document.FileId, message.Document.FileName, message.Document.MimeType);
        }

        return null;
    }

    private static bool IsImageDocument(Document document)
    {
        if (!string.IsNullOrWhiteSpace(document.MimeType) &&
            document.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(document.FileName))
        {
            var ext = Path.GetExtension(document.FileName);
            return !string.IsNullOrWhiteSpace(ext) && ImageExtensions.Contains(ext);
        }

        return false;
    }

    private static string ResolveMimeType(string? declaredMimeType, string? fileName, string? telegramFilePath)
    {
        if (!string.IsNullOrWhiteSpace(declaredMimeType) &&
            declaredMimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return declaredMimeType.Equals("image/jpg", StringComparison.OrdinalIgnoreCase)
                ? "image/jpeg"
                : declaredMimeType.ToLowerInvariant();
        }

        var ext = Path.GetExtension(fileName);
        if (string.IsNullOrWhiteSpace(ext))
        {
            ext = Path.GetExtension(telegramFilePath);
        }

        return ext?.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".webp" => "image/webp",
            ".heic" => "image/heic",
            ".heif" => "image/heif",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            _ => "image/jpeg"
        };
    }

    private Task HandleErrorAsync(string channel, ITelegramBotClient botClient, Exception exception, HandleErrorSource source, CancellationToken cancellationToken)
    {
        _channels[channel].LastError = exception.Message;
        _logger.LogError(exception, "[{Channel}] Telegram polling error from {Source}.", channel, source);
        return Task.CompletedTask;
    }
}
