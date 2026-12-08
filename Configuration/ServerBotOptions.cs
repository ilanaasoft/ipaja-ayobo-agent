using Npgsql;
using ServerBot.Models;

namespace ServerBot.Configuration;

public sealed class TelegramChannelOptions
{
    public string BotToken { get; init; } = string.Empty;
    public string WebhookUrl { get; init; } = string.Empty;
    public string WebhookSecret { get; init; } = string.Empty;
}

public sealed class ServerBotOptions
{
    // Legacy single-bot properties (mapped to the initial 'ipaja' channel for backward compatibility)
    public string TelegramBotToken { get; init; } = string.Empty;
    public string TelegramWebhookUrl { get; init; } = string.Empty;
    public string TelegramWebhookSecret { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, TelegramChannelOptions> Channels { get; init; } =
        new Dictionary<string, TelegramChannelOptions>(StringComparer.OrdinalIgnoreCase);

    public string AdminSecretToken { get; init; } = string.Empty;
    public string GeminiApiKey { get; init; } = string.Empty;
    public string GeminiModel { get; init; } = "gemini-3-flash-preview";
    public int GeminiTimeoutSeconds { get; init; } = 60;

    // PostgreSQL database settings
    public string DbHost { get; init; } = "localhost";
    public int DbPort { get; init; } = 5432;
    public string DbName { get; init; } = string.Empty;
    public string DbUser { get; init; } = "postgres";
    public string DbPassword { get; init; } = string.Empty;
    public string DbSslMode { get; init; } = "Prefer";

    public TelegramChannelOptions GetChannelOptions(string channel)
    {
        if (TelegramChannels.TryNormalize(channel, out var normalized) &&
            Channels.TryGetValue(normalized, out var configured))
        {
            return configured;
        }

        return new TelegramChannelOptions();
    }

    public string? ResolveWebhookEndpointUrl() => ResolveWebhookEndpointUrl(TelegramChannels.Ipaja);

    public string? ResolveWebhookEndpointUrl(string channel)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return null;
        }

