using System.Text.Json;
using MatTicket.Core.Forms;
using MatTicket.Data;
using MatTicket.Data.Entities;
using MatTicket.Logic;
using MatTicket.Services;
using MatTicket.Services.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace MatTicket.Tests.Integration;

/// <summary>The business layer against the real database: what a person does in the app, without the pages.</summary>
[Collection("app")]
public sealed class LogicFlowTests(AppFactory factory) : IClassFixture<AppFactory>
{
    private async Task As(UserRole? role, Func<Biz, Task> work, long? userId = null)
    {
        using var scope = factory.Services.CreateScope();
        var biz = scope.ServiceProvider.GetRequiredService<Biz>();
        using (role is { } r ? biz.User.RunAs(userId, "Test", r) : null)
        {
            await work(biz);
        }
    }

    private static string Unique(string text) => text + Guid.NewGuid().ToString("N")[..8];

    private static async Task<User> UserAsync(Biz biz, UserRole role)
    {
        var user = new User { Email = Unique("u") + "@example.com", DisplayName = "Person", Role = role, IsActive = true };
        biz.Db.User.Add(user);
        await biz.Db.SaveChangesAsync();
        return user;
    }

    private static async Task<(PublicForm Form, FormSession Session)> OpenAsync(Biz biz, string slug)
    {
        var form = (await PortalLogic.LoadAsync(biz, slug, false))!;
        return (form, PortalLogic.Start(form));
    }

    private static Func<string, IReadOnlyList<string>> Post(params (string Key, string Value)[] values)
        => name => [.. values.Where(v => "a_" + v.Key == name).Select(v => v.Value)];

    /// <summary>A form with a question that decides the way, a page behind it, and the ticket step; the category chosen first.</summary>
    private static async Task<TicketForm> FormAsync(Biz biz, Action<TicketForm>? more = null)
    {
        var form = await FormLogic.SaveSettingsAsync(biz, null, new FormLogic.FormSettings("Test", Unique("form-"), null, null, null, null, true, false, false));
        var def = new FormDefinition { Title = "Test", Start = "s1" };
        var first = new FormStep { Id = "s1", Kind = StepKinds.Page, Title = "Eins" };
        first.Blocks.Add(new FormBlock { Id = "b1", Type = BlockTypes.Text, Key = "weg", Label = "Weg", Required = true });
        first.Next.Add(new FormRoute { To = "s2", When = new FormCondition { Field = "weg", Op = "eq", Value = "lang" } });
        first.Next.Add(new FormRoute { To = "t" });
        var second = new FormStep { Id = "s2", Kind = StepKinds.Page, Title = "Zwei" };
        second.Blocks.Add(new FormBlock { Id = "b2", Type = BlockTypes.Text, Key = "geheim", Label = "Zusatz" });
        second.Next.Add(new FormRoute { To = "t" });
        var ticket = new FormStep { Id = "t", Kind = StepKinds.Ticket, Title = "Ende" };
        ticket.Blocks.Add(new FormBlock { Id = "b3", Type = BlockTypes.Email, Key = "email", Label = "E-Mail", Required = true, MapTo = "requester.email" });
        ticket.Blocks.Add(new FormBlock { Id = "b4", Type = BlockTypes.Text, Key = "intern", Label = "Intern", Visibility = Visibilities.Staff });
        def.Steps.AddRange([first, second, ticket]);
        await FormLogic.SaveDraftAsync(biz, form.Id, def);
        more?.Invoke(form);
        await biz.Db.SaveChangesAsync();
        await FormLogic.PublishAsync(biz, form.Id, null);
        return form;
    }

    [DbFact]
    public Task Sending_a_form_twice_gives_one_ticket_and_left_ways_do_not_count() => As(UserRole.Admin, async biz =>
    {
        var slug = (await FormAsync(biz)).Slug;
        using (biz.User.RunAs(null, null, UserRole.Requester))
        {
            var (form, session) = await OpenAsync(biz, slug);
            await PortalLogic.PostAsync(biz, form, session, "next", Post(("weg", "lang")), null);
            Assert.Equal("s2", session.Step);
            await PortalLogic.PostAsync(biz, form, session, "next", Post(("geheim", "verlassen")), null);
            await PortalLogic.PostAsync(biz, form, session, "back", Post(), null);
            await PortalLogic.PostAsync(biz, form, session, "back", Post(), null);
            await PortalLogic.PostAsync(biz, form, session, "next", Post(("weg", "kurz")), null);
            Assert.Equal("t", session.Step);

            var refused = await PortalLogic.PostAsync(biz, form, session, "submit", Post(("email", "kunde@example.com")), null);
            Assert.Null(refused.Ticket);
            var one = await PortalLogic.PostAsync(biz, form, session, "next", Post(("email", "kunde@example.com")), null);
            var two = await PortalLogic.PostAsync(biz, form, session, "next", Post(("email", "kunde@example.com")), null);
            Assert.NotNull(one.Ticket);
            Assert.Equal(one.Ticket!.Id, two.Ticket!.Id);
            Assert.DoesNotContain("verlassen", one.Ticket.AnswersJson + one.Ticket.Description);
            Assert.Equal(1, await biz.Db.OutgoingMail.CountAsync(m => m.TicketId == one.Ticket.Id && m.Kind == MailKind.Received));
        }
    });

