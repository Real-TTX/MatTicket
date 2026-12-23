namespace MatTicket.Data.Entities;

public enum MailKind
{
    /// <summary>To the customer: the request arrived, here is its number and its page.</summary>
    Received,

    /// <summary>To the customer: an answer (of an agent or of the AI).</summary>
    Reply,

    /// <summary>To the team: a new ticket.</summary>
    TeamNew,

    /// <summary>To the team: a ticket was moved to them.</summary>
    TeamMoved,

    /// <summary>To the person who works on the ticket, else to the team: the customer wrote.</summary>
    CustomerWrote,
}

/// <summary>
/// A mail that still has to go out. It is written together with what it is about, so neither a restart nor a mail server that is down loses it,
/// and it is removed once it is sent. It carries no content: the mail is written from the ticket when it is sent.
/// </summary>
public class OutgoingMail : AuditedEntity
{
    public MailKind Kind { get; set; }

    public long TicketId { get; set; }

    public Ticket? Ticket { get; set; }

    public long? TicketMessageId { get; set; }

    public TicketMessage? TicketMessage { get; set; }

    /// <summary>One address. Empty for a mail to a team that was not yet split up into its people.</summary>
    public string? Recipient { get; set; }

    public int Attempts { get; set; }

    public DateTime NextAttemptDate { get; set; }

    public string? LastError { get; set; }
}
