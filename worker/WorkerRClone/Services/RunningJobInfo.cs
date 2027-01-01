using Hannibal.Models;

namespace WorkerRClone.Services;

public class RunningJobInfo
{
    public required Job Job { get; init; }
    public required JobSlots.Slot Slot { get; init; }
    public int RCloneJobId { get; set; }

    /**
     * rclone is still listing the source, see RCloneService._hasFileAsync. That it has
     * finished does not mean that the job has.
     */
    public bool IsListing { get; set; }

    public DateTime StartedAt { get; init; } = DateTime.UtcNow;

    /**
     * When we sent the last report that the server has accepted. The server counts from there.
     */
    public DateTime LastAcceptedAt { get; set; } = DateTime.UtcNow;

    /**
     * What there is to report as soon as the server can be reached. rclone is done with the
     * job, and forgets it after a minute.
     */
    public JobStatus? FinalStatus { get; set; }

    public DateTime? LastTransferActivity { get; set; }
    public List<string> Errors { get; } = new();
    public string LastSeenError { get; set; } = "";

    // OAuth2 inactivity monitoring (from MonitoredJob)
    public DateTime LastActivityAt { get; set; } = DateTime.UtcNow;
    public long LastBytesTransferred { get; set; } = 0;
    public bool SourceIsOAuth2 { get; init; }
    public bool DestinationIsOAuth2 { get; init; }
    public bool HasOAuth2Endpoint => SourceIsOAuth2 || DestinationIsOAuth2;
}
