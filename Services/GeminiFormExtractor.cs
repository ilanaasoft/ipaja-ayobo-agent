using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ServerBot.Configuration;
using ServerBot.Models;

namespace ServerBot.Services;

public sealed class GeminiFormExtractor : IGeminiFormExtractor
{
    public const string HttpClientName = "GeminiApi";

    private const string ExtractionInstruction = """
        Examine the uploaded form image carefully. It may be a printed or handwritten registration form, application form, slip, receipt, ID card, or document.
        Extract ALL details on the form so they can be formatted strictly as "Form Field: Form Value" lines:
        1. formTitle: The main heading or title printed on the form (or null if none).
        2. formType: The category of form/document (e.g., "Registration Form", "Application Form", "Receipt", "ID Card").
        3. fields: Every single visible detail and field on the form in top-to-bottom reading order (including registration/reference numbers, dates, personal details, contact info, selections, etc.):
           - label: Clean field name WITHOUT a trailing colon (e.g. "Full Name", "Phone Number", "Gender", "Date").
           - value: The filled, handwritten, typed, or selected value for that field (single line, no line breaks). For checkboxes/options, use the selected option(s). If left blank on the form, set value to null.
           - section: Optional section heading if the field is grouped under a section.
        4. summary: A brief summary of the form.
        5. rawText: Full transcription of all visible printed and handwritten text.
        """;

