using Hannibal.Data;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;

namespace Hannibal.Services.Scheduling;

/// <summary>
/// What the end of one rule's job means for the rules that read what it has written
/// (plan-rule-chains.md, step 3). Callers hold <see cref="LockAsync"/>.
/// </summary>
internal static class RuleChain
{
    /// <summary>
    /// Whoever decides on the folders in use, or changes them, needs this lock: one
    /// after the other for each user, until the transaction ends.
    /// </summary>
    public static Task LockAsync(HannibalContext context, string userId, CancellationToken cancellationToken)
        => context.Database.ExecuteSqlAsync(
            $"SELECT pg_advisory_xact_lock(hashtext({userId}))", cancellationToken);


    /// <summary>
    /// Records that a job has ended, on its rule and on those that read from its destination.
    /// The caller saves. Returns the ids of these readers. Rules in a cycle with this one are
    /// not among them: they would keep each other running, or wait for each other.
    /// </summary>
    /// <param name="isComplete">Whether the job came to its end, with or without errors.</param>
    public static async Task<List<int>> RecordEndAsync(
        HannibalContext context, Job job, bool isComplete, bool hasChanged, DateTime now,
        CancellationToken cancellationToken)
    {
        if (job.Operation == Rule.RuleOperation.Nop)
        {
            // It has written nothing, and has not completed what an earlier job left behind.
            return new List<int>();
        }

        var rules = await _rulesOf(context, job.UserId).ToListAsync(cancellationToken);
        var dependencies = new RuleDependencies(rules, job);
        var rule = rules.Single(r => r.Id == job.FromRuleId);
        var readers = dependencies.ReadersOf(rule.Id)
            .Where(id => !dependencies.DependsOn(rule.Id, id)).ToList();

        // Their job has not started yet, so it will read what is there by then.
        var waitingJobs = context.Jobs
            .Where(j => (j.State == Job.JobState.Preparing || j.State == Job.JobState.Ready)
                        && readers.Contains(j.FromRuleId));

        if (isComplete)
        {
            // The interrupted job may have copied everything, and this one found nothing to do.
            hasChanged |= rule.IncompleteSince != null;
            rule.IncompleteSince = null;

            if (hasChanged)
            {
                var waiting = await waitingJobs.Select(j => j.FromRuleId).ToListAsync(cancellationToken);
                foreach (var reader in rules.Where(r => readers.Contains(r.Id) && !waiting.Contains(r.Id)))
                {
                    reader.SourceChangedAt = now;
                }
            }
        }
        else if (rule.IncompleteSince == null)
        {
            rule.IncompleteSince = now;

            /*
             * These were created when the folder was still complete. Without a job, their
             * rule is due at once, and the scheduler holds it back. If the folder was
             * incomplete before, somebody has asked for the job, so it stays.
             */
            await waitingJobs.Where(j => j.Operation == Rule.RuleOperation.Sync)
                .ExecuteDeleteAsync(cancellationToken);
        }

        return readers;
    }


    /// <summary>
    /// The rules that may have left this one's source incomplete. A Sync would then delete
    /// at its destination what is only missing.
    /// </summary>
    public static IEnumerable<Rule> IncompleteWriters(
        Rule rule, IEnumerable<Rule> rules, RuleDependencies dependencies)
        => rule.Operation != Rule.RuleOperation.Sync
            ? []
            : rules.Where(writer => writer.IncompleteSince != null
                                    && dependencies.WritersOf(rule.Id).Contains(writer.Id)
                                    && !dependencies.DependsOn(writer.Id, rule.Id));


    /// <summary>
    /// Has the source of this job become incomplete since the job was created? Only possible
    /// if its agent was silent, because otherwise nobody writes there.
    /// </summary>
    public static async Task<bool> HasLostSourceAsync(
        HannibalContext context, Job job, CancellationToken cancellationToken)
    {
        if (job.Operation != Rule.RuleOperation.Sync)
        {
            return false;
        }

        var rules = await _rulesOf(context, job.UserId).ToListAsync(cancellationToken);
        return IncompleteWriters(rules.Single(r => r.Id == job.FromRuleId), rules, new RuleDependencies(rules))
            .Any(writer => writer.IncompleteSince > job.StartFrom);
    }


    /// <summary>
    /// Which of the rules that write to this one's source still have a job, or have failed?
    /// The rule waits for them, for the sake of the order.
    /// </summary>
    public static async Task<List<int>> FindActiveWritersAsync(
        HannibalContext context, int ruleId, RuleDependencies dependencies, DateTime now,
        CancellationToken cancellationToken)
    {
        var writers = dependencies.WritersOf(ruleId).ToArray();

        /*
         * A failed job may be waiting for its next attempt, and an agent may have taken up
         * a silent one again. EndBy, because a job may wait for a computer that is switched
         * off for weeks, or fail again and again.
         */
        var active = await context.Jobs
            .Where(j => writers.Contains(j.FromRuleId) && j.EndBy > now
                        && (j.State == Job.JobState.Preparing || j.State == Job.JobState.Ready
                                                              || j.State == Job.JobState.Executing))
            .Select(j => j.FromRuleId)
            .Distinct()
            .ToListAsync(cancellationToken);

        /*
         * A failed run may have left the folder incomplete, or the one before it. A silent
         * agent's job has failed as well, but still has an owner. That one does not count:
         * its computer may be switched off for weeks. Neither do rules in a cycle with this
         * one: if both have failed, none of them would try again.
         */
        var writersOutsideCycle = writers.Where(id => !dependencies.DependsOn(id, ruleId)).ToArray();
        active.AddRange(await context.RuleStates
            .Where(rs => writersOutsideCycle.Contains(rs.RuleId) && rs.RecentJob.EndBy > now
                         && rs.RecentJob.State == Job.JobState.DoneFailure && rs.RecentJob.Owner == "")
            .Select(rs => rs.RuleId)
            .ToListAsync(cancellationToken));

        return active;
    }


    private static IQueryable<Rule> _rulesOf(HannibalContext context, string userId)
        => context.Rules.Where(r => r.UserId == userId)
            .Include(r => r.SourceEndpoint)
            .Include(r => r.DestinationEndpoint);
}
