namespace Helpdesk.Models;

public sealed record EmailJob(
    Guid JobId,
    string To,
    string TicketNumber,
    string Title,
    string Description,
    DateTimeOffset EnqueuedAt
);
