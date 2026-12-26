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
    /// The caller saves. Returns the ids of the rules to look at again. Rules in a cycle with this
    /// one are not among them: they would keep each other running, or wait for each other.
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
            .Where(id => !dependencies.DependsOn(rule.Id, id, isWritingOnly: true)).ToList();

        if (isComplete)
        {
            // The interrupted job may have copied everything, and this one found nothing to do.
            hasChanged |= rule.IncompleteSince != null;
            rule.IncompleteSince = null;

            if (hasChanged)
            {
                // Their job has not started yet, so it will read what is there by then.
                var waiting = await _waitingJobsOf(context, job.UserId)
                    .Where(j => j.Operation != Rule.RuleOperation.Nop)
                    .Select(j => j.FromRuleId).ToListAsync(cancellationToken);
                foreach (var reader in rules.Where(r => readers.Contains(r.Id) && !waiting.Contains(r.Id)))
                {
                    reader.SourceChangedAt = now;
                }
            }
        }
        else
        {
            rule.IncompleteSince ??= now;

            /*
             * These were created when the folder was still complete, and no agent gets them
             * any more. Without a job, their rule is due at once, and the scheduler holds it back.
             */
            var destination = HannibalService.EndpointKey(job.DestinationEndpoint);
            var waitingSyncs = await _waitingJobsOf(context, job.UserId)
                .Where(j => j.Operation == Rule.RuleOperation.Sync && !j.AcceptsIncompleteSource)
                .Include(j => j.SourceEndpoint)
                .ToListAsync(cancellationToken);
            var withdrawn = waitingSyncs.Where(j =>
                j.FromRuleId != rule.Id
                && HannibalService.PathsOverlap(HannibalService.EndpointKey(j.SourceEndpoint), destination)
                && !dependencies.DependsOn(rule.Id, j.FromRuleId, isWritingOnly: true)).ToList();
            context.Jobs.RemoveRange(withdrawn);

            // Also those that read from somewhere else by now: they need a new job.
            readers = readers.Union(withdrawn.Select(j => j.FromRuleId)).ToList();
        }

        return readers;
    }


    /// <summary>
    /// The rules that may have left this one's source incomplete. A Sync would then delete
    /// at its destination what is only missing.
    /// </summary>
    public static IEnumerable<Rule> IncompleteWriters(
        int ruleId, Rule.RuleOperation operation, IEnumerable<Rule> rules, RuleDependencies dependencies)
        => operation != Rule.RuleOperation.Sync
            ? []
            : rules.Where(writer => writer.IncompleteSince != null
                                    && dependencies.WritersOf(ruleId).Contains(writer.Id)
                                    && !dependencies.DependsOn(writer.Id, ruleId, isWritingOnly: true));


    /// <summary>
    /// May an agent work on this job, as far as its source is concerned? Decided by the folders of
    /// the job, because people may have changed its rule or the one that writes there since.
    /// </summary>
    /// <param name="job">With its endpoints.</param>
    public static async Task<bool> HasUsableSourceAsync(
        HannibalContext context, Job job, CancellationToken cancellationToken)
    {
        if (job.Operation != Rule.RuleOperation.Sync || job.AcceptsIncompleteSource)
        {
            return true;
        }

        var rules = await _rulesOf(context, job.UserId).ToListAsync(cancellationToken);
        var dependencies = new RuleDependencies(rules, job);
        if (IncompleteWriters(job.FromRuleId, job.Operation, rules, dependencies).Any())
        {
            return false;
        }

        // An interrupted job that waits for its repetition, while its rule has got another destination.
        var source = HannibalService.EndpointKey(job.SourceEndpoint);
        var interrupted = await _waitingJobsOf(context, job.UserId)
            .Where(j => j.FromRuleId != job.FromRuleId && j.FromRule!.IncompleteSince != null
                                                       && j.Operation != Rule.RuleOperation.Nop)
            .Include(j => j.DestinationEndpoint)
            .ToListAsync(cancellationToken);
        return !interrupted.Any(j =>
            HannibalService.PathsOverlap(source, HannibalService.EndpointKey(j.DestinationEndpoint))
            && !dependencies.DependsOn(j.FromRuleId, job.FromRuleId, isWritingOnly: true));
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


    private static IQueryable<Job> _waitingJobsOf(HannibalContext context, string userId)
        => context.Jobs.Where(j => j.UserId == userId
                                   && (j.State == Job.JobState.Preparing || j.State == Job.JobState.Ready));


    private static IQueryable<Rule> _rulesOf(HannibalContext context, string userId)
        => context.Rules.Where(r => r.UserId == userId)
            .Include(r => r.SourceEndpoint)
            .Include(r => r.DestinationEndpoint);
}
