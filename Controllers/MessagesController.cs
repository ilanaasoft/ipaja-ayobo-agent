using Microsoft.AspNetCore.Mvc;
using ServerBot.Models;
using ServerBot.Services;

namespace ServerBot.Controllers;

[ApiController]
[Route("messages")]
public sealed class MessagesController : ControllerBase
{
    private readonly IMessageStore _store;

    public MessagesController(IMessageStore store)
    {
        _store = store;
    }

    [HttpGet]
    public async Task<IActionResult> GetMessages(
        [FromQuery] string? status,
        [FromQuery] int? limit,
        CancellationToken ct)
    {
        MessageDeliveryStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = status.Trim();
            if (normalized.Equals("pending", StringComparison.OrdinalIgnoreCase))
            {
                parsedStatus = MessageDeliveryStatus.Unread;
            }
            else if (Enum.TryParse<MessageDeliveryStatus>(normalized, ignoreCase: true, out var parsed) &&
                     Enum.IsDefined(parsed))
            {
                parsedStatus = parsed;
            }
            else
            {
                return BadRequest(new
                {
                    error = $"Invalid status '{status}'. Valid values are: Unread, Read, AwaitingConfirmation, Cancelled."
                });
            }
        }

        int? clampedLimit = limit.HasValue ? Math.Clamp(limit.Value, 1, 1000) : null;
        var messages = await _store.GetAllAsync(parsedStatus, clampedLimit, ct);
        return Ok(messages);
    }

    [HttpGet("awaiting-confirmation")]
    public async Task<IActionResult> GetAwaitingConfirmation(CancellationToken ct)
    {
        var awaiting = await _store.GetAwaitingConfirmationAsync(ct);
        return Ok(awaiting);
    }

    [HttpGet("unread")]
    public async Task<IActionResult> GetUnread(CancellationToken ct)
    {
        var unread = await _store.GetUnreadAsync(ct);
        return Ok(unread);
    }

    [HttpGet("read")]
    public async Task<IActionResult> GetRead([FromQuery] int? limit, CancellationToken ct)
    {
        var count = Math.Clamp(limit ?? 50, 1, 500);
        var read = await _store.GetReadAsync(count, ct);
        return Ok(read);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetById([FromRoute] string id, CancellationToken ct)
    {
        var message = await _store.GetByIdAsync(id, ct);
        if (message is null)
        {
            return NotFound(new { error = $"Message '{id}' was not found." });
        }

        return Ok(message);
    }

    [HttpPost("{id}/read")]
    [HttpPatch("{id}/read")]
    public async Task<IActionResult> MarkAsRead([FromRoute] string id, CancellationToken ct)
    {
        var result = await _store.MarkAsReadAsync(id, ct);

        return result.Outcome switch
        {
            MarkAsReadOutcome.NotFound => NotFound(new { error = result.Error }),
            MarkAsReadOutcome.InvalidState => Conflict(new
            {
                error = result.Error,
                id = result.Message?.Id,
                status = result.Message?.Status
            }),
            MarkAsReadOutcome.AlreadyRead => Ok(new
            {
                id = result.Message!.Id,
                status = result.Message.Status,
                alreadyRead = true,
                readAtUtc = result.Message.ReadAtUtc,
                message = result.Message
            }),
            _ => Ok(new
            {
                id = result.Message!.Id,
                status = result.Message.Status,
                alreadyRead = false,
                readAtUtc = result.Message.ReadAtUtc,
                message = result.Message
            })
        };
    }
}
