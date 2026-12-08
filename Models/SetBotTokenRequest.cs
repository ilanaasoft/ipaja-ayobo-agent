namespace ServerBot.Models;

public sealed record SetBotTokenRequest(
    string Token,
    string? Channel = null,
    string? WebhookUrl = null,
    string? WebhookSecret = null);

public sealed record SetBotWebhookRequest(
    string? WebhookUrl,
    string? WebhookSecret = null);

public sealed record SetChannelConfigRequest(
    string? Token = null,
    string? WebhookUrl = null,
    string? WebhookSecret = null);
