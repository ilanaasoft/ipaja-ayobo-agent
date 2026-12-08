using System.Text;
using System.Text.RegularExpressions;

namespace ServerBot.Models;

public sealed class ExtractedFormField
{
    public required string Label { get; set; }
    public string? Key { get; set; }
    public string? Value { get; set; }
    public string? Section { get; set; }
}

public sealed partial class ExtractedFormData
{
    public const string PhCodeCanonicalKey = "phCode";
    public const string ProfessionCanonicalKey = "profession";

    private static readonly Dictionary<string, string> AliasToCanonicalKey = new(StringComparer.Ordinal)
    {
        // PH Code / Peace House Code variants
        ["phcode"] = PhCodeCanonicalKey,
        ["phno"] = PhCodeCanonicalKey,
        ["phnumber"] = PhCodeCanonicalKey,
        ["phnum"] = PhCodeCanonicalKey,
        ["phid"] = PhCodeCanonicalKey,
        ["peacehousecode"] = PhCodeCanonicalKey,
        ["peacehouseid"] = PhCodeCanonicalKey,
        ["peacehouseno"] = PhCodeCanonicalKey,
        ["peacehousenumber"] = PhCodeCanonicalKey,

        // Common registration / profile field synonyms
        ["fullname"] = "fullName",
        ["name"] = "fullName",
        ["names"] = "fullName",
        ["applicantname"] = "fullName",
        ["membername"] = "fullName",
        ["participantname"] = "fullName",
        ["attendeename"] = "fullName",

        ["firstname"] = "firstName",
        ["givenname"] = "firstName",
        ["forename"] = "firstName",

        ["lastname"] = "lastName",
        ["surname"] = "lastName",
        ["familyname"] = "lastName",

        ["othername"] = "otherNames",
        ["othernames"] = "otherNames",
        ["middlename"] = "otherNames",

        ["phone"] = "phoneNumber",
        ["phoneno"] = "phoneNumber",
        ["phonenumber"] = "phoneNumber",
        ["phonenum"] = "phoneNumber",
        ["mobile"] = "phoneNumber",
        ["mobileno"] = "phoneNumber",
        ["mobilenumber"] = "phoneNumber",
        ["tel"] = "phoneNumber",
        ["telephone"] = "phoneNumber",
        ["telephoneno"] = "phoneNumber",
        ["telephonenumber"] = "phoneNumber",
        ["gsm"] = "phoneNumber",
        ["gsmno"] = "phoneNumber",
        ["contactno"] = "phoneNumber",
        ["contactnumber"] = "phoneNumber",

        ["whatsapp"] = "whatsappNumber",
        ["whatsappno"] = "whatsappNumber",
        ["whatsappnumber"] = "whatsappNumber",

        ["email"] = "email",
        ["emailaddress"] = "email",

        ["gender"] = "gender",
        ["sex"] = "gender",

        ["dob"] = "dateOfBirth",
        ["dateofbirth"] = "dateOfBirth",
        ["birthdate"] = "dateOfBirth",

        ["maritalstatus"] = "maritalStatus",
        ["marriagestatus"] = "maritalStatus",

        ["address"] = "address",
        ["homeaddress"] = "address",
        ["residentialaddress"] = "address",
        ["contactaddress"] = "address",
        ["streetaddress"] = "address",

        ["profession"] = ProfessionCanonicalKey,
        ["occupation"] = ProfessionCanonicalKey,
        ["vocation"] = ProfessionCanonicalKey,
        ["job"] = ProfessionCanonicalKey,
        ["jobtitle"] = ProfessionCanonicalKey,
        ["career"] = ProfessionCanonicalKey,
        ["trade"] = ProfessionCanonicalKey,

        ["regno"] = "registrationNumber",
        ["regnumber"] = "registrationNumber",
        ["registrationno"] = "registrationNumber",
        ["registrationnumber"] = "registrationNumber",
        ["regid"] = "registrationNumber"
    };

