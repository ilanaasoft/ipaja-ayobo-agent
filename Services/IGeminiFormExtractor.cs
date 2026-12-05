using ServerBot.Models;

namespace ServerBot.Services;

public interface IGeminiFormExtractor
{
    bool IsConfigured { get; }

    Task<ExtractedFormData> ExtractFormAsync(
        string imageBase64,
        string mimeType,
        string? caption = null,
        CancellationToken cancellationToken = default);

    Task<ExtractedFormData> ApplyCorrectionsAsync(
        ExtractedFormData currentForm,
        string userInstruction,
        CancellationToken cancellationToken = default);
}
