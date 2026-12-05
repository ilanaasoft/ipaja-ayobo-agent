using DotNetEnv;
using Microsoft.EntityFrameworkCore;
using ServerBot.Configuration;
using ServerBot.Data;
using ServerBot.Services;

// Load environment variables from .env (if present) before building the host.
Env.TraversePath().Load();

var builder = WebApplication.CreateBuilder(args);

var options = ServerBotOptions.FromEnvironment(builder.Configuration);
builder.Services.AddSingleton(options);

builder.Services.AddHttpClient(GeminiFormExtractor.HttpClientName);

builder.Services.AddDbContextFactory<ServerBotDbContext>(dbOptions =>
    dbOptions.UseNpgsql(options.BuildPostgresConnectionString()));

// Registered first so EF Core migrations run before background workers start.
builder.Services.AddSingleton<DatabaseService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DatabaseService>());

builder.Services.AddSingleton<IMessageStore, PostgresMessageStore>();
builder.Services.AddSingleton<IGeminiFormExtractor, GeminiFormExtractor>();

builder.Services.AddSingleton<TelegramListenerService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelegramListenerService>());

builder.Services.AddControllers();

var app = builder.Build();

app.MapControllers();

app.Run();
