using System.Threading.Channels;
using MatTicket.Data;
using MatTicket.Data.Entities;
using MatTicket.Logic;
using Microsoft.EntityFrameworkCore;

namespace MatTicket.Services.Ai;

/// <summary>
/// Wakes the worker for a new ticket: a visitor never waits for the AI to sort it. What is to do stands on the ticket (<see cref="Ticket.AiWork"/>),
/// so a restart loses nothing.
/// </summary>
public sealed class AiQueue
{
    private readonly Channel<long> _channel = Channel.CreateUnbounded<long>();

    public ChannelReader<long> Reader => _channel.Reader;

    public void Enqueue(long ticketId) => _channel.Writer.TryWrite(ticketId);
}

public sealed class AiWorker(AiQueue queue, IServiceScopeFactory scopes, TimeProvider clock, ILogger<AiWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await ResumeAsync(stoppingToken);
        await foreach (var ticketId in queue.Reader.ReadAllAsync(stoppingToken))
        {
            await DoAsync(ticketId, AiWork.Triage, stoppingToken);
            await DoAsync(ticketId, AiWork.AutoReply, stoppingToken);
        }
    }

    /// <summary>After a restart: runs that were cut off are marked, and tickets whose work is still open get it now (not after days).</summary>
    private async Task ResumeAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MtDbContext>();
            var now = clock.GetUtcNow().UtcDateTime;
            var started = now.AddMinutes(-1);
            await db.AiRun.Where(r => r.Status == AiRunStatus.Running && r.StartDate < started).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, AiRunStatus.Stuck)
                .SetProperty(r => r.EndDate, now)
                .SetProperty(r => r.Error, "Durch einen Neustart unterbrochen."), ct);
            var since = now.AddDays(-1);
            foreach (var id in await db.Ticket.Where(t => t.AiWork != AiWork.None && t.CreateDate > since).OrderBy(t => t.Id).Select(t => t.Id).ToListAsync(ct))
            {
                queue.Enqueue(id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The open work of the AI could not be read.");
        }
    }

    private async Task DoAsync(long ticketId, AiWork work, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<MtDbContext>();
            var open = await db.Ticket.Where(t => t.Id == ticketId).Select(t => t.AiWork).FirstOrDefaultAsync(ct);
            if (!open.HasFlag(work))
            {
                return;
            }

            try
            {
                if (work == AiWork.Triage)
                {
                    await AiLogic.TriageInternalAsync(db, scope.ServiceProvider, ticketId, null, null, ct);
                }
                else
                {
                    await AiLogic.AutoReplyInternalAsync(db, scope.ServiceProvider, ticketId, ct);
                }
            }
            finally
            {
                // Done, or failed for good: a run says why. Only a shutdown leaves the work open.
                if (!ct.IsCancellationRequested)
                {
                    var rest = open & ~work;
                    await db.Ticket.Where(t => t.Id == ticketId).ExecuteUpdateAsync(s => s.SetProperty(t => t.AiWork, rest), CancellationToken.None);
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The AI could not handle ticket {Ticket}.", ticketId);
        }
        catch (OperationCanceledException)
        {
            // The app stops: the ticket keeps its open work.
        }
    }
}
