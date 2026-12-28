using Hannibal.Services;
using Hannibal.Services.Scheduling;

namespace Hannibal.Models;

/**
 * What the rules of a user do with their folders, for people to look at: which
 * folders are safe to work in, and where each one is copied to.
 *
 * Everything is judged by folder, never by storage. Two storages may back up
 * different folders to each other, or a storage one folder to another of its own.
 */
public sealed class BackupLandscape
{
    /**
     * IsWritten: a rule writes to this folder or to one around it, so changes made
     * here can get lost. WrittenParts: if not, the folders inside it that are written to.
     * A rule that does nothing counts as well: it can be turned on again, and to call a
     * backup safe is worse than to warn of an original.
     */
    public sealed record Folder(Storage Storage, string Path, bool IsWritten, IReadOnlyList<string> WrittenParts);

    public enum Direction
    {
        Right,
        Left,
        Both
    }

    /** IsCircle: what the rules write gets back to where they read it. */
    public sealed record Arrow(Direction Direction, IReadOnlyList<string> RuleNames, bool IsCircle);

    /**
     * A folder and where it is copied to, step by step, in the order of the panel's
     * storages. Arrows[i] is between Folders[i] and Folders[i + 1].
     */
    public sealed record Line(IReadOnlyList<Folder> Folders, IReadOnlyList<Arrow> Arrows);

    /** The lines through the same storages, so that all arrows are between neighbours. */
    public sealed record Panel(IReadOnlyList<Storage> Storages, IReadOnlyList<Line> Lines);

    public sealed record FolderUse(Folder Folder, IReadOnlyList<string> ReadBy, IReadOnlyList<string> WrittenBy);

    /** A storage with all of its folders that rules use. */
    public sealed record StorageUse(Storage Storage, IReadOnlyList<FolderUse> Folders);

    /** All rules that copy one folder to the same other one. */
    private sealed record Connection(string Source, string Destination, IReadOnlyList<Rule> Rules);

    /** Every rule is in exactly one line. */
    public IReadOnlyList<Panel> Panels { get; }

    public IReadOnlyList<StorageUse> Storages { get; }

    private readonly Dictionary<string, Folder> _folders;
    private readonly HashSet<int> _circleRuleIds;

    /** Ordered. Loses those that are in a line already. */
    private readonly List<Connection> _connections;


    /** The rules with their endpoints and the storages of these. */
    public BackupLandscape(IReadOnlyCollection<Rule> rules, IEnumerable<Storage> storages)
    {
        _folders = _foldersOf(rules);

        var dependencies = new RuleDependencies(rules);
        _circleRuleIds = rules
            .Where(r => dependencies.DependsOn(r.Id, r.Id, isWritingOnly: true))
            .Select(r => r.Id).ToHashSet();

        _connections = rules
            .GroupBy(r => (
                Source: HannibalService.EndpointKey(r.SourceEndpoint),
                Destination: HannibalService.EndpointKey(r.DestinationEndpoint)))
            .Select(g => new Connection(g.Key.Source, g.Key.Destination, g.OrderBy(r => r.Id).ToList()))
            .OrderBy(c => _folders[c.Source].Storage.UriSchema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Source, StringComparer.Ordinal)
            .ThenBy(c => _folders[c.Destination].Storage.UriSchema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Destination, StringComparer.Ordinal)
            .ToList();

        Panels = _panelsOf(_takeLines());
        Storages = storages
            .OrderBy(s => s.UriSchema, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Id)
            .Select(s => new StorageUse(s, _usesOf(s, rules)))
            .ToList();
    }


    private static Dictionary<string, Folder> _foldersOf(IReadOnlyCollection<Rule> rules)
    {
        // People write the same folder in several ways, the first one is shown.
        var endpoints = rules.SelectMany(r => new[] { r.SourceEndpoint, r.DestinationEndpoint })
            .DistinctBy(HannibalService.EndpointKey)
            .ToDictionary(HannibalService.EndpointKey);
        var written = rules.Select(r => HannibalService.EndpointKey(r.DestinationEndpoint)).Distinct()
            .Order(StringComparer.Ordinal).ToList();

        // Without folders inside of others, which are written to anyway.
        var outermost = written.Where(w => !written.Any(o => o != w && w.StartsWith(o, StringComparison.Ordinal))).ToList();

        return endpoints.ToDictionary(e => e.Key, e =>
        {
            var isWritten = outermost.Any(w => e.Key.StartsWith(w, StringComparison.Ordinal));
            return new Folder(
                e.Value.Storage, e.Value.Path.Trim(), isWritten,
                isWritten
                    ? []
                    : outermost.Where(w => w.StartsWith(e.Key, StringComparison.Ordinal))
                        .Select(w => endpoints[w].Path.Trim()).ToList());
        });
    }


