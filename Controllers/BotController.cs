using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using ServerBot.Configuration;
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
    private readonly ServerBotOptions _options;

    public BotController(TelegramListenerService telegram, ServerBotOptions options)
    {
        _telegram = telegram;
        _options = options;
    }

    [HttpGet("status")]
    public IActionResult GetStatus()
    {
        return Ok(_telegram.GetStatus());
    }

    [HttpPost("token")]
    [RequireAdminSecret]
    public async Task<IActionResult> SetToken([FromBody] SetBotTokenRequest body, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(body.Token))
        {
            return BadRequest(new { error = "The 'token' field is required." });
        }

        var result = await _telegram.SetBotTokenAsync(body.Token, ct);
        if (!result.Success)
        {
            return BadRequest(new { error = result.Error });
        }

        return Ok(new
        {
            message = result.Mode == "webhook"
                ? "Telegram bot token updated, saved to PostgreSQL, and webhook registered."
                : "Telegram bot token updated and saved to PostgreSQL (long polling active).",
            mode = result.Mode,
            webhookUrl = result.WebhookUrl,
            botId = result.BotId,
            username = result.Username,
            firstName = result.FirstName,
            isActive = true
        });
    }

    [HttpPost("webhook")]
    public async Task<IActionResult> ReceiveWebhook([FromBody] Update update, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_options.TelegramWebhookSecret))
        {
            var headerSecret = Request.Headers["X-Telegram-Bot-Api-Secret-Token"].ToString();
            var expectedBytes = Encoding.UTF8.GetBytes(_options.TelegramWebhookSecret);
            var providedBytes = Encoding.UTF8.GetBytes(headerSecret);

            if (!CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes))
            {
                return Unauthorized();
            }
        }

        await _telegram.ProcessUpdateAsync(update, ct);
        return Ok();
    }
}
