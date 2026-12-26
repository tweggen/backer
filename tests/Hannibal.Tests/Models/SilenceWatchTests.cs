using FluentAssertions;
using Hannibal.Models;
using Xunit;

namespace Hannibal.Tests.Models;

public class SilenceWatchTests
{
    private static readonly TimeSpan _maxSilence = JobReporting.AgentGivesUpAfter;

    private readonly SilenceWatch _watch = new();
    private readonly DateTime _start = new(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void SilenceIsTooLong_AsSoonAsTheTimeIsOver()
    {
        _tick(0, 90);
        _isTooLong(acceptedAt: 0).Should().BeFalse();

        _tick(91, 91);
        _isTooLong(acceptedAt: 0).Should().BeTrue();
        _isTooLong(acceptedAt: 5).Should().BeFalse();
    }

    /// <summary>After waking up it takes a moment until the network is back.</summary>
    [Fact]
    public void AComputerThatWasAsleep_GetsTimeForItsNetwork()
    {
        _tick(0, 20);

        _tick(3600, 3630);
        _isTooLong(acceptedAt: 20).Should().BeFalse("it has only just woken up");

        _tick(3631, 3631);
        _isTooLong(acceptedAt: 20).Should().BeTrue("the network had its time");
    }

    [Fact]
    public void TheEndIsReached_BeforeTheServerGivesUp()
    {
        // A pass every 5 seconds, a report that times out, and up to 5 seconds until rclone has stopped.
        (JobReporting.AgentGivesUpAfter + JobReporting.ReportTimeout + TimeSpan.FromSeconds(10))
            .Should().BeLessThan(JobReporting.ServerGivesUpAfter);
    }

    private bool _isTooLong(int acceptedAt) => _watch.IsTooLong(_start.AddSeconds(acceptedAt), _maxSilence);

    /// <summary>Once a second, both ends included.</summary>
    private void _tick(int from, int to)
    {
        for (var i = from; i <= to; i++)
        {
            _watch.Tick(_start.AddSeconds(i));
        }
    }
}
