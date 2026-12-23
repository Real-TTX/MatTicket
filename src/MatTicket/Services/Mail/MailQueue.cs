using System.Net;
using MailKit.Net.Smtp;
using MailKit.Security;
using MatTicket.Core.Forms;
using MatTicket.Core.Text;
using MatTicket.Data;
using MatTicket.Data.Entities;
using MatTicket.Logic;
using Microsoft.EntityFrameworkCore;
using MimeKit;

namespace MatTicket.Services.Mail;

/// <summary>
/// The mails of the tickets wait in the table <see cref="OutgoingMail"/>: a page never waits for a mail server, and a mail server that is down
/// (or a restart) never loses a mail. <see cref="Add"/> only puts the row into the context; it is saved together with what the mail is about.
/// </summary>
public static class MailQueue
{
    public static void Add(MtDbContext db, MailKind kind, long ticketId, TicketMessage? message = null)
        => db.OutgoingMail.Add(new OutgoingMail { Kind = kind, TicketId = ticketId, TicketMessage = message });
}

/// <summary>Hands one mail to the mail server of the settings.</summary>
public sealed class SmtpTransport(Configuration.SecretProtector secrets)
{
    public async Task SendAsync(MailSettings mail, string to, string subject, string html, string? replyTo, CancellationToken ct)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(mail.FromName, mail.FromAddress));
        message.To.Add(MailboxAddress.Parse(to));
        if (!string.IsNullOrWhiteSpace(replyTo) && MailboxAddress.TryParse(replyTo, out var answerTo))
        {
            message.ReplyTo.Add(answerTo);
        }

        message.Subject = subject;
        message.Body = new BodyBuilder { HtmlBody = html, TextBody = HtmlSafe.ToText(html) }.ToMessageBody();

        using var client = new SmtpClient { Timeout = 30_000 };
        var security = mail.Security switch
        {
            "ssl" => SecureSocketOptions.SslOnConnect,
            "none" => SecureSocketOptions.None,
            _ => SecureSocketOptions.StartTls,
        };
        await client.ConnectAsync(mail.Host, mail.Port, security, ct);
        if (!string.IsNullOrEmpty(mail.UserName))
        {
            await client.AuthenticateAsync(mail.UserName, secrets.Unprotect(mail.PasswordProtected), ct);
        }

        await client.SendAsync(message, ct);
        try
        {
            await client.DisconnectAsync(true, ct);
        }
        catch (Exception ex) when (ex is IOException or SmtpProtocolException)
        {
            // The mail is accepted already; a server that hangs up without a goodbye must not cause it to be sent again.
        }
    }

    /// <summary>Sends a test mail and says what went wrong (null: sent).</summary>
    public async Task<string?> TestAsync(MailSettings mail, string to)
    {
        if (!mail.IsUsable)
        {
            return "Die Mail-Einstellungen sind nicht vollständig oder ausgeschaltet.";
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            await SendAsync(mail, to, "MatTicket: Testnachricht", "<p>Diese Nachricht kommt von MatTicket. Der Versand funktioniert.</p>", null, timeout.Token);
            return null;
        }
        catch (OperationCanceledException)
        {
            return "Der Mailserver hat nicht rechtzeitig geantwortet.";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}

/// <summary>Sends what waits in <see cref="OutgoingMail"/>, tries again with growing delays and says so on the ticket when a customer cannot be reached.</summary>
public sealed class MailSender(IServiceScopeFactory scopes, SettingStore settings, SmtpTransport transport, TimeProvider clock, ILogger<MailSender> logger) : BackgroundService
{
    private static readonly TimeSpan[] Delays =
    [
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(4), TimeSpan.FromHours(12), TimeSpan.FromHours(24),
    ];

    private sealed record Letter(string Subject, string Html, string? ReplyTo);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                while (await StepAsync(stoppingToken))
                {
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The mail queue could not be read.");
            }
        }
    }

    /// <summary>One mail; false when nothing is due.</summary>
    internal async Task<bool> StepAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MtDbContext>();
        var now = clock.GetUtcNow().UtcDateTime;
        var row = await db.OutgoingMail.Where(m => m.NextAttemptDate <= now).OrderBy(m => m.NextAttemptDate).ThenBy(m => m.Id).FirstOrDefaultAsync(ct);
        if (row is null)
        {
            return false;
        }

        var mail = settings.Get<MailSettings>(SettingStore.Mail);
        var ticket = await db.Ticket.AsNoTracking().Include(t => t.Department).FirstOrDefaultAsync(t => t.Id == row.TicketId, ct);
        if (!mail.IsUsable || ticket is null)
        {
            // Without mail settings nothing is sent, also not later: nobody wants last month's answers when the mail is switched on.
            db.OutgoingMail.Remove(row);
            await db.SaveChangesAsync(ct);
            return true;
        }

        // The links need an address that a person of the team really uses, never one that a stranger's request brought along.
        if (PublicUrl.ForMail(scope.ServiceProvider.GetRequiredService<Configuration.ConfigStore>(), settings) is not { } root)
        {
            return false;
        }

        if (row.Recipient is null)
        {
            // Everybody gets their own mail: one address that is refused does not keep it from the others.
            foreach (var address in (await RecipientsAsync(db, mail, ticket, row.Kind, ct)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                db.OutgoingMail.Add(new OutgoingMail { Kind = row.Kind, TicketId = row.TicketId, TicketMessageId = row.TicketMessageId, Recipient = address, NextAttemptDate = now });
            }

            db.OutgoingMail.Remove(row);
            await db.SaveChangesAsync(ct);
            return true;
        }

        var letter = await WriteAsync(db, row, ticket, root, ct);
        if (letter is null)
        {
            db.OutgoingMail.Remove(row);
            await db.SaveChangesAsync(ct);
            return true;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            await transport.SendAsync(mail, row.Recipient, letter.Subject, letter.Html, letter.ReplyTo, timeout.Token);
            db.OutgoingMail.Remove(row);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("A mail of the ticket {Ticket} could not be sent (attempt {Attempt}): {Error}", ticket.Number, row.Attempts + 1, ex.Message);
            var refused = ex is SmtpCommandException { ErrorCode: SmtpErrorCode.RecipientNotAccepted } command && (int)command.StatusCode >= 500;
            row.LastError = TicketLogic.Limit(ex.Message, 500);
            if (refused || row.Attempts >= Delays.Length)
            {
                db.OutgoingMail.Remove(row);
                if (row.Kind is MailKind.Received or MailKind.Reply)
                {
                    db.TicketMessage.Add(new TicketMessage
                    {
                        TicketId = ticket.Id, Kind = MessageKind.System, AuthorName = "System",
                        Body = HtmlSafe.FromText($"Die E-Mail an {row.Recipient} konnte nicht zugestellt werden: {row.LastError}"),
                    });
                }
            }
            else
            {
                row.NextAttemptDate = now + Delays[row.Attempts];
                row.Attempts++;
            }
        }

        await db.SaveChangesAsync(ct);
        return true;
    }

    private static async Task<List<string>> RecipientsAsync(MtDbContext db, MailSettings mail, Ticket ticket, MailKind kind, CancellationToken ct)
    {
        if (kind is MailKind.Received or MailKind.Reply)
        {
            return FormEngine.IsEmail(ticket.RequesterEmail) ? [ticket.RequesterEmail] : [];
        }

        // Only people of the service, and only addresses mail can go to (a Microsoft account without one has a placeholder).
        var staff = db.User.AsNoTracking().Where(u => u.IsActive && (u.Role == UserRole.Admin || u.Role == UserRole.Agent));
        var to = new List<string>();
        if (kind == MailKind.CustomerWrote && ticket.AssigneeUserId is { } assignee)
        {
            to.AddRange(await staff.Where(u => u.Id == assignee).Select(u => u.Email).ToListAsync(ct));
        }

        if (to.Count == 0 && mail.NotifyAgents)
        {
            if (ticket.TeamId is { } team)
            {
                to.AddRange(await staff.Where(u => u.Teams.Any(m => m.TeamId == team)).Select(u => u.Email).ToListAsync(ct));
            }
            else if (ticket.DepartmentId is { } department)
            {
                to.AddRange(await staff.Where(u => u.Teams.Any(m => m.Team!.DepartmentId == department)).Select(u => u.Email).ToListAsync(ct));
                if (ticket.Department?.Email is { Length: > 0 } departmentMail)
                {
                    to.Add(departmentMail);
                }
            }
        }

        return [.. to.Where(FormEngine.IsEmail)];
    }

    private async Task<Letter?> WriteAsync(MtDbContext db, OutgoingMail row, Ticket ticket, string root, CancellationToken ct)
    {
        var site = settings.Get<SiteSettings>(SettingStore.Site);
        var page = $"{root}/t/{ticket.Token:N}";
        var inside = $"<p><a href=\"{Enc($"{root}/Tickets/Details?id={ticket.Id}")}\">Ticket öffnen</a></p>";
        var subject = $"[{ticket.Number}] {ticket.Subject}";
        switch (row.Kind)
        {
            case MailKind.Received:
                return new Letter(subject,
                    $"<p>Guten Tag{(ticket.RequesterName.Length > 0 ? " " + Enc(ticket.RequesterName) : "")},</p><p>wir haben Ihre Anfrage erhalten und kümmern uns darum. Ihre Ticketnummer ist <strong>{Enc(ticket.Number)}</strong>.</p>" +
                    $"<p>Den Stand sehen und antworten können Sie hier:<br><a href=\"{Enc(page)}\">{Enc(page)}</a></p><p>Ihr {Enc(site.ServiceName)}</p>", ticket.Department?.Email);

            case MailKind.Reply:
                var message = await db.TicketMessage.AsNoTracking().FirstOrDefaultAsync(m => m.Id == row.TicketMessageId, ct);
                if (message is null || !message.IsPublic)
                {
                    return null;
                }

                var signature = message.AuthorUserId is { } author
                    ? await db.User.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == author).Select(u => u.Signature ?? u.DisplayName).FirstOrDefaultAsync(ct)
                    : null;
                return new Letter("Re: " + subject,
                    message.Body + (signature is null ? "" : HtmlSafe.FromText(signature)) +
                    $"<hr><p>Antworten Sie direkt auf der Seite Ihres Tickets:<br><a href=\"{Enc(page)}\">{Enc(page)}</a></p>", ticket.Department?.Email);

            case MailKind.CustomerWrote:
                return new Letter($"Antwort des Kunden zu {ticket.Number}", $"<p>{Enc(ticket.RequesterName.Length > 0 ? ticket.RequesterName : "Der Kunde")} hat auf das Ticket <strong>{Enc(ticket.Subject)}</strong> geantwortet.</p>{inside}", null);

            default:
                return new Letter(row.Kind == MailKind.TeamNew ? $"Neues Ticket {ticket.Number}: {ticket.Subject}" : $"Ticket {ticket.Number} ist jetzt bei euch: {ticket.Subject}",
                    $"<p><strong>{Enc(ticket.Subject)}</strong></p><p>von {Enc(ticket.RequesterName)} {Enc(ticket.RequesterEmail)}</p>{inside}", null);
        }
    }

    private static string Enc(string? text) => WebUtility.HtmlEncode(text ?? "");
}
