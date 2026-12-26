namespace Hannibal.Services.Scheduling;

/// <summary>
/// Represents a rule scheduled for future execution
/// </summary>
public class ScheduledRule
{
    public int RuleId { get; set; }
    public DateTime NextExecuteTime { get; set; }
    public ScheduleReason Reason { get; set; }

    /// <summary>
    /// Since when the rule is due, but gets no job because another one still has to write
    /// to its source. Null if it does not wait. Rules that read what this one writes wait
    /// as well, although it has no job yet.
    /// </summary>
    public DateTime? WaitingSince { get; set; }
}

/// <summary>
/// Why a rule is scheduled for execution
/// </summary>
public enum ScheduleReason
{
    /// <summary>
    /// First time scheduling this rule
    /// </summary>
    InitialSchedule,
    
    /// <summary>
    /// MaxDestinationAge has expired since last successful job
    /// </summary>
    MaxAgeExpired,
    
    /// <summary>
    /// MinRetryTime has elapsed after a failed job
    /// </summary>
    RetryAfterFailure,
    
    /// <summary>
    /// A dependent job has completed
    /// </summary>
    DependencySatisfied,
    
    /// <summary>
    /// Another rule has brought new data to the source since the last job
    /// </summary>
    SourceChanged,

    /// <summary>
    /// Manually triggered by user/admin
    /// </summary>
    ManualTrigger,
    
    /// <summary>
    /// Rule was modified, needs re-evaluation
    /// </summary>
    RuleModified,
    
    /// <summary>
    /// A job is currently in progress (Executing, Preparing, or Ready)
    /// </summary>
    JobInProgress
}
