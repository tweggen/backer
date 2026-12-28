namespace Tools;

/// <summary>
/// For files with passwords or tokens in them.
/// </summary>
public static class PrivateFile
{
    /// <summary>
    /// Replaces the file in one step. On Linux and macOS only its owner can read it, also when
    /// everybody could read the previous one. On Windows that depends on the folder.
    /// </summary>
    public static void Write(string path, string content)
    {
        var tempPath = path + ".tmp";

        // One that was left over would keep its permissions.
        File.Delete(tempPath);

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var writer = new StreamWriter(tempPath, options))
        {
            writer.Write(content);
        }

        File.Move(tempPath, path, overwrite: true);
    }
}
