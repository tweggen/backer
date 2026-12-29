using Microsoft.Win32;

namespace Tools;

/// <summary>
/// The id that the operating system gives its installation. For Backer only, see
/// <see cref="IComputerIdentifier"/>: neither the server nor the log may get it as it is.
/// </summary>
public class SystemId
{
    /// <returns>
    /// Null if the system has none, for instance because it is a container.
    /// </returns>
    /// <exception cref="Exception">It may have one that cannot be read.</exception>
    public virtual Guid? Read()
    {
        if (OperatingSystem.IsWindows())
        {
            // A 32 bit program would otherwise look in a part of the registry without it.
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            return Parse(key?.GetValue("MachineGuid") as string);
        }

        const string path = "/etc/machine-id";
        return OperatingSystem.IsLinux() && File.Exists(path) ? Parse(File.ReadAllText(path)) : null;
    }


    /// <summary>The file of Linux may also be empty, or say "uninitialized".</summary>
    internal static Guid? Parse(string? text)
        => Guid.TryParse(text?.Trim(), out var id) && id != Guid.Empty ? id : null;
}
