using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using ServerBot.Filters;
using ServerBot.Models;
using ServerBot.Services;
using Telegram.Bot.Types;

namespace ServerBot.Controllers;

[ApiController]
[Route("bot")]
public sealed class BotController : ControllerBase
{
    private readonly TelegramListenerService _telegram;

    public BotController(TelegramListenerService telegram)
    {
        _telegram = telegram;
    }

    [HttpGet("status")]
    public IActionResult GetStatus()
    {
        var channels = _telegram.GetAllStatuses();
        return Ok(new
        {
            channels
        });
    }

    [HttpGet("{channel}/status")]
    public IActionResult GetChannelStatus([FromRoute] string channel)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return InvalidChannelResult(channel);
        }

        return Ok(_telegram.GetStatus(normalized));
    }

    [HttpPost("token")]
    [RequireAdminSecret]
    public async Task<IActionResult> SetToken([FromBody] SetBotTokenRequest body, CancellationToken ct)
    {
        var rawChannel = string.IsNullOrWhiteSpace(body.Channel) ? TelegramChannels.Ipaja : body.Channel;
        if (!TelegramChannels.TryNormalize(rawChannel, out var normalized))
        {
            return InvalidChannelResult(rawChannel);
        }

        return await SetChannelTokenInternalAsync(normalized, body, ct);
    }

    [HttpPost("{channel}/token")]
    [RequireAdminSecret]
    public async Task<IActionResult> SetChannelToken(
        [FromRoute] string channel,
        [FromBody] SetBotTokenRequest body,
        CancellationToken ct)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return InvalidChannelResult(channel);
        }

        return await SetChannelTokenInternalAsync(normalized, body, ct);
    }

    [HttpPut("{channel}/webhook")]
    [HttpPost("{channel}/webhook-config")]
    [RequireAdminSecret]
    public async Task<IActionResult> SetChannelWebhook(
        [FromRoute] string channel,
        [FromBody] SetBotWebhookRequest body,
        CancellationToken ct)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return InvalidChannelResult(channel);
        }

        var result = await _telegram.SetWebhookConfigAsync(
            normalized,
            body.WebhookUrl,
            body.WebhookSecret,
            updateWebhookSecret: body.WebhookSecret is not null,
            ct);

        if (!result.Success)
        {
            return BadRequest(new { error = result.Error });
        }

        var message = result.Mode switch
        {
            "webhook" => $"Webhook for channel '{normalized}' saved to PostgreSQL and registered with Telegram.",
            "polling" => $"Webhook for channel '{normalized}' cleared in PostgreSQL; switched to long polling.",
            _ => $"Webhook configuration for channel '{normalized}' saved to PostgreSQL (will apply once a bot token is configured)."
        };

        return Ok(new
        {
            message,
            channel = result.Channel,
            mode = result.Mode,
            webhookUrl = result.WebhookUrl,
            hasWebhookSecret = result.HasWebhookSecret,
            botId = result.BotId,
            username = result.Username,
            firstName = result.FirstName,
            isActive = result.Mode is "webhook" or "polling"
        });
    }

    [HttpPost("{channel}/config")]
    [RequireAdminSecret]
    public async Task<IActionResult> ConfigureChannel(
        [FromRoute] string channel,
        [FromBody] SetChannelConfigRequest body,
        CancellationToken ct)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return InvalidChannelResult(channel);
        }

        if (body.Token is null && body.WebhookUrl is null && body.WebhookSecret is null)
        {
            return BadRequest(new { error = "Provide at least one of 'token', 'webhookUrl', or 'webhookSecret'." });
        }

        var result = await _telegram.ConfigureChannelAsync(
            normalized,
            token: body.Token,
            webhookUrl: body.WebhookUrl,
            updateWebhookUrl: body.WebhookUrl is not null,
            webhookSecret: body.WebhookSecret,
            updateWebhookSecret: body.WebhookSecret is not null,
            ct);

        if (!result.Success)
        {
            return BadRequest(new { error = result.Error });
        }

        return Ok(new
        {
            message = result.Mode switch
            {
                "webhook" => $"Channel '{normalized}' configuration saved to PostgreSQL and webhook registered.",
                "polling" => $"Channel '{normalized}' configuration saved to PostgreSQL (long polling active).",
                _ => $"Channel '{normalized}' configuration saved to PostgreSQL."
            },
            channel = result.Channel,
            mode = result.Mode,
            webhookUrl = result.WebhookUrl,
            hasWebhookSecret = result.HasWebhookSecret,
            botId = result.BotId,
            username = result.Username,
            firstName = result.FirstName,
            isActive = result.Mode is "webhook" or "polling"
        });
    }

    [HttpPost("webhook")]
    public Task<IActionResult> ReceiveDefaultWebhook([FromBody] Update update, CancellationToken ct)
    {
        return ReceiveWebhookInternalAsync(TelegramChannels.Ipaja, update, ct);
    }

    [HttpPost("webhook/{channel}")]
    public Task<IActionResult> ReceiveChannelWebhook(
        [FromRoute] string channel,
        [FromBody] Update update,
        CancellationToken ct)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return Task.FromResult<IActionResult>(InvalidChannelResult(channel));
        }

        return ReceiveWebhookInternalAsync(normalized, update, ct);
    }

    private async Task<IActionResult> SetChannelTokenInternalAsync(
        string normalizedChannel,
        SetBotTokenRequest body,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Token))
        {
            return BadRequest(new { error = "The 'token' field is required." });
        }

        var result = await _telegram.SetBotTokenAsync(
            normalizedChannel,
            body.Token,
            body.WebhookUrl,
            body.WebhookSecret,
            ct);

        if (!result.Success)
        {
            return BadRequest(new { error = result.Error });
        }

        return Ok(new
        {
            message = result.Mode == "webhook"
                ? $"Telegram bot token for channel '{normalizedChannel}' updated, saved to PostgreSQL, and webhook registered."
                : $"Telegram bot token for channel '{normalizedChannel}' updated and saved to PostgreSQL (long polling active).",
            channel = result.Channel,
            mode = result.Mode,
            webhookUrl = result.WebhookUrl,
            hasWebhookSecret = result.HasWebhookSecret,
            botId = result.BotId,
            username = result.Username,
            firstName = result.FirstName,
            isActive = true
        });
    }

    private async Task<IActionResult> ReceiveWebhookInternalAsync(string channel, Update update, CancellationToken ct)
    {
        var expectedSecret = _telegram.GetActiveWebhookSecret(channel);
        if (!string.IsNullOrWhiteSpace(expectedSecret))
        {
            var headerSecret = Request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString();
            var expectedBytes = Encoding.UTF8.GetBytes(expectedSecret);
            var providedBytes = Encoding.UTF8.GetBytes(headerSecret);

            if (!CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
            {
                return Unauthorized();
            }
        }

        await _telegram.ProcessUpdateAsync(channel, update, ct);
        return Ok();
    }

    private IActionResult InvalidChannelResult(string channel) =>
        BadRequest(new
        {
            error = $"Invalid channel '{channel}'. Valid values are: {string.Join(", ", TelegramChannels.All)}."
        });
}
