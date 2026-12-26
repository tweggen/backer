using System.Reflection;

namespace Tools;

/// <summary>
/// What this program was built from.
/// </summary>
/// <param name="Version">The number from Directory.Build.props.</param>
/// <param name="Commit">
/// Null when the build did not know it. Changes that were not committed do not show.
/// </param>
public record VersionInfo(string Version, string? Commit)
{
    public static VersionInfo Current { get; } = _read();


    /// <summary>
    /// .NET writes "version+commit" into a program that was built in a git folder. The
    /// server is built in a container without one. Coolify, which does that, tells the
    /// running container the commit.
    /// </summary>
    private static VersionInfo _read()
    {
        var parts = typeof(VersionInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+');
        var commit = parts.Length > 1 ? parts[1] : Environment.GetEnvironmentVariable("SOURCE_COMMIT");
        return new VersionInfo(parts[0], string.IsNullOrWhiteSpace(commit) ? null : commit);
    }


    public override string ToString() => $"{Version} ({(Commit == null ? "commit unknown" : Commit[..Math.Min(8, Commit.Length)])})";
}
