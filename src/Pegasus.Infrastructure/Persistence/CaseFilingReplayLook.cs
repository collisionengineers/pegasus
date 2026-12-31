using Pegasus.Infrastructure.Custody;

namespace Pegasus.Infrastructure.Persistence;

/// <summary>
/// What the Worker's Case-filing replay remembers between its minute runs:
/// when it next looks at every link (<see cref="WholeLook"/>), and the
/// receipts that look and the looks since have listed, which every look until
/// the next whole one asks for again, so a filing already known to be waiting
/// keeps its retry times. One per process, and used by one run at a time.
/// </summary>
public sealed class CaseFilingReplayLook
{
    private readonly WholeLook schedule = new();
    private readonly Lock gate = new();
    private readonly HashSet<Guid> listed = [];

    /// <summary>Whether the look whose pages are being read is a whole one.</summary>
    private bool whole;

    /// <summary>Whether the page about to be read belongs to a whole look; the first page of a look decides it.</summary>
    internal bool IsWhole(bool firstPage, DateTimeOffset now)
    {
        lock (gate)
        {
            if (firstPage)
            {
                whole = schedule.IsDue(now);
                if (whole)
                {
                    listed.Clear();
                }
            }
            return whole;
        }
    }

    /// <summary>The receipts listed by the last whole look and by the looks since.</summary>
    internal Guid[] Listed()
    {
        lock (gate)
        {
            return [.. listed];
        }
    }

    /// <summary>
    /// A page of a look between two whole looks: its receipts are asked for
    /// again until the next whole look, however old their links have become.
    /// </summary>
    internal void Remember(IEnumerable<Guid> receiptIds)
    {
        lock (gate)
        {
            listed.UnionWith(receiptIds);
        }
    }

    /// <summary>
    /// A page of a whole look. The look stands once its last page has been
    /// read; one that ended before that is made again at the next run.
    /// </summary>
    internal void Read(IEnumerable<Guid> receiptIds, bool lastPage, DateTimeOffset now)
    {
        lock (gate)
        {
            listed.UnionWith(receiptIds);
            if (lastPage)
            {
                schedule.Stand(now);
            }
        }
    }
}
