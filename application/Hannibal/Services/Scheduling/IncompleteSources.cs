using Hannibal.Data;
using Hannibal.Models;
using Microsoft.EntityFrameworkCore;

namespace Hannibal.Services.Scheduling;

/// <summary>
/// Which jobs no agent may work on, because files may be missing in their source. Decided by the
/// folders of the job, since people may have changed its rule or the one that writes there.
/// </summary>
internal sealed class IncompleteSources
{
    private readonly List<Rule> _rules;
    private readonly List<Job> _interruptedJobs;

    private IncompleteSources(List<Rule> rules, List<Job> interruptedJobs)
    {
        _rules = rules;
        _interruptedJobs = interruptedJobs;
    }

    public static async Task<IncompleteSources> LoadAsync(
        HannibalContext context, string userId, CancellationToken cancellationToken)
        => new(
            await RuleChain.RulesOf(context, userId).ToListAsync(cancellationToken),
            // These wait for their repetition, and may write to a folder that their rule has left.
            await RuleChain.WaitingJobsOf(context, userId)
                .Where(j => j.FromRule!.IncompleteSince != null && j.Operation != Rule.RuleOperation.Nop)
                .Include(j => j.DestinationEndpoint)
                .ToListAsync(cancellationToken));

    /// <summary>The rules that have to succeed first. None if the job may run.</summary>
    /// <param name="job">With its endpoints.</param>
    public IReadOnlySet<int> WritersBefore(Job job)
    {
        if (job.Operation != Rule.RuleOperation.Sync)
        {
            return new HashSet<int>();
        }

        var dependencies = new RuleDependencies(_rules, job);
        var source = HannibalService.EndpointKey(job.SourceEndpoint);
        var interrupted = _interruptedJobs
            .Where(j => j.FromRuleId != job.FromRuleId
                        && HannibalService.PathsOverlap(source, HannibalService.EndpointKey(j.DestinationEndpoint))
                        && !dependencies.DependsOn(j.FromRuleId, job.FromRuleId, isWritingOnly: true))
            .Select(j => j.FromRuleId)
            .ToHashSet();
        var writers = RuleChain.IncompleteWriters(job.FromRuleId, job.Operation, _rules, dependencies)
            .Union(_rules.Where(r => interrupted.Contains(r.Id)));

        // What became incomplete later is not what somebody has accepted.
        return writers
            .Where(r => job.IncompleteSourceAcceptedAt == null || r.IncompleteSince > job.IncompleteSourceAcceptedAt)
            .Select(r => r.Id)
            .ToHashSet();
    }
}
