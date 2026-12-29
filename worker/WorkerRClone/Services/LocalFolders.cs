using Hannibal.Models;
using Microsoft.Extensions.Logging;

namespace WorkerRClone.Services;

/**
 * Looks at the local folders of a job before rclone does. rclone creates a destination
 * that is missing and takes an empty source for one whose files were all deleted.
 */
internal class LocalFolders(ILogger logger)
{
    // Tests have their own ones.
    internal string _fstab = "/etc/fstab";
    internal string _mountinfo = "/proc/self/mountinfo";

    // A disk may have to spin up. The server waits longer than that for a report.
    internal TimeSpan _timeLimit = TimeSpan.FromSeconds(30);

    internal Action<string> _open = _openFolder;

    /**
     * The last look at each folder. A network drive that does not answer blocks its thread, maybe
     * for days, so there is never a second one for the same folder.
     *
     * The base path is part of the key, because "/a" with "b/c" and "/a/b" with "c" are the same
     * folder, but not the same question.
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
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Whatever it is, the next look will not go better if it comes at once.
            problem = e.Message;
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
            var missing = _findMissing(folder, isSource);
            if (missing.Count > 0)
            {
                // An automount only mounts when somebody opens the folder.
                missing.ForEach(_open);
                missing = _findMissing(folder, isSource);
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
    {
        string fstab, mountinfo;
        try
        {
            fstab = File.ReadAllText(_fstab);
            mountinfo = File.ReadAllText(_mountinfo);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Some systems keep fstab from everybody but root. That must not end all backups.
            logger.LogWarning("Unable to find out whether the drive of '{folder}' is mounted: {message}",
                folder, e.Message);
            return [];
        }

        return MountPoints.FindMissing(
            fstab, mountinfo, folder, isSource, path => new FileInfo(path).LinkTarget);
    }

    private static void _openFolder(string folder)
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
}