        var channelOptions = GetChannelOptions(normalized);
        return ResolveWebhookEndpointUrl(normalized, channelOptions.WebhookUrl);
    }

    public static string? ResolveWebhookEndpointUrl(string channel, string? rawWebhookUrl)
    {
        if (!TelegramChannels.TryNormalize(channel, out var normalized))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(rawWebhookUrl) ||
            rawWebhookUrl.StartsWith("your_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var trimmed = rawWebhookUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        // If only a domain/origin was provided, append our channel-specific webhook route automatically.
        if (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/")
        {
            return $"{trimmed}/bot/webhook/{normalized}";
        }

        return trimmed;
    }

    public string BuildPostgresConnectionString()
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = DbHost,
            Port = DbPort,
            Database = DbName,
            Username = DbUser,
            Password = DbPassword,
            Timeout = 10,
            CommandTimeout = 15
        };

        if (Enum.TryParse<SslMode>(DbSslMode, ignoreCase: true, out var sslMode))
        {
            builder.SslMode = sslMode;
        }

        return builder.ConnectionString;
    }

    public static ServerBotOptions FromEnvironment(IConfiguration? configuration = null)
    {
        var secretFromEnv = GetEnv("ADMIN_SECRET_TOKEN", string.Empty);
        var secretFromAppSettings = configuration?["AdminSecretToken"]?.Trim() ?? string.Empty;

        // Legacy / shared webhook settings
        var legacyToken = FirstNonEmpty(
            GetEnv("TELEGRAM_BOT_TOKEN", string.Empty),
            configuration?["TelegramBotToken"]?.Trim());

        var legacyWebhookUrl = FirstNonEmpty(
            GetEnv("TELEGRAM_WEBHOOK_URL", GetEnv("telegramwebhookurl", string.Empty)),
            configuration?["TelegramWebhookUrl"]?.Trim());

        var legacyWebhookSecret = FirstNonEmpty(
            GetEnv("TELEGRAM_WEBHOOK_SECRET", string.Empty),
            configuration?["TelegramWebhookSecret"]?.Trim());

        // Channel 1: ipaja (the initial channel; falls back to legacy TELEGRAM_* settings)
        var ipajaToken = FirstNonEmpty(
            GetEnv("TELEGRAM_IPAJA_BOT_TOKEN", string.Empty),
            configuration?["Channels:Ipaja:BotToken"]?.Trim(),
            configuration?["TelegramIpajaBotToken"]?.Trim(),
            legacyToken);

        var ipajaWebhookUrl = FirstNonEmpty(
            GetEnv("TELEGRAM_IPAJA_WEBHOOK_URL", string.Empty),
            configuration?["Channels:Ipaja:WebhookUrl"]?.Trim(),
            configuration?["TelegramIpajaWebhookUrl"]?.Trim(),
            legacyWebhookUrl);

        var ipajaWebhookSecret = FirstNonEmpty(
            GetEnv("TELEGRAM_IPAJA_WEBHOOK_SECRET", string.Empty),
            configuration?["Channels:Ipaja:WebhookSecret"]?.Trim(),
            configuration?["TelegramIpajaWebhookSecret"]?.Trim(),
            legacyWebhookSecret);

        // Channel 2: itele
        var iteleToken = FirstNonEmpty(
            GetEnv("TELEGRAM_ITELE_BOT_TOKEN", string.Empty),
            configuration?["Channels:Itele:BotToken"]?.Trim(),
            configuration?["TelegramIteleBotToken"]?.Trim());

        // If TELEGRAM_ITELE_WEBHOOK_URL is not explicitly set, derive from legacy base domain ONLY if it is a bare origin
        var iteleExplicitWebhookUrl = FirstNonEmpty(
            GetEnv("TELEGRAM_ITELE_WEBHOOK_URL", string.Empty),
            configuration?["Channels:Itele:WebhookUrl"]?.Trim(),
            configuration?["TelegramIteleWebhookUrl"]?.Trim());

        var iteleWebhookUrl = !string.IsNullOrWhiteSpace(iteleExplicitWebhookUrl)
            ? iteleExplicitWebhookUrl
            : (IsBareOriginUrl(legacyWebhookUrl) ? legacyWebhookUrl : string.Empty);

        var iteleWebhookSecret = FirstNonEmpty(
            GetEnv("TELEGRAM_ITELE_WEBHOOK_SECRET", string.Empty),
            configuration?["Channels:Itele:WebhookSecret"]?.Trim(),
            configuration?["TelegramIteleWebhookSecret"]?.Trim(),
            legacyWebhookSecret);

        var channels = new Dictionary<string, TelegramChannelOptions>(StringComparer.OrdinalIgnoreCase)
        {
            [TelegramChannels.Ipaja] = new TelegramChannelOptions
            {
                BotToken = ipajaToken,
                WebhookUrl = ipajaWebhookUrl,
                WebhookSecret = ipajaWebhookSecret
            },
            [TelegramChannels.Itele] = new TelegramChannelOptions
            {
                BotToken = iteleToken,
                WebhookUrl = iteleWebhookUrl,
                WebhookSecret = iteleWebhookSecret
            }
        };

        var geminiKeyFromEnv = GetEnv("GEMINI_API_KEY", string.Empty);
        var geminiKeyFromAppSettings = configuration?["GeminiApiKey"]?.Trim() ?? string.Empty;

        var geminiModelFromEnv = GetEnv("GEMINI_MODEL", string.Empty);
        var geminiModelFromAppSettings = configuration?["GeminiModel"]?.Trim() ?? string.Empty;

        return new ServerBotOptions
        {
            TelegramBotToken = ipajaToken,
            TelegramWebhookUrl = ipajaWebhookUrl,
            TelegramWebhookSecret = ipajaWebhookSecret,
            Channels = channels,
            AdminSecretToken = !string.IsNullOrWhiteSpace(secretFromEnv) ? secretFromEnv : secretFromAppSettings,
            GeminiApiKey = !string.IsNullOrWhiteSpace(geminiKeyFromEnv) ? geminiKeyFromEnv : geminiKeyFromAppSettings,
            GeminiModel = !string.IsNullOrWhiteSpace(geminiModelFromEnv)
                ? geminiModelFromEnv
                : (!string.IsNullOrWhiteSpace(geminiModelFromAppSettings) ? geminiModelFromAppSettings : "gemini-3-flash-preview"),
            GeminiTimeoutSeconds = GetEnvInt("GEMINI_TIMEOUT_SECONDS", 60, min: 5, max: 300),
            DbHost = GetEnv("DB_HOST", "localhost"),
            DbPort = GetEnvInt("DB_PORT", 5432, min: 1, max: 65535),
            DbName = GetEnv("DB_NAME", string.Empty),
            DbUser = GetEnv("DB_USER", "postgres"),
            DbPassword = GetEnv("DB_PASSWORD", string.Empty),
            DbSslMode = GetEnv("DB_SSL_MODE", "Prefer")
        };
    }

    private static bool IsBareOriginUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            rawUrl.StartsWith("your_", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var trimmed = rawUrl.Trim().TrimEnd('/');
        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/");
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return string.Empty;
    }

    private static string GetEnv(string key, string defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(key);
        return string.IsNullOrWhiteSpace(value) ? defaultValue : value.Trim();
    }

    private static int GetEnvInt(string key, int defaultValue, int min, int max)
    {
        var raw = Environment.GetEnvironmentVariable(key);
        if (int.TryParse(raw, out var parsed) && parsed >= min && parsed <= max)
        {
            return parsed;
        }
        return defaultValue;
    }
}
