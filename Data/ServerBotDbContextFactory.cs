using DotNetEnv;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using ServerBot.Configuration;

namespace ServerBot.Data;

public sealed class ServerBotDbContextFactory : IDesignTimeDbContextFactory<ServerBotDbContext>
{
    public ServerBotDbContext CreateDbContext(string[] args)
    {
        Env.TraversePath().Load();
        var options = ServerBotOptions.FromEnvironment();

        var optionsBuilder = new DbContextOptionsBuilder<ServerBotDbContext>();
        optionsBuilder.UseNpgsql(options.BuildPostgresConnectionString());

        return new ServerBotDbContext(optionsBuilder.Options);
    }
}