    private static readonly HashSet<string> ShorthandPhCodeLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "phcode",
        "ph_code",
        "ph-code",
        "ph code",
        "p.h. code",
        "p.h.code",
        "p.h code"
    };

    public string? FormTitle { get; set; }
    public string? FormType { get; set; }
    public string? PhCode { get; set; }
    public string? Profession { get; set; }
    public string? Summary { get; set; }
    public string Details { get; set; } = string.Empty;
    public string? RawText { get; set; }
    public Dictionary<string, string?> Fields { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, string?> CanonicalFields { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ExtractedFormField> FieldItems { get; set; } = [];
    public string? Model { get; init; }
    public DateTimeOffset ExtractedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    public static string NormalizeLabel(string? rawLabel)
    {
        if (string.IsNullOrWhiteSpace(rawLabel))
        {
            return string.Empty;
        }

        var trimmed = rawLabel.Trim().TrimEnd(':').Trim();
        return MultiWhitespaceRegex().Replace(trimmed, " ");
    }

    public static string NormalizeToken(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var expanded = input.Replace("#", " no ", StringComparison.Ordinal);
        var sb = new StringBuilder(expanded.Length);
        foreach (var ch in expanded)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    public static string ResolveCanonicalKey(string? rawKey, string? label)
    {
        var keyToken = NormalizeToken(rawKey);
        if (!string.IsNullOrEmpty(keyToken) && AliasToCanonicalKey.TryGetValue(keyToken, out var mappedFromKey))
        {
            return mappedFromKey;
        }

        var labelToken = NormalizeToken(label);
        if (!string.IsNullOrEmpty(labelToken) && AliasToCanonicalKey.TryGetValue(labelToken, out var mappedFromLabel))
        {
            return mappedFromLabel;
        }

        var source = !string.IsNullOrWhiteSpace(rawKey) ? rawKey! : (label ?? string.Empty);
        var camel = ToCamelCase(source);
        return string.IsNullOrEmpty(camel) ? labelToken : camel;
    }

    public static string PrettifyLabel(string rawLabel, string? canonicalKey = null)
    {
        var clean = NormalizeLabel(rawLabel);
        if (string.IsNullOrEmpty(clean))
        {
            return string.Empty;
        }

        var key = string.IsNullOrWhiteSpace(canonicalKey)
            ? ResolveCanonicalKey(null, clean)
            : canonicalKey;

        if (key.Equals(PhCodeCanonicalKey, StringComparison.OrdinalIgnoreCase) &&
            ShorthandPhCodeLabels.Contains(clean))
        {
            return "PH Code";
        }

        if (key.Equals(ProfessionCanonicalKey, StringComparison.OrdinalIgnoreCase) &&
            clean.Equals("profession", StringComparison.OrdinalIgnoreCase))
        {
            return "Profession";
        }

        return clean;
    }

    public ExtractedFormField? FindMatchingField(string? labelOrKey)
    {
        var cleanQuery = NormalizeLabel(labelOrKey);
        if (string.IsNullOrWhiteSpace(cleanQuery))
        {
            return null;
        }

        // 1. Exact label match
        var exactLabel = FieldItems.FirstOrDefault(f =>
            f.Label.Equals(cleanQuery, StringComparison.OrdinalIgnoreCase));
        if (exactLabel is not null)
        {
            return exactLabel;
        }

        // 2. Exact key match
        var exactKey = FieldItems.FirstOrDefault(f =>
            !string.IsNullOrWhiteSpace(f.Key) &&
            f.Key.Equals(cleanQuery, StringComparison.OrdinalIgnoreCase));
        if (exactKey is not null)
        {
            return exactKey;
        }

        // 3. Normalized label token match (ignores punctuation/spacing/hyphens)
        var queryToken = NormalizeToken(cleanQuery);
        if (!string.IsNullOrEmpty(queryToken))
        {
            var tokenMatch = FieldItems.FirstOrDefault(f =>
                NormalizeToken(f.Label).Equals(queryToken, StringComparison.Ordinal));
            if (tokenMatch is not null)
            {
                return tokenMatch;
            }
        }

        // 4. Canonical key match (handles aliases like "phcode" <-> "P.H. Code" <-> "Peace House Code")
        var canonicalQuery = ResolveCanonicalKey(cleanQuery, cleanQuery);
        if (!string.IsNullOrEmpty(canonicalQuery))
        {
            return FieldItems.FirstOrDefault(f =>
                ResolveCanonicalKey(f.Key, f.Label).Equals(canonicalQuery, StringComparison.OrdinalIgnoreCase));
        }

        return null;
    }

    public ExtractedFormField UpsertField(string rawLabel, string? value, string? section = null, string? rawKey = null)
    {
        var cleanValue = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var cleanSection = string.IsNullOrWhiteSpace(section) ? null : NormalizeLabel(section);
        var canonicalKey = ResolveCanonicalKey(rawKey, rawLabel);

        var existing = FindMatchingField(rawLabel)
            ?? (!string.IsNullOrWhiteSpace(rawKey) ? FindMatchingField(rawKey) : null);

        if (existing is not null)
        {
            existing.Value = cleanValue;
            if (!string.IsNullOrWhiteSpace(cleanSection))
            {
                existing.Section = cleanSection;
            }
            if (string.IsNullOrWhiteSpace(existing.Key))
            {
                existing.Key = canonicalKey;
            }

            RebuildFieldsDictionary();
            return existing;
        }

        var displayLabel = PrettifyLabel(rawLabel, canonicalKey);
        var created = new ExtractedFormField
        {
            Label = displayLabel,
            Key = canonicalKey,
            Value = cleanValue,
            Section = cleanSection
        };

        FieldItems.Add(created);
        RebuildFieldsDictionary();
        return created;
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
                    var canonical = ResolveCanonicalKey(null, cleanKey);
                    FieldItems.Add(new ExtractedFormField
                    {
                        Label = PrettifyLabel(cleanKey, canonical),
                        Key = canonical,
                        Value = string.IsNullOrWhiteSpace(kvp.Value) ? null : kvp.Value.Trim()
                    });
                }
            }
        }

        var rebuilt = new Dictionary<string, string?>(StringComparer.Ordinal);
        var rebuiltCanonical = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var normalizedItems = new List<ExtractedFormField>(FieldItems.Count);
        var hasPhCodeField = false;
        string? detectedPhCode = null;
        var hasProfessionField = false;
        string? detectedProfession = null;

        foreach (var item in FieldItems)
        {
            var rawLabel = NormalizeLabel(item.Label);
            if (string.IsNullOrWhiteSpace(rawLabel))
            {
                continue;
            }

            var canonicalKey = ResolveCanonicalKey(item.Key, rawLabel);
            var label = PrettifyLabel(rawLabel, canonicalKey);
            var cleanVal = string.IsNullOrWhiteSpace(item.Value) ? null : item.Value.Trim();
            var cleanSection = string.IsNullOrWhiteSpace(item.Section) ? null : NormalizeLabel(item.Section);

            item.Label = label;
            item.Key = canonicalKey;
            item.Value = cleanVal;
            item.Section = cleanSection;
            normalizedItems.Add(item);

            if (canonicalKey.Equals(PhCodeCanonicalKey, StringComparison.OrdinalIgnoreCase))
            {
                hasPhCodeField = true;
                if (detectedPhCode is null && !string.IsNullOrWhiteSpace(cleanVal))
                {
                    detectedPhCode = cleanVal;
                }
            }
            else if (canonicalKey.Equals(ProfessionCanonicalKey, StringComparison.OrdinalIgnoreCase))
            {
                hasProfessionField = true;
                if (detectedProfession is null && !string.IsNullOrWhiteSpace(cleanVal))
                {
                    detectedProfession = cleanVal;
                }
            }

            var dictKey = MakeUniqueKey(rebuilt, label, cleanSection, " - ", " ({0})");
            rebuilt[dictKey] = cleanVal;

            if (!string.IsNullOrWhiteSpace(canonicalKey))
            {
                var canonicalSection = string.IsNullOrWhiteSpace(cleanSection) ? null : ToCamelCase(cleanSection);
                var uniqueCanonicalKey = MakeUniqueKey(rebuiltCanonical, canonicalKey, canonicalSection, "_", "{0}");
                rebuiltCanonical[uniqueCanonicalKey] = cleanVal;
            }
        }

        FieldItems = normalizedItems;
        Fields = rebuilt;
        CanonicalFields = rebuiltCanonical;

        if (hasPhCodeField)
        {
            PhCode = detectedPhCode;
        }
        else
        {
            PhCode = string.IsNullOrWhiteSpace(PhCode) ? null : PhCode.Trim();
            if (!string.IsNullOrWhiteSpace(PhCode) && !CanonicalFields.ContainsKey(PhCodeCanonicalKey))
            {
                CanonicalFields[PhCodeCanonicalKey] = PhCode;
            }
        }

        if (hasProfessionField)
        {
            Profession = detectedProfession;
        }
        else
        {
            Profession = string.IsNullOrWhiteSpace(Profession) ? null : Profession.Trim();
            if (!string.IsNullOrWhiteSpace(Profession) && !CanonicalFields.ContainsKey(ProfessionCanonicalKey))
            {
                CanonicalFields[ProfessionCanonicalKey] = Profession;
            }
        }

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

    private static string MakeUniqueKey(
        IDictionary<string, string?> target,
        string baseKey,
        string? section,
        string sectionSeparator,
        string suffixFormat)
    {
        var candidate = baseKey;
        if (target.ContainsKey(candidate) && !string.IsNullOrWhiteSpace(section))
        {
            candidate = $"{section}{sectionSeparator}{baseKey}";
        }

        if (target.ContainsKey(candidate))
        {
            var suffix = 2;
            while (target.ContainsKey(candidate + string.Format(suffixFormat, suffix)))
            {
                suffix++;
            }
            candidate += string.Format(suffixFormat, suffix);
        }

        return candidate;
    }

    private static string ToCamelCase(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var normalized = input.Replace("#", " No ", StringComparison.Ordinal);
        var words = new List<string>();
        var current = new StringBuilder();

        for (var i = 0; i < normalized.Length; i++)
        {
            var ch = normalized[i];
            if (!char.IsLetterOrDigit(ch))
            {
                if (current.Length > 0)
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
                continue;
            }

            if (current.Length > 0 && char.IsUpper(ch))
            {
                var prev = normalized[i - 1];
                var nextIsLower = i + 1 < normalized.Length && char.IsLower(normalized[i + 1]);
                if (char.IsLower(prev) || char.IsDigit(prev) || (char.IsUpper(prev) && nextIsLower))
                {
                    words.Add(current.ToString());
                    current.Clear();
                }
            }

            current.Append(ch);
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        if (words.Count == 0)
        {
            return string.Empty;
        }

        var result = new StringBuilder();
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i].ToLowerInvariant();
            if (i == 0)
            {
                result.Append(w);
            }
            else
            {
                result.Append(char.ToUpperInvariant(w[0]));
                if (w.Length > 1)
                {
                    result.Append(w[1..]);
                }
            }
        }

        return result.ToString();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();
}
