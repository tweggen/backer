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
     */
    /// <param name="folder">Without symbolic links, like the mount points of mountinfo.</param>
    /// <param name="resolve">Follows the symbolic links of a mount point in fstab.</param>
    public static List<string> FindMissing(
        string fstab, string mountinfo, string folder, bool isSource, Func<string, string> resolve)
    {
        var mounted = _mounted(mountinfo);
        return _inFstab(fstab)
            // Those that are mounted are not touched: one that does not answer would block us.
            .Where(point => !mounted.Contains(point))
            .Select(resolve)
            .Where(point => !mounted.Contains(point)
                            && (_isInOrBelow(folder, point) || isSource && _isInOrBelow(point, folder)))
            .Distinct().ToList();
    }

    private static IEnumerable<string> _inFstab(string fstab)
        => fstab.Split('\n')
            .Select(line => line.Split((char[])[' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries))
            // Swap has "none" for a mount point. An empty CD drive is no reason to stop a backup.
            .Where(fields => fields.Length >= 3 && !fields[0].StartsWith('#') && fields[1].StartsWith('/')
                             && !fields[2].Split(',').Contains("iso9660"))
            .Select(fields => _unescape(fields[1]))
            .Select(point => point == "/" ? point : point.TrimEnd('/'));

    private static HashSet<string> _mounted(string mountinfo)
        => mountinfo.Split('\n')
            .Select(line => line.Split(' '))
            // "autofs" only waits for somebody who opens the folder. Then a second entry comes.
            .Where(fields => fields.Length > 6 && fields[Array.IndexOf(fields, "-", 6) + 1] != "autofs")
            .Select(fields => _unescape(fields[4]))
            .ToHashSet();

    private static bool _isInOrBelow(string path, string folder)
        => path == folder || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    // Such as "\040" for a space.
    private static string _unescape(string field)
        => _escapedPattern.Replace(field, match => ((char)Convert.ToInt32(match.Groups[1].Value, 8)).ToString());
}
