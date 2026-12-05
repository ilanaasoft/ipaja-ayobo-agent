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
    bool IsActive,
    string Mode,
    string? WebhookUrl,
    long? BotId,
    string? Username,
    string? FirstName,
    string? LastError);

public sealed record BotTokenUpdateResult(
    bool Success,
    string? Mode = null,
    string? WebhookUrl = null,
    long? BotId = null,
    string? Username = null,
    string? FirstName = null,
    string? Error = null);

public sealed class TelegramListenerService : BackgroundService
{
    public const string BotTokenSettingKey = "telegram_bot_token";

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

    private readonly ServerBotOptions _options;
    private readonly IMessageStore _store;
    private readonly DatabaseService _database;
    private readonly IGeminiFormExtractor _formExtractor;
    private readonly ILogger<TelegramListenerService> _logger;

    private readonly SemaphoreSlim _switchLock = new(1, 1);
    private readonly ConcurrentDictionary<(long ChatId, long UserId), PendingEditSession> _editSessions = new();
    private readonly ConcurrentDictionary<(long ChatId, int PromptMsgId), PendingEditSession> _promptSessions = new();

    private CancellationToken _hostStoppingToken;
    private CancellationTokenSource? _pollingCts;
    private ITelegramBotClient? _botClient;

    private bool _isActive;
    private string _mode = "inactive";
    private string? _webhookUrl;
    private long? _botId;
    private string? _botUsername;
    private string? _botFirstName;
    private string? _lastError;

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
    }

    public BotStatus GetStatus() => new(_isActive, _mode, _webhookUrl, _botId, _botUsername, _botFirstName, _lastError);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _hostStoppingToken = stoppingToken;

        var initialToken = await ResolveInitialTokenAsync(stoppingToken);
        if (IsPlaceholderOrEmpty(initialToken))
        {
            _logger.LogWarning(
                "No Telegram bot token configured yet. Set TELEGRAM_BOT_TOKEN in .env or call POST /bot/token.");
        }
        else
        {
            var result = await ConfigureBotAsync(initialToken!, persistToDb: false, stoppingToken);
            if (!result.Success)
            {
                _logger.LogError("Initial Telegram bot startup failed: {Error}", result.Error);
            }
        }

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("TelegramListenerService stopping.");
            _pollingCts?.Cancel();
            _pollingCts?.Dispose();
        }
    }

    public Task<BotTokenUpdateResult> SetBotTokenAsync(string newToken, CancellationToken cancellationToken = default)
    {
        if (IsPlaceholderOrEmpty(newToken))
        {
            return Task.FromResult(new BotTokenUpdateResult(false, Error: "Bot token cannot be empty."));
        }

        return ConfigureBotAsync(newToken.Trim(), persistToDb: true, cancellationToken);
    }

    public Task ProcessUpdateAsync(Update update, CancellationToken cancellationToken = default)
    {
        return HandleUpdateCoreAsync(update, cancellationToken);
    }

    private async Task<string?> ResolveInitialTokenAsync(CancellationToken cancellationToken)
    {
        try
        {
            var dbToken = await _database.GetSettingAsync(BotTokenSettingKey, cancellationToken);
            if (!IsPlaceholderOrEmpty(dbToken))
            {
                _logger.LogInformation("Loaded Telegram bot token from PostgreSQL (serverbot_settings).");
                return dbToken;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read Telegram bot token from PostgreSQL; falling back to .env.");
        }

        return _options.TelegramBotToken;
    }

    private async Task<ITelegramBotClient?> EnsureBotClientAsync(CancellationToken cancellationToken)
    {
        if (_botClient is not null)
        {
            return _botClient;
        }

        var token = await ResolveInitialTokenAsync(cancellationToken);
        if (IsPlaceholderOrEmpty(token))
        {
            return null;
        }

        _botClient = new TelegramBotClient(token!.Trim());
        return _botClient;
    }

    private async Task<BotTokenUpdateResult> ConfigureBotAsync(
        string token,
        bool persistToDb,
        CancellationToken cancellationToken)
    {
        await _switchLock.WaitAsync(cancellationToken);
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
                _lastError = $"Telegram rejected token: {ex.Message}";
                return new BotTokenUpdateResult(false, Error: _lastError);
            }

            // Stop any active long-polling loop before switching modes or tokens.
            if (_pollingCts is not null)
            {
                try
                {
                    await _pollingCts.CancelAsync();
                }
                finally
                {
                    _pollingCts.Dispose();
                    _pollingCts = null;
                }
            }

            var webhookUrl = _options.ResolveWebhookEndpointUrl();
            if (!string.IsNullOrWhiteSpace(webhookUrl))
            {
                try
                {
                    var webhookSecret = string.IsNullOrWhiteSpace(_options.TelegramWebhookSecret)
                        ? null
                        : _options.TelegramWebhookSecret;

                    await botClient.SetWebhook(
                        url: webhookUrl,
                        allowedUpdates: AllowedUpdateTypes,
                        secretToken: webhookSecret,
                        cancellationToken: cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _lastError = $"Failed to set Telegram webhook to '{webhookUrl}': {ex.Message}";
                    return new BotTokenUpdateResult(false, Error: _lastError);
                }

                if (persistToDb)
                {
                    await _database.SetSettingAsync(BotTokenSettingKey, token, cancellationToken);
                }

                _botClient = botClient;
                _isActive = true;
                _mode = "webhook";
                _webhookUrl = webhookUrl;
                _botId = me.Id;
                _botUsername = me.Username;
                _botFirstName = me.FirstName;
                _lastError = null;

                _logger.LogInformation(
                    "Telegram bot @{Username} (Id: {BotId}) configured in webhook mode -> {WebhookUrl}.",
                    me.Username,
                    me.Id,
                    webhookUrl);

                return new BotTokenUpdateResult(true, "webhook", webhookUrl, me.Id, me.Username, me.FirstName);
            }

            // Fallback: long polling when TELEGRAM_WEBHOOK_URL is not configured.
            if (persistToDb)
            {
                await _database.SetSettingAsync(BotTokenSettingKey, token, cancellationToken);
            }

            _pollingCts = _hostStoppingToken.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_hostStoppingToken)
                : new CancellationTokenSource();

            var receiverOptions = new ReceiverOptions
            {
                AllowedUpdates = AllowedUpdateTypes
            };

            botClient.StartReceiving(
                updateHandler: (_, update, ct) => HandleUpdateCoreAsync(update, ct),
                errorHandler: HandleErrorAsync,
                receiverOptions: receiverOptions,
                cancellationToken: _pollingCts.Token);

            _botClient = botClient;
            _isActive = true;
            _mode = "polling";
            _webhookUrl = null;
            _botId = me.Id;
            _botUsername = me.Username;
            _botFirstName = me.FirstName;
            _lastError = null;

            _logger.LogInformation(
                "Telegram bot @{Username} (Id: {BotId}) connected in long-polling mode.",
                me.Username,
                me.Id);

            return new BotTokenUpdateResult(true, "polling", null, me.Id, me.Username, me.FirstName);
        }
        finally
        {
            _switchLock.Release();
        }
    }

    private static bool IsPlaceholderOrEmpty(string? token)
    {
        return string.IsNullOrWhiteSpace(token) ||
               token.Trim().StartsWith("your_", StringComparison.OrdinalIgnoreCase);
    }

    private async Task HandleUpdateCoreAsync(Update update, CancellationToken cancellationToken)
    {
        if (update.CallbackQuery is not null)
        {
            await HandleCallbackQueryAsync(update.CallbackQuery, cancellationToken);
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
                "Ignoring non-text/non-image Telegram message {MessageId} in chat {ChatId}.",
                message.MessageId,
                message.Chat.Id);
            return;
        }

        // If this is a text message (not an image upload), check if it belongs to an active form edit/correction/confirmation flow.
        if (imageRef is null && !string.IsNullOrWhiteSpace(message.Text))
        {
            var handledAsFormInteraction = await TryHandleFormTextInteractionAsync(message, cancellationToken);
            if (handledAsFormInteraction)
            {
                return;
            }
        }

        var messageId = $"tg:{message.Chat.Id}:{message.MessageId}";
        if (await _store.ExistsAsync(messageId, cancellationToken))
        {
            _logger.LogDebug("Message {MessageId} is already in PostgreSQL store; skipping duplicate update.", messageId);
            return;
        }

        var senderName = FormatUserDisplayName(message.From);

        if (imageRef is not null)
        {
            await HandleFormImageUploadAsync(update.Id, message, messageId, senderName, imageRef.Value, cancellationToken);
            return;
        }

        // Plain text message: save as Unread so it can be fetched via the HTTP API.
        var queuedTextMessage = new QueuedMessage
        {
            Id = messageId,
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
            _logger.LogDebug("Message {MessageId} is already in PostgreSQL store; skipping duplicate enqueue.", queuedTextMessage.Id);
            return;
        }

        _logger.LogInformation(
            "Saved text message {MessageId} from chat {ChatId} into PostgreSQL as Unread.",
            queuedTextMessage.Id,
            queuedTextMessage.ChatId);
    }

    private async Task HandleFormImageUploadAsync(
        int telegramUpdateId,
        Message message,
        string messageId,
        string? senderName,
        (string FileId, string? FileName, string? MimeType) imageRef,
        CancellationToken cancellationToken)
    {
        var botClient = await EnsureBotClientAsync(cancellationToken)
            ?? throw new InvalidOperationException("Cannot download Telegram image because Telegram bot token is not configured.");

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
            _logger.LogWarning(ex, "Could not send initial extraction status reply in chat {ChatId}.", message.Chat.Id);
        }

        _logger.LogInformation(
            "Downloading uploaded image (fileId={FileId}) for Telegram message {MessageId} in chat {ChatId}...",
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
                "Extracting form details and fields via Gemini ({Model}) for message {MessageId} ({SizeBytes} bytes)...",
                _options.GeminiModel,
                messageId,
                imageBytes.Length);

            extractedForm = await _formExtractor.ExtractFormAsync(imageBase64, mimeType, caption, cancellationToken);

            _logger.LogInformation(
                "Extracted {FieldCount} form field(s) (title='{FormTitle}') for message {MessageId}.",
                extractedForm.Fields.Count,
                extractedForm.FormTitle ?? "n/a",
                messageId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            extractionError = ex.Message;
            _logger.LogError(ex, "Gemini form extraction failed on upload for {MessageId}.", messageId);
        }

        var resolvedText = extractedForm is not null
            ? extractedForm.ToFieldValueLines()
            : (caption ?? string.Empty);

        var queuedMessage = new QueuedMessage
        {
            Id = messageId,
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
            _logger.LogDebug("Form message {MessageId} is already in PostgreSQL store; skipping duplicate.", queuedMessage.Id);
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
                _logger.LogWarning(ex, "Could not edit status message {StatusMsgId}; sending new review message.", statusReply.MessageId);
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
            "Saved form image {MessageId} in PostgreSQL as AwaitingConfirmation (confirmationMsgId={ConfirmationMsgId}). Waiting for user confirmation before marking as Unread.",
            queuedMessage.Id,
            queuedMessage.ConfirmationMessageId);
    }

    private async Task HandleCallbackQueryAsync(CallbackQuery callback, CancellationToken cancellationToken)
    {
        var botClient = await EnsureBotClientAsync(cancellationToken);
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
                    "Form {MessageId} confirmed on Telegram by user {UserId} ({UserName}). Marked as Unread.",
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

                _logger.LogInformation("Form {MessageId} cancelled on Telegram by user {UserId}.", messageId, userId);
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

                RegisterEditSession(chatId.Value, userId, new PendingEditSession(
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

                RegisterEditSession(chatId.Value, userId, new PendingEditSession(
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
                    text: "➕ Send the new field as <code>Field Name: Value</code>\nExample: <code>Occupation: Engineer</code>\n\n<i>Or send /cancel to abort:</i>",
                    parseMode: ParseMode.Html,
                    replyMarkup: new ForceReplyMarkup { Selective = true, InputFieldPlaceholder = "Field Name: Value" },
                    cancellationToken: cancellationToken);

                RegisterEditSession(chatId.Value, userId, new PendingEditSession(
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

                RegisterEditSession(chatId.Value, userId, new PendingEditSession(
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

    private async Task<bool> TryHandleFormTextInteractionAsync(Message message, CancellationToken cancellationToken)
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
            _promptSessions.TryRemove((chatId, message.ReplyToMessage.MessageId), out var byPrompt))
        {
            session = byPrompt;
            if (userId.HasValue)
            {
                _editSessions.TryRemove((chatId, userId.Value), out _);
            }
        }
        else if (userId.HasValue &&
                 _editSessions.TryGetValue((chatId, userId.Value), out var byUser))
        {
            // Expire stale edit prompts older than 30 minutes
            if (DateTimeOffset.UtcNow - byUser.CreatedAtUtc > TimeSpan.FromMinutes(30))
            {
                _editSessions.TryRemove((chatId, userId.Value), out _);
                _promptSessions.TryRemove((chatId, byUser.PromptMessageId), out _);
            }
            else
            {
                session = byUser;
                _editSessions.TryRemove((chatId, userId.Value), out _);
                _promptSessions.TryRemove((chatId, byUser.PromptMessageId), out _);
            }
        }

        var botClient = await EnsureBotClientAsync(cancellationToken);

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

            await ApplySessionEditAsync(botClient, message, targetRecord, session, rawText, cancellationToken);
            return true;
        }

        // 2. Check if the user replied directly to a Form Review card (or the original uploaded form photo),
        //    OR if the user has an open AwaitingConfirmation form in this chat and sent correction/confirm text directly.
        QueuedMessage? activeForm = null;
        var wasExplicitReply = false;

        if (message.ReplyToMessage is not null)
        {
            var candidate = await _store.GetByConfirmationMessageAsync(chatId, message.ReplyToMessage.MessageId, cancellationToken);
            if (candidate is not null && candidate.MessageType == "image_form")
            {
                activeForm = candidate;
                wasExplicitReply = true;
            }
        }

        if (activeForm is null)
        {
            activeForm = await _store.GetLatestAwaitingConfirmationForUserAsync(chatId, userId, cancellationToken);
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

            await ApplySessionEditAsync(botClient, message, activeForm, adHocSession, rawText, cancellationToken);
            return true;
        }

        return false;
    }

    private async Task ApplySessionEditAsync(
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
                var colonIndex = input.IndexOf(':');
                if (colonIndex <= 0)
                {
                    if (botClient is not null)
                    {
                        var retryPrompt = await botClient.SendMessage(
                            chatId: userMessage.Chat.Id,
                            text: "⚠️ Please use the format <code>Field Name: Value</code> (for example, <code>Branch: Ikeja</code>), or send /cancel:",
                            parseMode: ParseMode.Html,
                            replyParameters: new ReplyParameters { MessageId = userMessage.MessageId },
                            replyMarkup: new ForceReplyMarkup { Selective = true, InputFieldPlaceholder = "Field Name: Value" },
                            cancellationToken: cancellationToken);

                        if (userMessage.From is not null)
                        {
                            RegisterEditSession(userMessage.Chat.Id, userMessage.From.Id, session with
                            {
                                PromptMessageId = retryPrompt.MessageId,
                                CreatedAtUtc = DateTimeOffset.UtcNow
                            });
                        }
                    }
                    return;
                }

                var label = ExtractedFormData.NormalizeLabel(input[..colonIndex]);
                var val = input[(colonIndex + 1)..].Trim();
                var existing = form.FieldItems.FirstOrDefault(f => f.Label.Equals(label, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    existing.Value = string.IsNullOrWhiteSpace(val) ? null : val;
                }
                else
                {
                    form.FieldItems.Add(new ExtractedFormField
                    {
                        Label = label,
                        Value = string.IsNullOrWhiteSpace(val) ? null : val
                    });
                }
                form.RebuildFieldsDictionary();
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
                    _logger.LogWarning(ex, "Gemini correction call failed for {MessageId}; attempting local Key:Value parse fallback.", record.Id);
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
            // Send a fresh message with the full corrected Form Field: Form Value details
            // so the user sees the updated form right below their edit and must explicitly confirm it.
            await SendUpdatedConfirmationCardAsync(botClient, record, userMessage.MessageId, cancellationToken);
        }
    }

    private static bool TryApplyLocalKeyValueCorrections(ExtractedFormData form, string input)
    {
        var anyApplied = false;
        var lines = input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var keyPart = line[..colon].Trim();
            var valPart = line[(colon + 1)..].Trim();
            var cleanVal = valPart == "-" || string.IsNullOrWhiteSpace(valPart) ? null : valPart;

            if (int.TryParse(keyPart.TrimStart('#'), out var oneBasedIdx) &&
                oneBasedIdx >= 1 &&
                oneBasedIdx <= form.FieldItems.Count)
            {
                form.FieldItems[oneBasedIdx - 1].Value = cleanVal;
                anyApplied = true;
                continue;
            }

            var match = form.FieldItems.FirstOrDefault(f => f.Label.Equals(keyPart, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                match.Value = cleanVal;
            }
            else
            {
                form.FieldItems.Add(new ExtractedFormField { Label = keyPart, Value = cleanVal });
            }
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
        // Remove inline buttons from the superseded card above so only the latest corrected card has active buttons.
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

    private void RegisterEditSession(long chatId, long userId, PendingEditSession session)
    {
        if (_editSessions.TryRemove((chatId, userId), out var previous))
        {
            _promptSessions.TryRemove((chatId, previous.PromptMessageId), out _);
        }

        _editSessions[(chatId, userId)] = session;
        if (session.PromptMessageId > 0)
        {
            _promptSessions[(chatId, session.PromptMessageId)] = session;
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

    private Task HandleErrorAsync(ITelegramBotClient botClient, Exception exception, HandleErrorSource source, CancellationToken cancellationToken)
    {
        _lastError = exception.Message;
        _logger.LogError(exception, "Telegram polling error from {Source}.", source);
        return Task.CompletedTask;
    }
}
