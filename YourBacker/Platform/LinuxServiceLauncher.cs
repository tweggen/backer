using System.Diagnostics;

namespace YourBacker.Platform;

/// <summary>
/// Linux implementation: the agent of the Debian package is a systemd service of the user, so
/// this needs no password. The package itself turns it on for nobody, because only one agent
/// per computer can have its port. Whoever launches it here gets it at every login from then on.
/// </summary>
public class LinuxServiceLauncher : IServiceLauncher
{
    private const string UnitName = "backeragent.service";

    // Without the package, for instance when started with dotnet run, there is nothing to launch.
    public bool IsSupported => File.Exists($"/usr/lib/systemd/user/{UnitName}");

    public async Task<bool> TryLaunchAsync()
    {
        // After too many failed starts systemd refuses the next one until this.
        await SystemctlAsync("reset-failed", UnitName);

        return await SystemctlAsync("enable", "--now", UnitName);
    }

    private static async Task<bool> SystemctlAsync(params string[] arguments)
    {
        try
        {
            using var process = Process.Start("systemctl", ["--user", "--quiet", .. arguments]);
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            Debug.WriteLine($"systemctl error: {ex.Message}");
            return false;
        }
    }
}