    [DbFact]
    public Task Staff_answers_are_kept_but_never_shown_to_the_customer() => As(UserRole.Admin, async biz =>
    {
        var slug = (await FormAsync(biz)).Slug;
        var agent = await UserAsync(biz, UserRole.Agent);
        using (biz.User.RunAs(agent.Id, "Agent", UserRole.Agent))
        {
            var (form, session) = await OpenAsync(biz, slug);
            await PortalLogic.PostAsync(biz, form, session, "next", Post(("weg", "kurz")), null);
            var done = await PortalLogic.PostAsync(biz, form, session, "next", Post(("email", "kunde@example.com"), ("intern", "Zahlt nie")), null);
            Assert.Contains(TicketLogic.Answers(done.Ticket!), a => a is { Key: "intern", Internal: true });
            Assert.DoesNotContain("Zahlt nie", done.Ticket!.Description);
        }
    });

    [DbFact]
    public Task An_agent_sees_only_their_places_and_changes_do_not_overwrite_each_other() => As(UserRole.Admin, async biz =>
    {
        var mine = await OrganizationLogic.SaveDepartmentAsync(biz, null, Unique("Meine"), null, null, null, 0);
        var other = await OrganizationLogic.SaveDepartmentAsync(biz, null, Unique("Andere"), null, null, null, 0);
        var agent = await UserAsync(biz, UserRole.Agent);
        await OrganizationLogic.SaveTeamAsync(biz, null, mine.Id, Unique("Team"), null, [agent.Id], []);
        var seen = await TicketLogic.CreateByAgentAsync(biz, new("A", "", null, null, mine.Id, null, null, null, "", "", null));
        var hidden = await TicketLogic.CreateByAgentAsync(biz, new("B", "", null, null, other.Id, null, null, null, "", "", null));

        // Somebody raised the priority meanwhile; this page only changed the status.
        var was = new TicketLogic.Properties(seen.Status, seen.Priority, null, mine.Id, null, null, null);
        await TicketLogic.SavePropertiesAsync(biz, seen.Id, was with { Priority = TicketPriority.Urgent }, was);
        await TicketLogic.SavePropertiesAsync(biz, seen.Id, was with { Status = TicketStatus.Waiting }, was);
        var now = await biz.Db.Ticket.AsNoTracking().FirstAsync(t => t.Id == seen.Id);
        Assert.Equal((TicketStatus.Waiting, TicketPriority.Urgent), (now.Status, now.Priority));

        await As(UserRole.Agent, async theirs =>
        {
            Assert.True(await TicketLogic.IsVisibleAsync(theirs, seen.Id));
            Assert.False(await TicketLogic.IsVisibleAsync(theirs, hidden.Id));
            Assert.Null(await TicketLogic.GetAsync(theirs, hidden.Id));
        }, agent.Id);
    });

