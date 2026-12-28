using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Tools.Tests;

/// <summary>
/// Where the agent keeps its settings when systemd starts it. The other cases, a developer's
/// "dotnet run" among them, are what they were.
/// </summary>
public sealed class EnvironmentDetectorTests : IDisposable
{
    public void Dispose() => EnvironmentDetector.IsSystemdService = false;

    [Fact]
    public void WithoutSystemd_ItIsADeveloper()
    {
        EnvironmentDetector.IsInteractiveDev().Should().BeTrue();
    }

    [Fact]
    public void StartedBySystemd_ItIsAService_WithItsFilesInTheHomeOfTheUser()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        EnvironmentDetector.IsSystemdService = true;

        EnvironmentDetector.IsInteractiveDev().Should().BeFalse();
        EnvironmentDetector.GetConfigDir("Backer").Should().Be(EnvironmentDetector.GetUserConfigDir("Backer"));
        EnvironmentDetector.GetLogDir("Backer").Should().Be(EnvironmentDetector.GetUserLogDir("Backer"));
    }

    public sealed class Options
    {
        public string? Password { get; set; }
    }

    [Fact]
    public void StartedBySystemd_TheConfigurationIsNotInTheWorkingDirectory()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var root = Directory.CreateTempSubdirectory("backer-config-").FullName;
        var before = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", root);
            EnvironmentDetector.IsSystemdService = true;

            using var helper = new ConfigHelper<Options>(NullLogger<ConfigHelper<Options>>.Instance, b => b);
            helper.Save(new Options { Password = "example" });

            var directory = Path.Combine(root, "Backer");
            File.Exists(Path.Combine(directory, "config.json")).Should().BeTrue();
            File.GetUnixFileMode(directory).Should().Be(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", before);
            Directory.Delete(root, recursive: true);
        }
    }
}
