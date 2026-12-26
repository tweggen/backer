using Hannibal.Models;

namespace Hannibal.Services.Scheduling;

/// <summary>
/// Which rules write to the folders that others read, from the paths of their endpoints.
/// </summary>
internal sealed class RuleDependencies
{
    private static readonly HashSet<int> _none = new();

    private readonly Dictionary<int, HashSet<int>> _writers = new();
    private readonly Dictionary<int, HashSet<int>> _readers = new();
    private readonly HashSet<int> _idle;

    /// <param name="rules">With their endpoints.</param>
    /// <param name="job">
    /// A job that works on its own folders, although its rule may have got others since.
    /// </param>
    public RuleDependencies(IReadOnlyCollection<Rule> rules, Job? job = null)
    {
        var folders = rules
            .Where(r => r.SourceEndpoint != null && r.DestinationEndpoint != null)
            .Select(r => (r.Id,
                Source: HannibalService.EndpointKey(
                    r.Id == job?.FromRuleId ? job.SourceEndpoint : r.SourceEndpoint),
                Destination: HannibalService.EndpointKey(
                    r.Id == job?.FromRuleId ? job.DestinationEndpoint : r.DestinationEndpoint)))
            .ToList();
        _idle = rules
            .Where(r => (r.Id == job?.FromRuleId ? job.Operation : r.Operation) == Rule.RuleOperation.Nop)
            .Select(r => r.Id).ToHashSet();

        foreach (var rule in rules)
        {
            _writers[rule.Id] = new HashSet<int>();
            _readers[rule.Id] = new HashSet<int>();
        }

        // O(n^2) comparison of all rule pairs - fine for tens/hundreds of rules
        foreach (var reader in folders)
        {
            foreach (var writer in folders)
            {
                if (reader.Id != writer.Id && HannibalService.PathsOverlap(reader.Source, writer.Destination))
                {
                    _writers[reader.Id].Add(writer.Id);
                    _readers[writer.Id].Add(reader.Id);
                }
            }
        }
    }

    public IReadOnlyDictionary<int, HashSet<int>> Writers => _writers;

    /// <summary>The rules that write to what this one reads.</summary>
    public IReadOnlySet<int> WritersOf(int ruleId) => _writers.GetValueOrDefault(ruleId, _none);

    /// <summary>The rules that read what this one writes.</summary>
    public IReadOnlySet<int> ReadersOf(int ruleId) => _readers.GetValueOrDefault(ruleId, _none);

    /// <summary>
    /// Is there a way from one rule to the other, along the rules that write to its source?
    /// If a writer depends on its reader, both are part of a cycle.
    /// </summary>
    /// <param name="isWritingOnly">
    /// Whether a rule that does nothing interrupts the way. No file passes through it.
    /// </param>
    public bool DependsOn(int ruleId, int otherId, bool isWritingOnly = false)
    {
        if (isWritingOnly && (_idle.Contains(ruleId) || _idle.Contains(otherId)))
        {
            return false;
        }

        var seen = new HashSet<int>();
        var toVisit = new Stack<int>();
        toVisit.Push(ruleId);
        while (toVisit.TryPop(out var id))
        {
            foreach (var writer in WritersOf(id))
            {
                if (writer == otherId)
                {
                    return true;
                }

                if (seen.Add(writer) && !(isWritingOnly && _idle.Contains(writer)))
                {
                    toVisit.Push(writer);
                }
            }
        }

        return false;
    }
}
