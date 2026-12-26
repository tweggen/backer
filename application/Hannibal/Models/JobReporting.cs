namespace Hannibal.Models;

/**
 * What server and agents have agreed on about jobs whose agent cannot be heard.
 */
public static class JobReporting
{
    /**
     * After this time without a report, the server fails the job. Its folders are then
     * free, and another agent may get the repetition.
     */
    public static readonly TimeSpan ServerGivesUpAfter = TimeSpan.FromSeconds(120);

    /**
     * After this time without an accepted report, the agent ends the transfer. Together
     * with a last attempt that times out, that is before the server gives up.
     */
    public static readonly TimeSpan AgentGivesUpAfter = TimeSpan.FromSeconds(90);

    public static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(15);
}

/**
 * Tells an agent when the server has not accepted a report for too long. A computer that has been
 * asleep gets some time for its network to come back. The server may have given up on the job by
 * then, but usually nobody else has got it, and it lets the agent go on.
 */
public sealed class SilenceWatch
{
    /**
     * Between two calls, an agent usually waits for one report at most. Only a cloud that does
     * not answer when a login is renewed can take longer, and then looks like sleep.
     */
    private static readonly TimeSpan _sleepsAfter = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan _graceAfterSleep = TimeSpan.FromSeconds(30);

    private DateTime _lastCall = DateTime.MaxValue;
    private DateTime _awakeSince = DateTime.MinValue;

    /** To be called regularly, also while all is well. Otherwise it looks as if the computer slept. */
    public void Tick(DateTime now)
    {
        if (now - _lastCall > _sleepsAfter)
        {
            _awakeSince = now;
        }

        _lastCall = now;
    }

    public bool IsTooLong(DateTime lastAcceptedAt, TimeSpan maxSilence)
        => _lastCall - lastAcceptedAt > maxSilence && _lastCall - _awakeSince > _graceAfterSleep;
}
