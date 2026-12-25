using Hannibal.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Hannibal.Services.Scheduling;

/// <summary>
/// Jobs whose agent stopped reporting, because its computer was switched off or
/// has lost its connection. They count as failed, and the scheduler has to learn
/// about it: it plans the rule's next run only when a job ends.
/// </summary>
internal static class SilentJobs
{
    /// <summary>How long an agent may be silent before its job counts as failed.</summary>
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(120);

    /// <summary>How often the scheduler looks for silent jobs.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);

    /// <param name="jobs">The jobs to look at.</param>
    public static async Task FailAsync(
        IQueryable<Job> jobs,
        DateTime now,
        IHubContext<HannibalHub> hannibalHub,
        ISchedulerEventPublisher schedulerEventPublisher,
        CancellationToken cancellationToken)
    {
        var lastAccepted = now - _timeout;
        var silent = jobs.Where(j => j.State == Job.JobState.Executing && j.LastReported < lastAccepted);

        foreach (var job in await silent
                     .Select(j => new { j.Id, j.UserId, j.FromRuleId })
                     .ToListAsync(cancellationToken))
        {
            // Asks again, the agent may have reported in the meantime.
            var failed = await silent.Where(j => j.Id == job.Id).ExecuteUpdateAsync(
                s => s.SetProperty(j => j.State, Job.JobState.DoneFailure), cancellationToken);
            if (failed == 0)
            {
                continue;
            }

            await hannibalHub.NotifyUserAsync(
                job.UserId, "JobUpdated", job.Id, Job.JobState.DoneFailure.ToString());
            await schedulerEventPublisher.PublishEventAsync(new JobCompletedEvent
            {
                JobId = job.Id,
                RuleId = job.FromRuleId,
                FinalState = Job.JobState.DoneFailure
            });
        }
    }
}
