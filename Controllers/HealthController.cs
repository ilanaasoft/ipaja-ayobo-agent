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
    public async Task<IActionResult> GetHealth(CancellationToken ct)
    {
        var dbHealth = await _database.CheckHealthAsync(ct);
        var stats = dbHealth.Connected ? await _store.GetStatsAsync(ct) : new QueueStats(0, 0, 0, 0);
        var botStatus = _telegram.GetStatus();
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
            telegram = botStatus,
            gemini = new
            {
                configured = _formExtractor.IsConfigured,
                model = _options.GeminiModel
            },
            awaitingConfirmationCount = stats.AwaitingConfirmationCount,
            unreadCount = stats.UnreadCount,
            readCount = stats.ReadCount,
            cancelledCount = stats.CancelledCount
        });
    }
}
