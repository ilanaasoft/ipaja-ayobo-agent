namespace ServerBot.Models;

public sealed class ExtractedFormField
{
    public required string Label { get; set; }
    public string? Value { get; set; }
    public string? Section { get; set; }
}

public sealed class ExtractedFormData
{
    public string? FormTitle { get; set; }
    public string? FormType { get; set; }
    public string? Summary { get; set; }
    public string Details { get; set; } = string.Empty;
    public string? RawText { get; set; }
    public Dictionary<string, string?> Fields { get; set; } = new(StringComparer.Ordinal);
    public List<ExtractedFormField> FieldItems { get; set; } = [];
    public string? Model { get; init; }
    public DateTimeOffset ExtractedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public static string NormalizeLabel(string? rawLabel)
    {
        if (string.IsNullOrWhiteSpace(rawLabel))
        {
            return string.Empty;
        }

        return rawLabel.Trim().TrimEnd(':').Trim();
    }

    public void RebuildFieldsDictionary()
    {
        if (FieldItems.Count == 0 && Fields.Count > 0)
        {
            foreach (var kvp in Fields)
            {
                var cleanKey = NormalizeLabel(kvp.Key);
                if (!string.IsNullOrWhiteSpace(cleanKey))
                {
                    FieldItems.Add(new ExtractedFormField
                    {
                        Label = cleanKey,
                        Value = string.IsNullOrWhiteSpace(kvp.Value) ? null : kvp.Value.Trim()
                    });
                }
            }
        }

        var rebuilt = new Dictionary<string, string?>(StringComparer.Ordinal);
        var normalizedItems = new List<ExtractedFormField>(FieldItems.Count);

        foreach (var item in FieldItems)
        {
            var label = NormalizeLabel(item.Label);
            if (string.IsNullOrWhiteSpace(label))
            {
                continue;
            }

            var cleanVal = string.IsNullOrWhiteSpace(item.Value) ? null : item.Value.Trim();
            var cleanSection = string.IsNullOrWhiteSpace(item.Section) ? null : NormalizeLabel(item.Section);

            item.Label = label;
            item.Value = cleanVal;
            item.Section = cleanSection;
            normalizedItems.Add(item);

            var dictKey = label;
            if (rebuilt.ContainsKey(dictKey) && !string.IsNullOrWhiteSpace(cleanSection))
            {
                dictKey = $"{cleanSection} - {label}";
            }

            if (rebuilt.ContainsKey(dictKey))
            {
                var suffix = 2;
                while (rebuilt.ContainsKey($"{dictKey} ({suffix})"))
                {
                    suffix++;
                }
                dictKey = $"{dictKey} ({suffix})";
            }

            rebuilt[dictKey] = cleanVal;
        }

        FieldItems = normalizedItems;
        Fields = rebuilt;
        Details = ToFieldValueLines();
    }

    public string ToFieldValueLines()
    {
        var items = FieldItems.Count > 0
            ? FieldItems
            : Fields.Select(kv => new ExtractedFormField { Label = kv.Key, Value = kv.Value }).ToList();

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string>(items.Count);

        foreach (var item in items)
        {
            var label = NormalizeLabel(item.Label);
            if (string.IsNullOrWhiteSpace(label))
            {
                continue;
            }

            var displayKey = label;
            if (seenKeys.Contains(displayKey) && !string.IsNullOrWhiteSpace(item.Section))
            {
                displayKey = $"{NormalizeLabel(item.Section)} - {label}";
            }
            if (seenKeys.Contains(displayKey))
            {
                var suffix = 2;
                while (seenKeys.Contains($"{displayKey} ({suffix})"))
                {
                    suffix++;
                }
                displayKey = $"{displayKey} ({suffix})";
            }
            seenKeys.Add(displayKey);

            var val = item.Value?.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim() ?? string.Empty;
            lines.Add(string.IsNullOrEmpty(val) ? $"{displayKey}:" : $"{displayKey}: {val}");
        }

        return string.Join("\n", lines);
    }
}
