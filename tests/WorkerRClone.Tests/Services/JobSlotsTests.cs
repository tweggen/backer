using FluentAssertions;
using WorkerRClone.Services;
using Xunit;

namespace WorkerRClone.Tests.Services;

public class JobSlotsTests
{
    private readonly JobSlots _slots = new() { _smbTimeToClose = TimeSpan.Zero };

    [Fact]
    public void JobsWithoutSmb_RunUpToTheirOwnLimit()
    {
        for (var i = 0; i < JobSlots.MaxJobs; i++)
        {
            _take("local", "onedrive").Should().NotBeNull();
        }

        _slots.TryTake(null).Should().BeNull();
    }


    [Fact]
    public async Task JobsWithSmb_LeaveNoRoomForMore_UntilOneHasEnded()
    {
        var first = _take("local", "smb");
        _take("smb", "local").Should().NotBeNull();
        _slots.TryTake(null).Should().BeNull("the next job may have one as well");
        _slots.ShallAskAgain(null).Should().BeFalse();

        first!.Dispose();
        first.Dispose();

        await _untilAsync(() => _slots.ShallAskAgain(null));
        _take("local", "smb").Should().NotBeNull();
        _slots.TryTake(null).Should().BeNull("one has ended, not two");
    }


    [Fact]
    public async Task TheConnectionsOfAnEndedJob_StillCount_UntilTheyAreClosed()
    {
        _slots._smbTimeToClose = TimeSpan.FromSeconds(1);
        var slot = _take("local", "smb");
        _take("local", "smb");

        slot!.Dispose();

        _slots.TryTake(null).Should().BeNull();
        await _untilAsync(() => _slots.ShallAskAgain(null));
    }


    /// <summary>Each event of the server brings one job only.</summary>
    [Fact]
    public void AfterARefusal_TheAgentAsksUntilThereIsNoJobLeft()
    {
        var first = _slots.TryTake(null);
        var second = _slots.TryTake(null);
        _slots.TryTake(null).Should().BeNull("nobody knows yet which jobs the first two get");
        first!.Use(SmbLimitTests._job("local", "local"));
        second!.Dispose();

        _slots.ShallAskAgain(null).Should().BeTrue();
        _take("local", "local");
        _slots.ShallAskAgain(null).Should().BeTrue("there was a job, so there may be another");

        _slots.TryTake(null)!.Dispose();
        _slots.ShallAskAgain(null).Should().BeFalse("there was none");
    }


    [Fact]
    public void WithoutARefusal_NobodyAsksAgain()
    {
        _take("local", "smb");
        _slots.ShallAskAgain(null).Should().BeFalse();
    }


    private JobSlots.Slot? _take(string from, string to)
    {
        var slot = _slots.TryTake(null);
        slot?.Use(SmbLimitTests._job(from, to));
        return slot;
    }


    private static async Task _untilAsync(Func<bool> condition)
    {
        for (var end = DateTime.UtcNow.AddSeconds(10); !condition(); await Task.Delay(10))
        {
            DateTime.UtcNow.Should().BeBefore(end);
        }
    }
}
