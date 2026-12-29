using Hannibal.Services.Scheduling;

namespace Hannibal.Models;

/**
 * When and why a rule runs next, for people to read.
 */
public class RuleStateDto
{
    public int RuleId { get; set; }

    /**
     * Null if the rule has never run, or was asked to start over.
     */
    public DateTime? ExpiredAfter { get; set; }

    public int? RecentJobId { get; set; }

    public ScheduleReason Reason { get; set; }

    /**
     * Null while a job of the rule waits or runs.
     */
    public DateTime? NextRun { get; set; }

    /**
     * The names of the rules that write to the source of this one and have to finish first.
     */
    public List<string> WaitsFor { get; set; } = new();

    /**
     * A Sync whose source may be incomplete, because the last job of one of these rules
     * did not come to its end. It waits without a time limit.
     */
    public bool IsHeldBack { get; set; }

    /**
     * The names of its storages of which somebody has to choose the computer first.
     */
    public List<string> StoragesWithoutComputer { get; set; } = new();

    /**
     * Source and destination are folders of different computers, so no agent can do it.
     */
    public bool IsBetweenComputers { get; set; }
}
