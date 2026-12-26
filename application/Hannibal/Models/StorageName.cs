using System.Text.RegularExpressions;

namespace Hannibal.Models;

/**
 * Rules for the name of a storage (its UriSchema). It becomes the name of the
 * rclone remote, or for git that of the folder in the agent's cache.
 */
public static class StorageName
{
    /**
     * rclone's configNameRe (fs/fspath). Its \w is ASCII only, the one of .NET
     * is not. With backtracking, a name of many '-' takes minutes.
     */
    private static readonly Regex _rclonePattern = new(
        @"^[0-9A-Za-z_\p{L}\p{N}.+@]+(?:[ -]+[0-9A-Za-z_\p{L}\p{N}.+@-]+)*\z", RegexOptions.NonBacktracking);

    private static readonly Regex _gitPattern = new(@"^[a-z0-9][a-z0-9_-]*\z", RegexOptions.Compiled);

    private static readonly Regex _singleLetterPattern = new(@"^[A-Za-z]\z", RegexOptions.Compiled);

    /** What is wrong with the name of a storage of this technology, or null. */
    public static string? Error(string technology, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "The storage name must not be empty.";
        }

        if (technology == "git")
        {
            return _gitPattern.IsMatch(name)
                ? null
                : $"The storage name '{name}' of a git storage may only consist of the letters a to z in lower case," +
                  " digits, '_' and '-', and must start with a letter or a digit.";
        }

        if (_singleLetterPattern.IsMatch(name))
        {
            return $"The storage name '{name}' must be longer than one letter: on Windows it would be taken for a drive.";
        }

        return _rclonePattern.IsMatch(name)
            ? null
            : $"The storage name '{name}' may only consist of letters, digits, '_', '.', '+', '@', '-' and spaces," +
              " and must not start with '-' or a space, or end with a space. It is a name, not a folder.";
    }
}
