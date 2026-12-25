using System.Text.RegularExpressions;

namespace Hannibal.Models;

/** The paths of a job lead nowhere on this computer. Trying again does not help. */
public class LocalStorageException(string message) : Exception(message);

/**
 * Rules for a storage of the technology "local": its UriSchema is the name of
 * the rclone remote, its Host the base path on the agent's computer. An empty
 * base path means that the paths of its endpoints start at the root (of the
 * current drive on Windows).
 *
 * The server does not know the system of the agent, so everything here is
 * plain text logic that takes the paths of both.
 */
public static class LocalStorage
{
    public const string Technology = "local";

    /**
     * rclone's configNameRe (fs/fspath). Its \w is ASCII only, the one of .NET
     * is not.
     */
    private static readonly Regex _namePattern = new(
        @"^[0-9A-Za-z_\p{L}\p{N}.+@]+(?:[ -]+[0-9A-Za-z_\p{L}\p{N}.+@-]+)*\z", RegexOptions.Compiled);

    private static readonly Regex _singleLetterPattern = new(@"^[A-Za-z]\z", RegexOptions.Compiled);

    private static readonly Regex _drivePattern = new(@"^[A-Za-z]:([/\\]|\z)", RegexOptions.Compiled);

    // A drive, or a share such as \\server\share.
    private static readonly Regex _windowsBasePathPattern = new(
        @"^([A-Za-z]:([/\\]|\z)|[/\\]{2}[^/\\])", RegexOptions.Compiled);

    private static readonly Regex _linuxBasePathPattern = new(@"^/(?![/\\])", RegexOptions.Compiled);

    public static bool HasBasePath(Storage storage) => storage.Technology == Technology && storage.Host != "";

    /**
     * Whether a valid base path is one of Windows, otherwise it is one of Linux.
     * rclone does not refuse a path of the other system but takes it for another
     * folder: "D:/x" on Linux for one below its working directory, "/srv/x" on
     * Windows for one on the current drive.
     */
    public static bool IsWindowsBasePath(string basePath) => _windowsBasePathPattern.IsMatch(basePath);

    /** What is wrong with the name of a storage, or null. */
    public static string? NameError(string name)
    {
        if (_singleLetterPattern.IsMatch(name))
        {
            return $"The storage name '{name}' must be longer than one letter: on Windows it would be taken for a drive.";
        }

        if (!_namePattern.IsMatch(name))
        {
            return $"The storage name '{name}' may only consist of letters, digits, '_', '.', '+', '@', '-' and spaces," +
                   " and must not start with '-' or a space, or end with a space. A folder belongs in the base path.";
        }

        return null;
    }

    /** What is wrong with a base path, or null. */
    public static string? BasePathError(string basePath)
    {
        if (basePath == "")
        {
            return null;
        }

        if (!IsWindowsBasePath(basePath) && !_linuxBasePathPattern.IsMatch(basePath))
        {
            return $"The base path '{basePath}' must be a complete path, such as D:/Data or /srv/data.";
        }

        // Windows ignores these at the end of a name, rclone does not and would use another folder.
        if (basePath.EndsWith(' ')
            || IsWindowsBasePath(basePath) && _segments(basePath).Any(s => s.EndsWith(' ') || s.EndsWith('.') && s != ".."))
        {
            return $"No folder in the base path '{basePath}' must end with a space or a dot.";
        }

        return _hasParentSegment(basePath) ? $"The base path '{basePath}' must not contain '..'." : null;
    }

    /** What is wrong with the path of an endpoint below a base path, or null. */
    public static string? EndpointPathError(string basePath, string path)
    {
        if (basePath == "")
        {
            return null;
        }

        if (_drivePattern.IsMatch(path.TrimStart('/', '\\')))
        {
            return $"Path '{path}' must not name a drive: it is relative to the base path '{basePath}' of the storage.";
        }

        return _hasParentSegment(path) ? $"Path '{path}' must not contain '..'." : null;
    }

    /**
     * Where rclone finds the path of an endpoint, whatever the technology. Only
     * a local storage has a base path. There must not be a slash in
     * front of a drive letter: rclone then takes "D:" for the name of a folder.
     *
     * The agent is the last to see the paths, and checks them once more: the
     * server neither checks what it imports nor the endpoints that a storage
     * already has when it gets a base path.
     */
    public static string RCloneUri(Storage storage, string path)
    {
        if (!HasBasePath(storage))
        {
            return $"{storage.UriSchema}:/{path}";
        }

        var error = NameError(storage.UriSchema)
                    ?? BasePathError(storage.Host) ?? EndpointPathError(storage.Host, path);
        if (error != null)
        {
            throw new LocalStorageException(error);
        }

        // On Linux a backslash is part of a name.
        var basePath = IsWindowsBasePath(storage.Host) ? storage.Host.Replace('\\', '/') : storage.Host;
        return $"{storage.UriSchema}:{basePath.TrimEnd('/')}/{path.TrimStart('/')}";
    }

    private static bool _hasParentSegment(string path) => _segments(path).Contains("..");

    private static string[] _segments(string path) => path.Split('/', '\\');
}
