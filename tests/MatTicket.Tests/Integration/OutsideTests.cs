using MatTicket.Data;
using MatTicket.Data.Entities;
using MatTicket.Logic;
using MatTicket.Services;
using MatTicket.Services.Auth;
using MatTicket.Services.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MatTicket.Tests.Integration;

/// <summary>What touches the world outside: a mail server, the databases of other programs, and a database of an older version.</summary>
[Collection("app")]
public sealed class OutsideTests(AppFactory factory) : IClassFixture<AppFactory>
{
    private async Task AsAdmin(Func<Biz, Task> work)
    {
        using var scope = factory.Services.CreateScope();
        var biz = scope.ServiceProvider.GetRequiredService<Biz>();
        using (biz.User.RunAs(null, "Test", UserRole.Admin))
        {
            await work(biz);
        }
    }

    private static string Unique(string text) => text + Guid.NewGuid().ToString("N")[..8];

    [DbFact]
    public Task Mails_go_out_wait_for_a_broken_server_and_report_unknown_addresses() => AsAdmin(async biz =>
    {
        using var smtp = new SmtpStub();
        await SettingLogic.SaveAsync(biz, SettingStore.Mail, new MailSettings { Enabled = true, Host = "127.0.0.1", Port = smtp.Port, Security = "none", FromAddress = "service@example.com" }, "Test");
        await SettingLogic.SaveAsync(biz, SettingStore.Site, new SiteSettings { PublicUrl = "https://hilfe.example" }, "Test");
        var sender = ActivatorUtilities.CreateInstance<MailSender>(factory.Services);

        async Task<Ticket> TicketAsync(string to)
        {
            var ticket = new Ticket { Number = Unique("T"), Subject = "Drucker – Störung", RequesterName = "Jörg Müller", RequesterEmail = to };
            biz.Db.Ticket.Add(ticket);
            await biz.Db.SaveChangesAsync();
            MailQueue.Add(biz.Db, MailKind.Received, ticket.Id);
            await biz.Db.SaveChangesAsync();
            return ticket;
        }

        async Task DrainAsync()
        {
            while (await sender.StepAsync(CancellationToken.None))
            {
            }

            biz.Db.ChangeTracker.Clear();
        }

        var good = await TicketAsync("joerg@example.com");
        await DrainAsync();
        Assert.True(smtp.Mails.TryDequeue(out var mail));
        Assert.Equal("joerg@example.com", mail.To);
        Assert.Equal($"[{good.Number}] Drucker – Störung", mail.Message.Subject);
        Assert.Contains("Jörg Müller", mail.Message.TextBody);
        Assert.Contains($"https://hilfe.example/t/{good.Token:N}", mail.Message.TextBody);
        Assert.False(await biz.Db.OutgoingMail.AnyAsync(m => m.TicketId == good.Id));

        // The server is out of order: the mail waits and goes out later, once.
        smtp.OutOfOrder = true;
        var late = await TicketAsync("spaeter@example.com");
        await DrainAsync();
        var waiting = await biz.Db.OutgoingMail.AsNoTracking().SingleAsync(m => m.TicketId == late.Id);
        Assert.Equal(1, waiting.Attempts);
        Assert.NotNull(waiting.LastError);
        Assert.Empty(smtp.Mails);
        smtp.OutOfOrder = false;
        await biz.Db.OutgoingMail.Where(m => m.Id == waiting.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.NextAttemptDate, DateTime.UtcNow.AddMinutes(-1)));
        await DrainAsync();
        Assert.Equal("spaeter@example.com", Assert.Single(smtp.Mails).To);

        // An address nobody has is not tried again; the team reads it in the ticket.
        var wrong = await TicketAsync("unknown@example.com");
        await DrainAsync();
        Assert.False(await biz.Db.OutgoingMail.AnyAsync(m => m.TicketId == wrong.Id));
        Assert.Contains("unknown@example.com", (await biz.Db.TicketMessage.SingleAsync(m => m.TicketId == wrong.Id && m.Kind == MessageKind.System)).Body);
    });

    [ServerFact("MATTICKET_TEST_MSSQL")]
    public Task Customers_are_read_from_sql_server() => SyncAsync(ConnectionKind.SqlServer, "MATTICKET_TEST_MSSQL",
        "SELECT [No_] AS nr, [Name] AS name, [Seit] AS seit, [Umsatz] AS umsatz FROM (VALUES (N'K1', N'Müller & Söhne', CAST('2024-02-29' AS datetime2), CAST(12.50 AS decimal(18,2))), (N'K2', N'Zweite 株', NULL, NULL)) AS Customer([No_], [Name], [Seit], [Umsatz])",
        "Zweite 株");

    [ServerFact("MATTICKET_TEST_MYSQL")]
    public Task Customers_are_read_from_mysql() => SyncAsync(ConnectionKind.MySql, "MATTICKET_TEST_MYSQL",
        "SELECT 'K1' AS nr, 'Müller & Söhne' AS name, CAST('2024-02-29' AS DATETIME) AS seit, CAST(12.50 AS DECIMAL(18,2)) AS umsatz UNION ALL SELECT 'K2', 'Zweite 株', NULL, NULL",
        "Zweite 株");

    private Task SyncAsync(ConnectionKind kind, string variable, string query, string second) => AsAdmin(async biz =>
    {
        var connection = await SyncLogic.SaveConnectionAsync(biz, null, Unique("Quelle"), kind, Environment.GetEnvironmentVariable(variable)!, null);
        await SyncLogic.TestConnectionAsync(biz, connection.Id);
        biz.Db.ChangeTracker.Clear();
        var tested = await biz.Db.DataConnection.AsNoTracking().FirstAsync(c => c.Id == connection.Id);
        Assert.True(tested.LastTestOk, tested.LastTestMessage);

        var preview = await SyncLogic.PreviewAsync(biz, connection.Id, query);
        Assert.Null(preview.Error);
        Assert.Equal(2, preview.Rows.Count);

        var task = await SyncLogic.SaveTaskAsync(biz, null,
            new SyncTask { Name = Unique("Sync"), DataConnectionId = connection.Id, Target = CrmEntity.Company, Query = query, KeyColumn = "nr" }, [new("name", "Name")]);
        var run = await SyncLogic.RunNowAsync(biz, task.Id);
        Assert.True(run.Ok, run.Message);
        Assert.Equal(2, run.Created);
        var again = await SyncLogic.RunNowAsync(biz, task.Id);
        Assert.Equal((0, 0), (again.Created, again.Deleted));
        Assert.Equal(["Müller & Söhne", second], await biz.Db.Company.Where(c => c.SyncTaskId == task.Id).OrderBy(c => c.Id).Select(c => c.Name).ToListAsync());
    });

    [DbFact]
    public async Task A_database_of_the_previous_version_is_brought_up_with_its_tickets()
    {
        var csb = new NpgsqlConnectionStringBuilder(factory.Database) { Pooling = false };
        csb.Database = Unique("matticket_it_old");
        var options = new DbContextOptionsBuilder<MtDbContext>().UseNpgsql(csb.ConnectionString).Options;
        var user = factory.Services.GetRequiredService<ICurrentUser>();
        await using var db = new MtDbContext(options, user, TimeProvider.System);
        try
        {
            Assert.False(db.Database.HasPendingModelChanges());

            // The tables as the last release left them, with two tickets in them.
            await db.Database.MigrateAsync();
            for (var i = 1; i <= 2; i++)
            {
                var ticket = new Ticket { Number = "T26-0000" + i, Subject = "Alt " + i, RequesterEmail = "alt@example.com" };
                ticket.Messages.Add(new TicketMessage { Kind = MessageKind.Reply, Body = "<p>Antwort</p>", AuthorName = "Test" });
                db.Ticket.Add(ticket);
            }

            await db.SaveChangesAsync();
            await db.GetService<IMigrator>().MigrateAsync("20261023165540_PortalAccess");
            Assert.NotEmpty(await db.Database.GetPendingMigrationsAsync());
            db.ChangeTracker.Clear();

            await db.Database.MigrateAsync();
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            var tickets = await db.Ticket.Include(t => t.Messages).OrderBy(t => t.Id).ToListAsync();
            Assert.Equal(["Alt 1", "Alt 2"], tickets.Select(t => t.Subject));
            Assert.All(tickets, t => Assert.Equal((AiWork.None, null, 1), (t.AiWork, t.SubmissionKey, t.Messages.Count)));
            MailQueue.Add(db, MailKind.Received, tickets[0].Id);
            await db.SaveChangesAsync();
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
