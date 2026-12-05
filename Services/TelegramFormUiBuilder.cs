using System.Net;
using System.Text;
using ServerBot.Models;
using Telegram.Bot.Types.ReplyMarkups;

namespace ServerBot.Services;

public static class TelegramFormUiBuilder
{
    private const int MaxTelegramHtmlChars = 3900;
    private const int FieldsPerPage = 8;

    public static string BuildReviewHtml(QueuedMessage message, bool isUpdatedAfterEdit = false)
    {
        var sb = new StringBuilder();

        if (message.Status == MessageDeliveryStatus.Unread || message.Status == MessageDeliveryStatus.Read)
        {
            sb.AppendLine("✅ <b>FORM CONFIRMED &amp; SUBMITTED</b>");
        }
        else if (message.Status == MessageDeliveryStatus.Cancelled)
        {
            sb.AppendLine("❌ <b>FORM CANCELLED</b> <i>(not sent)</i>");
        }
        else if (isUpdatedAfterEdit)
        {
            sb.AppendLine("✏️ <b>CORRECTED FORM DETAILS — PLEASE CONFIRM</b>");
        }
        else
        {
            sb.AppendLine("📋 <b>FORM REVIEW — PLEASE CONFIRM</b>");
        }

        sb.AppendLine();

        var form = message.FormData;
        if (form is null)
        {
            if (!string.IsNullOrWhiteSpace(message.FormExtractionError))
            {
                sb.AppendLine($"⚠️ <b>Extraction Error:</b> {Escape(Truncate(message.FormExtractionError, 280))}");
                sb.AppendLine();
                sb.AppendLine("<i>Tap <b>🔄 Retry Extraction</b>, add fields manually with <b>➕ Add Field</b>, or cancel.</i>");
            }
            else
            {
                sb.AppendLine("<i>No form fields extracted yet.</i>");
            }

            return sb.ToString();
        }

        form.RebuildFieldsDictionary();

        if (!string.IsNullOrWhiteSpace(form.FormTitle))
        {
            sb.AppendLine($"<b>{Escape(form.FormTitle)}</b>");
            sb.AppendLine();
        }

        if (form.FieldItems.Count == 0)
        {
            sb.AppendLine("<i>(No fields detected — tap ➕ Add Field to add details)</i>");
        }
        else
        {
            for (var i = 0; i < form.FieldItems.Count; i++)
            {
                var item = form.FieldItems[i];
                var valDisplay = string.IsNullOrWhiteSpace(item.Value)
                    ? string.Empty
                    : $" {Escape(item.Value)}";

                var line = $"<b>{Escape(item.Label)}:</b>{valDisplay}";
                if (sb.Length + line.Length > MaxTelegramHtmlChars - 260)
                {
                    sb.AppendLine($"<i>...and {form.FieldItems.Count - i} more field(s)</i>");
                    break;
                }

                sb.AppendLine(line);
            }
        }

        sb.AppendLine();

        if (message.Status == MessageDeliveryStatus.AwaitingConfirmation)
        {
            sb.AppendLine("<i>Tap <b>✅ Confirm &amp; Send</b> if accurate, tap <b>✏️ Edit Field</b> to change a value, or reply to this message with corrections (e.g. <code>Field: New Value</code>).</i>");
        }
        else if (message.Status is MessageDeliveryStatus.Unread or MessageDeliveryStatus.Read)
        {
            if (!string.IsNullOrWhiteSpace(message.ConfirmedByName))
            {
                sb.AppendLine($"<i>Confirmed by {Escape(message.ConfirmedByName)}.</i>");
            }
        }

        return sb.ToString();
    }

    public static InlineKeyboardMarkup BuildMainKeyboard(QueuedMessage message)
    {
        var id = message.Id;
        var rows = new List<InlineKeyboardButton[]>();

        if (message.FormData is null && !string.IsNullOrWhiteSpace(message.FormExtractionError))
        {
            rows.Add([InlineKeyboardButton.WithCallbackData("🔄 Retry Extraction", $"k|{id}")]);
            rows.Add([
                InlineKeyboardButton.WithCallbackData("➕ Add Field", $"a|{id}"),
                InlineKeyboardButton.WithCallbackData("❌ Cancel", $"x|{id}")
            ]);
            return new InlineKeyboardMarkup(rows);
        }

        rows.Add([InlineKeyboardButton.WithCallbackData("✅ Confirm & Send", $"c|{id}")]);
        rows.Add([
            InlineKeyboardButton.WithCallbackData("✏️ Edit Field", $"m|{id}|0"),
            InlineKeyboardButton.WithCallbackData("➕ Add Field", $"a|{id}")
        ]);
        rows.Add([
            InlineKeyboardButton.WithCallbackData("💬 Correct by Text", $"r|{id}"),
            InlineKeyboardButton.WithCallbackData("❌ Cancel", $"x|{id}")
        ]);

        return new InlineKeyboardMarkup(rows);
    }

    public static InlineKeyboardMarkup BuildEditFieldPickerKeyboard(QueuedMessage message, int page)
    {
        var id = message.Id;
        var form = message.FormData ?? new ExtractedFormData();
        form.RebuildFieldsDictionary();

        var totalFields = form.FieldItems.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalFields / (double)FieldsPerPage));
        var safePage = Math.Clamp(page, 0, totalPages - 1);

        var start = safePage * FieldsPerPage;
        var end = Math.Min(totalFields, start + FieldsPerPage);

        var rows = new List<InlineKeyboardButton[]>();
        var currentPair = new List<InlineKeyboardButton>(2);

        for (var i = start; i < end; i++)
        {
            var label = Truncate($"{i + 1}. {form.FieldItems[i].Label}", 28);
            currentPair.Add(InlineKeyboardButton.WithCallbackData(label, $"e|{id}|{i}"));
            if (currentPair.Count == 2)
            {
                rows.Add(currentPair.ToArray());
                currentPair.Clear();
            }
        }

        if (currentPair.Count > 0)
        {
            rows.Add(currentPair.ToArray());
        }

        if (totalPages > 1)
        {
            var nav = new List<InlineKeyboardButton>();
            if (safePage > 0)
            {
                nav.Add(InlineKeyboardButton.WithCallbackData("⬅️ Prev", $"m|{id}|{safePage - 1}"));
            }
            if (safePage < totalPages - 1)
            {
                nav.Add(InlineKeyboardButton.WithCallbackData("Next ➡️", $"m|{id}|{safePage + 1}"));
            }
            if (nav.Count > 0)
            {
                rows.Add(nav.ToArray());
            }
        }

        rows.Add([
            InlineKeyboardButton.WithCallbackData("🏷 Edit Form Title", $"t|{id}"),
            InlineKeyboardButton.WithCallbackData("↩️ Back", $"b|{id}")
        ]);

        return new InlineKeyboardMarkup(rows);
    }

    public static string Escape(string? text) =>
        string.IsNullOrEmpty(text) ? string.Empty : WebUtility.HtmlEncode(text);

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";
}
