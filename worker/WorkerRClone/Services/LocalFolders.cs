using Hannibal.Models;

namespace WorkerRClone.Services;

/**
 * Looks at the local folders of a job before rclone does. rclone creates a destination
 * that is missing and takes an empty source for one whose files were all deleted.
 */
internal class LocalFolders
{
    // Tests have their own ones.
    internal string _fstab = "/etc/fstab";
    internal string _mountinfo = "/proc/self/mountinfo";

    // A disk may have to spin up. The server waits longer than that for a report.
    internal TimeSpan _timeLimit = TimeSpan.FromSeconds(30);

    /**
     * The last look at each folder. A network drive that does not answer blocks its thread, maybe
     * for days, so there is never a second one for the same folder.
     */
    internal readonly Dictionary<(string, string, bool), Task<string?>> _looks = new();

    /// <summary>Throws if the folder cannot be used now.</summary>
    public async Task CheckAsync(Endpoint endpoint, bool isSource, CancellationToken cancellationToken)
    {
        var storage = endpoint.Storage;
        if (storage.Technology != LocalStorage.Technology)
        {
            return;
        }

        var folder = LocalStorage.RCloneUri(storage, endpoint.Path)[(storage.UriSchema.Length + 1)..];
        var key = (storage.Host, folder, isSource);
        Task<string?>? look;
        lock (_looks)
        {
            if (!_looks.TryGetValue(key, out look) || look.IsCompleted)
            {
                _looks[key] = look = Task.Factory.StartNew(() => _findProblem(storage.Host, folder, isSource),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
        }

        string? problem;
        try
        {
            problem = await look.WaitAsync(_timeLimit, cancellationToken);
        }
        catch (TimeoutException)
        {
            problem = $"it did not answer within {_timeLimit.TotalSeconds:0} seconds";
        }

        if (problem != null)
        {
            throw new FolderNotReadyException(
                $"The {(isSource ? "source" : "destination")} '{folder}' cannot be used: {problem}.");
        }
    }

    private string? _findProblem(string basePath, string folder, bool isSource)
    {
        if (OperatingSystem.IsLinux() && File.Exists(_fstab))
        {
            var resolved = _resolve(folder);
            var missing = _findMissing(resolved, isSource);
            if (missing.Count > 0)
            {
                // An automount only mounts when somebody opens the folder.
                missing.ForEach(_open);
                missing = _findMissing(resolved, isSource);
            }

            if (missing.Count > 0)
            {
                return $"nothing is mounted at {string.Join(", ", missing)}";
            }
        }

        return basePath != "" && !Directory.Exists(basePath)
            ? $"the base path '{basePath}' does not exist"
            : null;
    }

    private List<string> _findMissing(string folder, bool isSource)
        => MountPoints.FindMissing(
            File.ReadAllText(_fstab), File.ReadAllText(_mountinfo), folder, isSource, _resolve);

    private static void _open(string folder)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
            entries.MoveNext();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Whether something is mounted now is what counts.
        }
    }

    /// <summary>Follows all symbolic links, also if they lead to something that does not exist.</summary>
    internal static string _resolve(string path)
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
            // As many as Linux follows.
            if (nLinks < 40 && new FileInfo(next).LinkTarget is { } target)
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
}