    [DbFact]
    public Task A_sync_reads_updates_and_never_wipes_everything() => As(UserRole.Admin, async biz =>
    {
        var connection = await SyncLogic.SaveConnectionAsync(biz, null, Unique("Quelle"), ConnectionKind.PostgreSql, factory.Database, null);
        var preview = await SyncLogic.PreviewAsync(biz, connection.Id, "SELECT g AS id, 'Firma ' || g AS name FROM generate_series(1, 50) g");
        Assert.Null(preview.Error);
        Assert.NotEmpty(preview.Rows);

        SyncTask Task(string query, bool enabled = true) => new() { Name = Unique("Sync"), DataConnectionId = connection.Id, Target = CrmEntity.Company, Query = query, KeyColumn = "id", DeleteMissing = true, IsEnabled = enabled };
        List<SyncMapping> map = [new("name", "Name")];
        var prefix = Unique("S");
        string Query(int count) => $"SELECT g AS id, '{prefix} ' || g AS name FROM generate_series(1, {count}) g";
        var task = await SyncLogic.SaveTaskAsync(biz, null, Task(Query(5), false), map);
        Assert.Equal(5, (await SyncLogic.RunNowAsync(biz, task.Id)).Created);
        await SyncLogic.SaveTaskAsync(biz, task.Id, Task(Query(3), false), map);
        Assert.Equal(2, (await SyncLogic.RunNowAsync(biz, task.Id)).Deleted);
        await SyncLogic.SaveTaskAsync(biz, task.Id, Task(Query(0), false), map);
        Assert.False((await SyncLogic.RunNowAsync(biz, task.Id)).Ok);
        Assert.Equal(3, await biz.Db.Company.CountAsync(c => c.SyncTaskId == task.Id));
        await SyncLogic.SaveTaskAsync(biz, task.Id, Task(Query(5), false), map);
        Assert.True((await SyncLogic.RunNowAsync(biz, task.Id)).Ok);
        Assert.Equal(5, await biz.Db.Company.IgnoreQueryFilters().CountAsync(c => c.SyncTaskId == task.Id));

        await SyncLogic.SaveTaskAsync(biz, task.Id, Task("SELECT nix FROM gibt_es_nicht", false), map);
        Assert.False((await SyncLogic.RunNowAsync(biz, task.Id)).Ok);
        Assert.Equal(5, (await SyncLogic.RunsAsync(biz, task.Id)).Count);
    });

    [DbFact]
    public Task Guesses_at_the_same_moment_are_counted_one_by_one() => As(UserRole.Admin, async biz =>
    {
        var user = await UserAsync(biz, UserRole.Agent);
        var tries = await Task.WhenAll(Enumerable.Range(0, 12).Select(async _ =>
        {
            using var scope = factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MtDbContext>();
            return await scope.ServiceProvider.GetRequiredService<SignInService>().TakeAttemptAsync(await db.User.FirstAsync(u => u.Id == user.Id));
        }));
        Assert.Equal(5, tries.Count(t => t));
    });

    [DbFact]
    public Task Two_designers_do_not_overwrite_each_other() => As(UserRole.Admin, async biz =>
    {
        var form = await FormAsync(biz);
        var stamp = FormLogic.DraftStamp(form.DraftJson);
        var def = FormDefinition.Parse(form.DraftJson);
        def.Title = "Neu";
        var saved = await FormLogic.SaveDraftAsync(biz, form.Id, def, stamp);
        await Assert.ThrowsAsync<BizException>(() => FormLogic.SaveDraftAsync(biz, form.Id, def, stamp));
        biz.Db.ChangeTracker.Clear();
        await FormLogic.SaveDraftAsync(biz, form.Id, def, saved.Stamp);
    });

    [DbFact]
    public Task The_automatic_answer_goes_out_once_and_without_addresses() => As(UserRole.Admin, async biz =>
    {
        var answer = "";
        var builder = WebApplication.CreateSlimBuilder();

        await using var server = builder.Build();
        server.Urls.Add("http://127.0.0.1:0");
        server.MapPost("/v1/chat/completions", () => Results.Json(new { choices = new[] { new { message = new { content = answer }, finish_reason = "stop" } }, usage = (object?)null }));
        await server.StartAsync();
        var url = server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First() + "/v1";
        var profile = await AiProfileLogic.SaveAsync(biz, null, new("Test", AiProvider.OpenAiCompatible, "custom", url, "m", null, false, null));
        await biz.Db.AiProfile.ExecuteUpdateAsync(s => s.SetProperty(p => p.IsActive, p => p.Id == profile.Id));
        await SettingLogic.SaveAsync(biz, SettingStore.Ai, new AiSettings { Enabled = true }, "Test");
        var ticket = await TicketLogic.CreateByAgentAsync(biz, new("Hilfe", "<p>Bitte</p>", null, null, null, null, null, null, "Erika Muster", "e@example.com", null));

        answer = """{"send": true, "reply": "<p>Siehe https://boese.example</p>", "reason": "x"}""";
        Assert.Contains("Internetadresse", await AiLogic.AutoReplyInternalAsync(biz.Db, biz.Services, ticket.Id));

        // A comma too many and a comment: fine for the reader, and stored as real JSON.
        answer = """{"send": true, "reply": "<p>Bitte neu starten.</p>", /* so */ "reason": "x",}""";
        Assert.Equal("Die Antwort ist gesendet.", await AiLogic.AutoReplyInternalAsync(biz.Db, biz.Services, ticket.Id));
        Assert.Contains("schon beantwortet", await AiLogic.AutoReplyInternalAsync(biz.Db, biz.Services, ticket.Id));
        Assert.Equal(1, await biz.Db.TicketMessage.CountAsync(m => m.TicketId == ticket.Id && m.Kind == MessageKind.Ai));
    });
}
