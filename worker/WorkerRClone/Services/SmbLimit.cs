using Hannibal.Models;
using WorkerRClone.Client.Models;

namespace WorkerRClone.Services;

/// <summary>
/// An SMB server starts one process for each connection, and a small NAS does not survive many of
/// them (BAK-144). rclone has no limit for that: its --max-connections only counts an SMB
/// connection while it is being opened. So the agent limits what needs connections.
///
/// A checker needs one while it lists a folder, a transfer needs one to read and up to two to write.
/// Measured with rclone 1.69.0 and 1.76.1.
/// </summary>
public static class SmbLimit
{
    public const int DefaultConnections = 10;

    /// <summary>What one job needs at most, see <see cref="Apply"/>.</summary>
    public const int ConnectionsPerJob = 5;

    public static int ParallelJobs(int? maxConnections)
        => Math.Max(1, (maxConnections ?? DefaultConnections) / ConnectionsPerJob);

    public static bool Concerns(Job job) => _isSmb(job.SourceEndpoint) || _isSmb(job.DestinationEndpoint);

    public static void Apply(Job job, Config config)
    {
        if (!Concerns(job))
        {
            return;
        }

        (config.Checkers, config.Transfers) = (_isSmb(job.SourceEndpoint), _isSmb(job.DestinationEndpoint)) switch
        {
            (true, false) => (2, 3),
            (false, _) => (1, 2),
            (true, true) => (1, 1)
        };

        // Otherwise each large file takes four connections instead of one.
        config.MultiThreadStreams = 1;
    }

    private static bool _isSmb(Endpoint endpoint) => endpoint.Storage.Technology == "smb";
}
