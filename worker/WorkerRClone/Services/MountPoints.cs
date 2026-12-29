using System.Text.RegularExpressions;

namespace WorkerRClone.Services;

/**
 * Finds out from the texts of /etc/fstab and /proc/self/mountinfo which drives are
 * missing. The folder of a drive that is not mounted is usually there, and empty.
 */
internal static class MountPoints
{
    private static readonly Regex _escapedPattern = new(@"\\([0-7]{3})", RegexOptions.Compiled);

    /**
     * The mount points of fstab that are not mounted and that a job with this folder needs:
     * those that it is in, and for a source also those below it, as their files are missing.
     *
     * Both sides may contain symbolic links, mountinfo does not.
     */
    /// <param name="readLink">Where a link leads. Null for anything else, also if it does not exist.</param>
    public static List<string> FindMissing(
        string fstab, string mountinfo, string folder, bool isSource, Func<string, string?> readLink)
    {
        var entries = _entries(mountinfo);
        var all = entries.Select(e => e.Point).ToHashSet();
        // "autofs" only waits for somebody who opens the folder. Then a second entry comes.
        var mounted = entries.Where(e => e.Type != "autofs").Select(e => e.Point).ToHashSet();

        folder = _resolve(folder, all, _ => true, readLink)!;
        bool isNeeded(string point) => _isInOrBelow(folder, point) || isSource && _isInOrBelow(point, folder);

        return _inFstab(fstab)
            .Where(point => !mounted.Contains(point))
            .Select(point => _resolve(point, all, isNeeded, readLink))
            .OfType<string>()
            .Where(point => !mounted.Contains(point) && isNeeded(point))
            .Distinct().ToList();
    }

    /**
     * Follows all symbolic links, also if they lead to something that does not exist.
     *
     * Null if the path leads into a mount that we may not enter. Whoever looks into one that
     * does not answer is blocked, so a job must not do that for a drive that it does not need.
     */
    internal static string? _resolve(
        string path, IReadOnlySet<string> mountPoints, Func<string, bool> mayEnter, Func<string, string?> readLink)
    {
        var resolved = "/";
        var segments = new Stack<string>(path.Split('/').Reverse());
        for (int nLinks = 0; segments.TryPop(out var segment);)
        {
            if (segment is "" or ".")
            {
                continue;
            }

            if (segment == "..")
            {
                resolved = Path.GetDirectoryName(resolved) ?? "/";
                continue;
            }

            var next = Path.Combine(resolved, segment);
            if (mountPoints.Contains(next))
            {
                // Never a link, so there is no need to touch it.
                if (!mayEnter(next))
                {
                    return null;
                }

                resolved = next;
            }
            // As many as Linux follows.
            else if (nLinks < 40 && readLink(next) is { } target)
            {
                nLinks++;
                resolved = target.StartsWith('/') ? "/" : resolved;
                foreach (var part in target.Split('/').Reverse())
                {
                    segments.Push(part);
                }
            }
            else
            {
                resolved = next;
            }
        }

        return resolved;
    }

    private static IEnumerable<string> _inFstab(string fstab)
        => fstab.Split('\n')
            .Select(line => line.Split((char[])[' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries))
            // Swap has "none" for a mount point. An empty CD drive is no reason to stop a backup.
            .Where(fields => fields.Length >= 3 && !fields[0].StartsWith('#') && fields[1].StartsWith('/')
                             && !fields[2].Split(',').Contains("iso9660"))
            .Select(fields => _unescape(fields[1]).TrimEnd('/'))
            // The root is always there, although a container or a chroot may have no entry for it.
            .Where(point => point != "");

    private static List<(string Point, string Type)> _entries(string mountinfo)
        => mountinfo.Split('\n')
            .Select(line => line.Split(' '))
            .Where(fields => fields.Length > 6)
            .Select(fields => (_unescape(fields[4]), fields[Array.IndexOf(fields, "-", 6) + 1]))
            .ToList();

    private static bool _isInOrBelow(string path, string folder)
        => path == folder || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    // Such as "\040" for a space.
    private static string _unescape(string field)
        => _escapedPattern.Replace(field, match => ((char)Convert.ToInt32(match.Groups[1].Value, 8)).ToString());
}
