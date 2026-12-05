using Npgsql;

namespace ServerBot.Configuration;

public sealed class ServerBotOptions
{
    public string TelegramBotToken { get; init; } = string.Empty;
    public string TelegramWebhookUrl { get; init; } = string.Empty;
    public string TelegramWebhookSecret { get; init; } = string.Empty;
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

    public string? ResolveWebhookEndpointUrl()
    {
        if (string.IsNullOrWhiteSpace(TelegramWebhookUrl) ||
            TelegramWebhookUrl.StartsWith("your_", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var trimmed = TelegramWebhookUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return null;
        }

        // If only a domain/origin was provided, append our webhook route automatically.
        if (string.IsNullOrEmpty(uri.AbsolutePath) || uri.AbsolutePath == "/")
        {
            return $"{trimmed}/bot/webhook";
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

        var webhookFromEnv = GetEnv("TELEGRAM_WEBHOOK_URL", GetEnv("telegramwebhookurl", string.Empty));
        var webhookFromAppSettings = configuration?["TelegramWebhookUrl"]?.Trim() ?? string.Empty;

        var webhookSecretFromEnv = GetEnv("TELEGRAM_WEBHOOK_SECRET", string.Empty);
        var webhookSecretFromAppSettings = configuration?["TelegramWebhookSecret"]?.Trim() ?? string.Empty;

        var geminiKeyFromEnv = GetEnv("GEMINI_API_KEY", string.Empty);
        var geminiKeyFromAppSettings = configuration?["GeminiApiKey"]?.Trim() ?? string.Empty;

        var geminiModelFromEnv = GetEnv("GEMINI_MODEL", string.Empty);
        var geminiModelFromAppSettings = configuration?["GeminiModel"]?.Trim() ?? string.Empty;

        return new ServerBotOptions
        {
            TelegramBotToken = GetEnv("TELEGRAM_BOT_TOKEN", string.Empty),
            TelegramWebhookUrl = !string.IsNullOrWhiteSpace(webhookFromEnv) ? webhookFromEnv : webhookFromAppSettings,
            TelegramWebhookSecret = !string.IsNullOrWhiteSpace(webhookSecretFromEnv) ? webhookSecretFromEnv : webhookSecretFromAppSettings,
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