    private const string CorrectionInstruction = """
        You are updating an extracted form JSON based on the user's correction or edit message.
        Rules:
        1. Apply all changes, corrections, additions, or removals requested by the user accurately.
        2. Users may reference fields by name (case-insensitive or partial match), by 1-based field number (e.g. "1: John Doe" or "change #2 to ..."), or in natural language.
        3. Keep every other existing field, section, formTitle, formType, and rawText unchanged unless the user explicitly asks to change them.
        4. Update summary so it reflects the corrected form details.
        5. Return the complete updated form JSON matching the schema.
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly object ResponseSchema = new
    {
        type = "OBJECT",
        properties = new
        {
            formTitle = new { type = "STRING", nullable = true },
            formType = new { type = "STRING", nullable = true },
            summary = new { type = "STRING", nullable = true },
            rawText = new { type = "STRING", nullable = true },
            fields = new
            {
                type = "ARRAY",
                items = new
                {
                    type = "OBJECT",
                    properties = new
                    {
                        label = new { type = "STRING" },
                        value = new { type = "STRING", nullable = true },
                        section = new { type = "STRING", nullable = true }
                    },
                    required = new[] { "label" }
                }
            }
        },
        required = new[] { "fields" }
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ServerBotOptions _options;
    private readonly ILogger<GeminiFormExtractor> _logger;

    public GeminiFormExtractor(
        IHttpClientFactory httpClientFactory,
        ServerBotOptions options,
        ILogger<GeminiFormExtractor> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_options.GeminiApiKey) &&
        !_options.GeminiApiKey.StartsWith("your_", StringComparison.OrdinalIgnoreCase);

    public async Task<ExtractedFormData> ExtractFormAsync(
        string imageBase64,
        string mimeType,
        string? caption = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("GEMINI_API_KEY is not configured.");
        }

        if (string.IsNullOrWhiteSpace(imageBase64))
        {
            throw new ArgumentException("Image base64 payload cannot be empty.", nameof(imageBase64));
        }

        var normalizedMimeType = NormalizeMimeType(mimeType);
        var model = ResolveModelName();

        var prompt = string.IsNullOrWhiteSpace(caption)
            ? ExtractionInstruction
            : $"{ExtractionInstruction}\n\nAdditional user caption sent with the image: {caption.Trim()}";

        var parts = new object[]
        {
            new
            {
                inlineData = new
                {
                    mimeType = normalizedMimeType,
                    data = imageBase64
                }
            },
            new
            {
                text = prompt
            }
        };

        return await SendGenerateContentAsync(model, parts, cancellationToken);
    }

    public async Task<ExtractedFormData> ApplyCorrectionsAsync(
        ExtractedFormData currentForm,
        string userInstruction,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
        {
            throw new InvalidOperationException("GEMINI_API_KEY is not configured.");
        }

        if (string.IsNullOrWhiteSpace(userInstruction))
        {
            return currentForm;
        }

        currentForm.RebuildFieldsDictionary();
        var model = ResolveModelName();

        var numberedFields = currentForm.FieldItems
            .Select((f, idx) => new
            {
                number = idx + 1,
                label = f.Label,
                value = f.Value,
                section = f.Section
            })
            .ToList();

        var currentSnapshot = JsonSerializer.Serialize(new
        {
            formTitle = currentForm.FormTitle,
            formType = currentForm.FormType,
            summary = currentForm.Summary,
            rawText = currentForm.RawText,
            fields = numberedFields
        }, JsonOptions);

        var prompt = $"{CorrectionInstruction}\n\nCurrent Form JSON:\n{currentSnapshot}\n\nUser Correction Message:\n{userInstruction.Trim()}";

        var parts = new object[]
        {
            new { text = prompt }
        };

        var updated = await SendGenerateContentAsync(model, parts, cancellationToken);
        if (string.IsNullOrWhiteSpace(updated.RawText) && !string.IsNullOrWhiteSpace(currentForm.RawText))
        {
            updated.RawText = currentForm.RawText;
        }

        return updated;
    }

    private string ResolveModelName()
    {
        var model = string.IsNullOrWhiteSpace(_options.GeminiModel) ? "gemini-3-flash-preview" : _options.GeminiModel.Trim();
        if (model.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
        {
            model = model["models/".Length..];
        }
        if (model.Equals("gemini-3-flash", StringComparison.OrdinalIgnoreCase))
        {
            model = "gemini-3-flash-preview";
        }
        return model;
    }

    private async Task<ExtractedFormData> SendGenerateContentAsync(
        string model,
        object[] parts,
        CancellationToken cancellationToken)
    {
        var requestBody = new
        {
            contents = new[]
            {
                new
                {
                    parts
                }
            },
            generationConfig = new
            {
                temperature = 0.1,
                responseMimeType = "application/json",
                responseSchema = ResponseSchema
            }
        };

        var payloadJson = JsonSerializer.Serialize(requestBody, JsonOptions);
        var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";

        Exception? lastException = null;
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(_options.GeminiTimeoutSeconds));

            try
            {
                var client = _httpClientFactory.CreateClient(HttpClientName);
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(payloadJson, Encoding.UTF8, "application/json")
                };
                request.Headers.Add("x-goog-api-key", _options.GeminiApiKey);

                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token);
                var responseText = await response.Content.ReadAsStringAsync(timeoutCts.Token);

                if (!response.IsSuccessStatusCode)
                {
                    var isTransient = response.StatusCode is HttpStatusCode.TooManyRequests
                        or HttpStatusCode.BadGateway
                        or HttpStatusCode.ServiceUnavailable
                        or HttpStatusCode.GatewayTimeout
                        or HttpStatusCode.InternalServerError;

                    if (isTransient && attempt < 2)
                    {
                        _logger.LogWarning(
                            "Gemini returned transient HTTP {StatusCode} on attempt {Attempt}; retrying shortly...",
                            (int)response.StatusCode,
                            attempt);
                        await Task.Delay(TimeSpan.FromSeconds(1.5), cancellationToken);
                        continue;
                    }

                    throw new HttpRequestException(
                        $"Gemini API returned HTTP {(int)response.StatusCode}: {Truncate(responseText, 500)}");
                }

                return ParseGeminiResponse(responseText, model);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                lastException = new TimeoutException($"Gemini API request timed out after {_options.GeminiTimeoutSeconds}s.");
                if (attempt < 2)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    continue;
                }
            }
            catch (HttpRequestException ex)
            {
                lastException = ex;
                if (attempt < 2 && !ex.Message.Contains("HTTP 4", StringComparison.Ordinal))
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
                    continue;
                }
                throw;
            }
        }

        throw lastException ?? new InvalidOperationException("Gemini request failed.");
    }

    private static ExtractedFormData ParseGeminiResponse(string responseJson, string requestedModel)
    {
        using var doc = JsonDocument.Parse(responseJson);
        var root = doc.RootElement;

        var modelVersion = root.TryGetProperty("modelVersion", out var mvProp) && mvProp.ValueKind == JsonValueKind.String
            ? mvProp.GetString()
            : requestedModel;

        string? structuredText = null;
        if (root.TryGetProperty("candidates", out var candidates) &&
            candidates.ValueKind == JsonValueKind.Array &&
            candidates.GetArrayLength() > 0)
        {
            var firstCandidate = candidates[0];
            if (firstCandidate.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var parts) &&
                parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    var isThought = part.TryGetProperty("thought", out var thoughtProp) &&
                                    thoughtProp.ValueKind == JsonValueKind.True;
                    if (isThought)
                    {
                        continue;
                    }

                    if (part.TryGetProperty("text", out var textProp) &&
                        textProp.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(textProp.GetString()))
                    {
                        structuredText = textProp.GetString();
                    }
                }
            }
        }

        if (string.IsNullOrWhiteSpace(structuredText))
        {
            throw new InvalidOperationException("Gemini response did not contain any extracted JSON text.");
        }

        var raw = JsonSerializer.Deserialize<GeminiStructuredOutput>(structuredText, JsonOptions)
                  ?? throw new InvalidOperationException("Failed to deserialize Gemini extracted form JSON.");

        var fieldItems = new List<ExtractedFormField>();
        if (raw.Fields is not null)
        {
            foreach (var item in raw.Fields)
            {
                var label = ExtractedFormData.NormalizeLabel(item.Label);
                if (string.IsNullOrWhiteSpace(label))
                {
                    continue;
                }

                fieldItems.Add(new ExtractedFormField
                {
                    Label = label,
                    Value = string.IsNullOrWhiteSpace(item.Value) ? null : item.Value.Trim(),
                    Section = string.IsNullOrWhiteSpace(item.Section) ? null : ExtractedFormData.NormalizeLabel(item.Section)
                });
            }
        }

        var formData = new ExtractedFormData
        {
            FormTitle = CleanNullable(raw.FormTitle),
            FormType = CleanNullable(raw.FormType),
            Summary = CleanNullable(raw.Summary),
            RawText = CleanNullable(raw.RawText),
            FieldItems = fieldItems,
            Model = modelVersion,
            ExtractedAtUtc = DateTimeOffset.UtcNow
        };
        formData.RebuildFieldsDictionary();

        return formData;
    }

    private static string NormalizeMimeType(string? mimeType)
    {
        if (string.IsNullOrWhiteSpace(mimeType))
        {
            return "image/jpeg";
        }

        var trimmed = mimeType.Trim().ToLowerInvariant();
        return trimmed switch
        {
            "image/jpg" => "image/jpeg",
            _ when trimmed.StartsWith("image/", StringComparison.Ordinal) => trimmed,
            _ => "image/jpeg"
        };
    }

    private static string? CleanNullable(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "...";

    private sealed class GeminiStructuredOutput
    {
        public string? FormTitle { get; set; }
        public string? FormType { get; set; }
        public string? Summary { get; set; }
        public string? RawText { get; set; }
        public List<GeminiFieldItem>? Fields { get; set; }
    }

    private sealed class GeminiFieldItem
    {
        public string? Label { get; set; }
        public string? Value { get; set; }
        public string? Section { get; set; }
    }
}
