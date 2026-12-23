using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MatTicket.Tests.Integration;

/// <summary>A test that needs a PostgreSQL server; shown as skipped (not as passed) when MATTICKET_TEST_DB names none.</summary>
public sealed class DbFactAttribute : FactAttribute
{
    public DbFactAttribute()
    {
        if (AppFactory.Connection is null)
        {
            Skip = "MATTICKET_TEST_DB is not set.";
        }
    }
}

/// <summary>A test that also needs the server of another product; the variable holds its connection string.</summary>
public sealed class ServerFactAttribute : FactAttribute
{
    public ServerFactAttribute(string variable)
    {
        if (AppFactory.Connection is null || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)))
        {
            Skip = $"MATTICKET_TEST_DB or {variable} is not set.";
        }
    }
}

/// <summary>The classes of this collection run one after the other: the settings of the app come from the environment of the process.</summary>
[CollectionDefinition("app", DisableParallelization = true)]
public sealed class AppCollection;

/// <summary>The real app with a database of its own, which is dropped afterwards.</summary>
public sealed class AppFactory : WebApplicationFactory<Program>
{
    private readonly string _database = "matticket_it_" + Guid.NewGuid().ToString("N")[..8];

    public static string? Connection => Environment.GetEnvironmentVariable("MATTICKET_TEST_DB") is { Length: > 0 } c ? c : null;

    /// <summary>The connection string of this app's own database.</summary>
    public string Database => new NpgsqlConnectionStringBuilder(Connection) { Database = _database }.ConnectionString;

    public AppFactory()
    {
        if (Connection is null)
        {
            return;
        }

        var csb = new NpgsqlConnectionStringBuilder(Connection);
        Environment.SetEnvironmentVariable("MATTICKET__Database__Host", csb.Host);
        Environment.SetEnvironmentVariable("MATTICKET__Database__Port", csb.Port.ToString());
        Environment.SetEnvironmentVariable("MATTICKET__Database__Username", csb.Username);
        Environment.SetEnvironmentVariable("MATTICKET__Database__Password", csb.Password);
        Environment.SetEnvironmentVariable("MATTICKET__Database__Database", _database);
        Environment.SetEnvironmentVariable("MATTICKET_DATA", Path.Combine(Path.GetTempPath(), "matticket-it-" + Guid.NewGuid().ToString("N")));
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", "http://127.0.0.1:0");
    }

    /// <summary>The tests send mails step by step; the sender in the background would take them away in between.</summary>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
        => builder.ConfigureServices(services => services.Remove(services.Single(s => s.ImplementationType == typeof(MatTicket.Services.Mail.MailSender))));

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (Connection is null)
        {
            return;
        }

        NpgsqlConnection.ClearAllPools();
        await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Connection) { Database = "postgres" }.ConnectionString);
        await c.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", c);
        await drop.ExecuteNonQueryAsync();
    }
}
