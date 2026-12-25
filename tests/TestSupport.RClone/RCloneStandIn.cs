using System.Text.Json;

namespace TestSupport.RClone;

/// <summary>
/// The stub as a program of its own, for tests of how the agent starts rclone
/// and logs in to it. This assembly is also an executable for that reason;
/// point <c>RClonePath</c> at <see cref="ExecutablePath"/>.
///
/// <para>Like rclone 1.69.0, checked by hand: the login comes from the
/// environment unless the command line has one, the address is printed to
/// stderr, and at the log level DEBUG the login as well.</para>
/// </summary>
public static class RCloneStandIn
{
    /// <summary>What a stand-in was started with and where it listens.</summary>
    public sealed record Started(int ProcessId, string Address, string[] Arguments, string? Username, string? Password);

    public static string ExecutablePath { get; } = Path.Combine(
        AppContext.BaseDirectory, "TestSupport.RClone" + (OperatingSystem.IsWindows() ? ".exe" : ""));

    /// <summary>What the last stand-in with its configuration in this directory wrote.</summary>
    public static Started ReadStarted(string configDirectory)
        => JsonSerializer.Deserialize<Started>(File.ReadAllText(Path.Combine(configDirectory, "started.json")))!;

    public static async Task Main(string[] args)
    {
        string? Option(string name)
        {
            var i = Array.FindIndex(args, a => a == "--" + name || a.StartsWith($"--{name}="));
            return i < 0 ? Environment.GetEnvironmentVariable("RCLONE_" + name.ToUpperInvariant().Replace('-', '_'))
                : args[i].Contains('=') ? args[i][(args[i].IndexOf('=') + 1)..]
                : args[i + 1];
        }

        var address = Option("rc-addr") ?? "127.0.0.1:5572";
        var username = Option("rc-user");
        var password = Option("rc-pass");
        await using var stub = await RCloneStub.StartAsync(username ?? "", password ?? "", $"http://{address}");

        await File.WriteAllTextAsync(
            Path.Combine(Path.GetDirectoryName(Option("config"))!, "started.json"),
            JsonSerializer.Serialize(new Started(
                Environment.ProcessId, stub.BaseAddress, args, username, password)));

        if (Option("log-level") == "DEBUG")
        {
            await Console.Error.WriteLineAsync(
                $"DEBUG : Setting --rc-pass \"{password}\" from environment variable RCLONE_RC_PASS=\"{password}\"");
        }

        await Console.Error.WriteLineAsync($"INFO  : Using --user {username} --pass XXXX as authenticated user");
        await Console.Error.WriteLineAsync($"NOTICE: Serving remote control on {stub.BaseAddress}/");

        // The agent stops it. In case that fails, do not stay forever.
        await Task.Delay(TimeSpan.FromMinutes(5));
    }
}
