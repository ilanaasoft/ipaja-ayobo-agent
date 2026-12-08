using Microsoft.AspNetCore.Mvc;
using ServerBot.Configuration;
using ServerBot.Models;
using ServerBot.Services;

namespace ServerBot.Controllers;

[ApiController]
[Route("health")]
public sealed class HealthController : ControllerBase
{
    private readonly IMessageStore _store;
    private readonly DatabaseService _database;
    private readonly TelegramListenerService _telegram;
    private readonly IGeminiFormExtractor _formExtractor;
    private readonly ServerBotOptions _options;

    public HealthController(
        IMessageStore store,
        DatabaseService database,
        TelegramListenerService telegram,
        IGeminiFormExtractor formExtractor,
        ServerBotOptions options)
    {
        _store = store;
        _database = database;
        _telegram = telegram;
        _formExtractor = formExtractor;
        _options = options;
    }

    [HttpGet]
    public async Task<IActionResult> GetHealth([FromQuery] string? channel, CancellationToken ct)
    {
        string? normalizedChannel = null;
        if (!string.IsNullOrWhiteSpace(channel))
        {
            if (!TelegramChannels.TryNormalize(channel, out var parsed))
            {
                return BadRequest(new
                {
                    error = $"Invalid channel '{channel}'. Valid values are: {string.Join(", ", TelegramChannels.All)}."
                });
            }

            normalizedChannel = parsed;
        }

        var dbHealth = await _database.CheckHealthAsync(ct);
        var stats = dbHealth.Connected
            ? await _store.GetStatsAsync(normalizedChannel, ct)
            : new QueueStats(0, 0, 0, 0);

        var statsByChannel = dbHealth.Connected
            ? await _store.GetStatsByChannelAsync(ct)
            : TelegramChannels.All.ToDictionary(c => c, _ => new QueueStats(0, 0, 0, 0), StringComparer.OrdinalIgnoreCase);

        var botStatuses = _telegram.GetAllStatuses();
        var healthy = dbHealth.Connected;

        return Ok(new
        {
            status = healthy ? "healthy" : "degraded",
            database = new
            {
                connected = dbHealth.Connected,
                host = dbHealth.Host,
                port = dbHealth.Port,
                name = dbHealth.Database,
                error = dbHealth.Error
            },
            telegram = normalizedChannel is not null ? (object)botStatuses[normalizedChannel] : botStatuses,
            gemini = new
            {
                configured = _formExtractor.IsConfigured,
                model = _options.GeminiModel
            },
            channelFilter = normalizedChannel,
            awaitingConfirmationCount = stats.AwaitingConfirmationCount,
            unreadCount = stats.UnreadCount,
            readCount = stats.ReadCount,
            cancelledCount = stats.CancelledCount,
            channels = statsByChannel
        });
    }
}
