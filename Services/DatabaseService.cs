using Microsoft.EntityFrameworkCore;
using ServerBot.Configuration;
using ServerBot.Data;
using ServerBot.Data.Entities;

namespace ServerBot.Services;

public sealed record DatabaseHealthStatus(bool Connected, string Host, int Port, string Database, string? Error = null);

public sealed class DatabaseService : IHostedService
{
    private readonly IDbContextFactory<ServerBotDbContext> _dbFactory;
    private readonly ServerBotOptions _options;
    private readonly ILogger<DatabaseService> _logger;
    private readonly SemaphoreSlim _migrateLock = new(1, 1);
    private volatile bool _migrated;

    public DatabaseService(
        IDbContextFactory<ServerBotDbContext> dbFactory,
        ServerBotOptions options,
        ILogger<DatabaseService> logger)
    {
        _dbFactory = dbFactory;
        _options = options;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await EnsureMigratedAsync(cancellationToken);
            _logger.LogInformation(
                "Connected to PostgreSQL database '{Database}' at {Host}:{Port} and applied EF Core migrations.",
                _options.DbName,
                _options.DbHost,
                _options.DbPort);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Failed to connect or apply EF Core migrations on '{Database}' at {Host}:{Port}. Will retry when database becomes reachable.",
                _options.DbName,
                _options.DbHost,
                _options.DbPort);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task EnsureMigratedAsync(CancellationToken cancellationToken = default)
    {
        if (_migrated)
        {
            return;
        }

        await _migrateLock.WaitAsync(cancellationToken);
        try
        {
            if (_migrated)
            {
                return;
            }

            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await db.Database.MigrateAsync(cancellationToken);
            _migrated = true;
        }
        finally
        {
            _migrateLock.Release();
        }
    }

    public async Task<DatabaseHealthStatus> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            await db.Database.OpenConnectionAsync(cancellationToken);
            await db.Database.CloseConnectionAsync();
            return new DatabaseHealthStatus(true, _options.DbHost, _options.DbPort, _options.DbName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DatabaseHealthStatus(false, _options.DbHost, _options.DbPort, _options.DbName, ex.Message);
        }
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        await EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var setting = await db.Settings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        return setting?.Value;
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await EnsureMigratedAsync(cancellationToken);
        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);

        var existing = await db.Settings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        if (existing is null)
        {
            db.Settings.Add(new BotSettingEntity
            {
                Key = key,
                Value = value,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            existing.Value = value;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(cancellationToken);
    }
}
