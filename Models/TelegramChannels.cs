namespace ServerBot.Models;

public static class TelegramChannels
{
    public const string Ipaja = "ipaja";
    public const string Itele = "itele";

    public static readonly IReadOnlyList<string> All = [Ipaja, Itele];

    public static bool TryNormalize(string? input, out string channel)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            channel = string.Empty;
            return false;
        }

        var trimmed = input.Trim();
        if (trimmed.Equals(Ipaja, StringComparison.OrdinalIgnoreCase))
        {
            channel = Ipaja;
            return true;
        }

        if (trimmed.Equals(Itele, StringComparison.OrdinalIgnoreCase))
        {
            channel = Itele;
            return true;
        }

        channel = string.Empty;
        return false;
    }

    public static bool IsValid(string? input) => TryNormalize(input, out _);
}