    private List<Line> _takeLines()
    {
        var destinations = _connections.Select(c => c.Destination).ToHashSet();
        var lines = new List<Line>();

        // First from the originals. What is left after that is in circles or behind them.
        foreach (var start in _connections.Where(c => !destinations.Contains(c.Source))
                     .Concat(_connections.Where(_isInCircle))
                     .Concat(_connections)
                     .Select(c => c.Source).Distinct().ToList())
        {
            _takeLinesFrom(start, lines);
        }

        return lines;
    }


    /** A folder with several destinations starts a line for each, also in the middle of another line. */
    private void _takeLinesFrom(string start, List<Line> lines)
    {
        while (_connections.Any(c => c.Source == start))
        {
            var keys = new List<string> { start };
            var arrows = new List<Arrow>();

            while (_nextFrom(keys[^1]) is { } next)
            {
                _connections.Remove(next);
                var back = _connections.Find(c =>
                    c.Source == next.Destination && c.Destination == next.Source && !_isIdle(c) && !_isIdle(next));
                if (back != null)
                {
                    _connections.Remove(back);
                }

                keys.Add(next.Destination);
                arrows.Add(new Arrow(
                    back == null ? Direction.Right : Direction.Both,
                    next.Rules.Concat(back?.Rules ?? []).Select(_nameOf).ToList(),
                    _isInCircle(next)));
            }

            lines.Add(new Line(keys.Select(k => _folders[k]).ToList(), arrows));
            foreach (var key in keys)
            {
                _takeLinesFrom(key, lines);
            }
        }
    }


    /** A circle first, so that it is in one line. */
    private Connection? _nextFrom(string folder)
        => _connections.Find(c => c.Source == folder && _isInCircle(c)) ?? _connections.Find(c => c.Source == folder);


    private static bool _isIdle(Connection connection) => connection.Rules.All(r => r.Operation == Rule.RuleOperation.Nop);


    private static string _nameOf(Rule rule)
        => rule.Operation == Rule.RuleOperation.Nop ? $"{rule.Name} (Nop, does nothing)" : rule.Name;


    private bool _isInCircle(Connection connection) => connection.Rules.Any(r => _circleRuleIds.Contains(r.Id));


    private static List<Panel> _panelsOf(List<Line> lines)
    {
        var panels = new List<(IReadOnlyList<Storage> Storages, List<Line> Lines)>();
        foreach (var line in lines)
        {
            var reversed = _reversed(line);
            var panel = panels.Find(p => _isThrough(line, p.Storages) || _isThrough(reversed, p.Storages));
            if (panel.Lines == null)
            {
                panels.Add((line.Folders.Select(f => f.Storage).ToList(), [line]));
            }
            else
            {
                panel.Lines.Add(_isThrough(line, panel.Storages) ? line : reversed);
            }
        }

        return panels.Select(p => new Panel(p.Storages, p.Lines)).ToList();
    }


    private static bool _isThrough(Line line, IReadOnlyList<Storage> storages)
        => line.Folders.Select(f => f.Storage.Id).SequenceEqual(storages.Select(s => s.Id));


    private static Line _reversed(Line line) => line with
    {
        Folders = line.Folders.Reverse().ToList(),
        Arrows = line.Arrows.Reverse()
            .Select(a => a with { Direction = a.Direction == Direction.Right ? Direction.Left : a.Direction }).ToList()
    };


    private List<FolderUse> _usesOf(Storage storage, IReadOnlyCollection<Rule> rules)
        => _folders.Where(f => f.Value.Storage.Id == storage.Id)
            .OrderBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => new FolderUse(
                f.Value,
                rules.Where(r => HannibalService.EndpointKey(r.SourceEndpoint) == f.Key).Select(_nameOf).ToList(),
                rules.Where(r => HannibalService.EndpointKey(r.DestinationEndpoint) == f.Key).Select(_nameOf).ToList()))
            .ToList();
}
