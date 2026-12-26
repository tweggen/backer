using FluentAssertions;
using Hannibal.Models;
using NSubstitute;
using TestSupport.Agent;
using WorkerRClone.Models;
using WorkerRClone.Services;
using Xunit;
using ServiceState = WorkerRClone.Models.RCloneServiceState.ServiceState;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// A storage gets new tokens, perhaps on another computer, and rclone is restarted with
/// them. Whether the agent runs jobs afterwards is up to the user (BAK-110).
/// </summary>
public class RCloneReauthTests
{
    [Fact]
    public async Task AnAgentThatWasRunning_ContinuesByItself()
    {
        using var factory = await AgentHostFactory.CreateAsync();
        await factory.StartAgentAsync();

        await _giveNewTokensAsync(factory);

        factory.CurrentState.Should().Be(ServiceState.Running);
    }

    [Fact]
    public async Task AnAgentThatWasStopped_StaysStopped_UntilItIsStarted()
    {
        using var factory = await AgentHostFactory.CreateAsync();
        await factory.StartAgentAsync();
        await factory.Service.StopJobsAsync(CancellationToken.None);

        await _giveNewTokensAsync(factory);
        await _giveNewTokensAsync(factory);
        factory.CurrentState.Should().Be(ServiceState.WaitStart);

        await factory.Service.StartJobsAsync(CancellationToken.None);
        factory.CurrentState.Should().Be(ServiceState.Running);

        // From now on it counts as running again.
        await _giveNewTokensAsync(factory);
        factory.CurrentState.Should().Be(ServiceState.Running);
    }

    [Fact]
    public async Task AnAgentWithoutAutostart_WaitsForStart_ThenContinuesByItself()
    {
        using var factory = await AgentHostFactory.CreateAsync(
            new AgentHostOptions { ConfigureRCloneOptions = o => o.Autostart = false });
        _ = factory.Services;
        await factory.WaitForStateAsync(ServiceState.WaitStart);

        await _giveNewTokensAsync(factory);
        factory.CurrentState.Should().Be(ServiceState.WaitStart);

        await factory.Service.StartJobsAsync(CancellationToken.None);
        await _giveNewTokensAsync(factory);
        factory.CurrentState.Should().Be(ServiceState.Running);
    }

    /// <summary>The user presses a button while rclone is being restarted.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARequestDuringTheRestart_IsNotLost(bool isStart)
    {
        using var factory = await AgentHostFactory.CreateAsync();
        await factory.StartAgentAsync();
        if (isStart)
        {
            await factory.Service.StopJobsAsync(CancellationToken.None);
        }

        await _giveNewTokensAsync(factory, async () =>
        {
            factory.CurrentState.Should().Be(ServiceState.RestartingForReauth);
            await (isStart
                ? factory.Service.StartJobsAsync(CancellationToken.None)
                : factory.Service.StopJobsAsync(CancellationToken.None));
        });

        factory.CurrentState.Should().Be(isStart ? ServiceState.Running : ServiceState.WaitStart);
    }

    /// <summary>The last word counts, also while transfers are still being ended.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RequestsWhileItIsStopping_AreNotLost(bool isStartLast)
    {
        using var factory = await AgentHostFactory.CreateAsync();
        await factory.StartAgentAsync();
        var requests = new List<Task>();
        factory.Service.OnStateChanged += state =>
        {
            if (requests.Count > 0 || state.State != ServiceState.WaitStop) return;
            requests.Add(factory.Service.StartJobsAsync(CancellationToken.None));
            if (!isStartLast)
            {
                requests.Add(factory.Service.StopJobsAsync(CancellationToken.None));
            }
        };

        await factory.Service.StopJobsAsync(CancellationToken.None);

        requests.Should().HaveCount(isStartLast ? 1 : 2);
        await Task.WhenAll(requests);
        factory.CurrentState.Should().Be(isStartLast ? ServiceState.Running : ServiceState.WaitStart);
    }

    /// <summary>
    /// "Stop" only takes a note in WaitStart, here between the decision to run and the change.
    /// </summary>
    [Fact]
    public async Task StopJustBeforeItRuns_IsNotLost()
    {
        using var factory = await AgentHostFactory.CreateAsync();
        await factory.StartAgentAsync();
        factory.Service.OnStateChanged += state =>
        {
            if (state.State == ServiceState.Running)
            {
                factory.Service._shouldRun = false;
            }
        };

        await _giveNewTokensAsync(factory);

        factory.CurrentState.Should().Be(ServiceState.WaitStart);
    }

    /// <summary>
    /// What the event StorageReauthenticated leads to, once the agent has decided that it
    /// needs a restart of rclone. That it often does not is BAK-111. Returns when rclone has the new
    /// configuration and the agent is where it wants to be.
    /// </summary>
    private static async Task _giveNewTokensAsync(AgentHostFactory factory, Func<Task>? duringRestart = null)
    {
        var name = "s" + Guid.NewGuid().ToString("N");
        factory.Hannibal.GetStoragesAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (duringRestart != null)
            {
                await duringRestart();
                duringRestart = null;
            }

            return new[] { new Storage { Technology = "local", UriSchema = name, Networks = "" } }.AsEnumerable();
        });

        await factory.Service._stateMachine!.TransitionAsync(ServiceEvent.StorageReauthenticationRequired);

        var config = await File.ReadAllTextAsync(Path.Combine(factory.RCloneConfigDirectory, "backer-rclone.conf"));
        config.Should().Contain($"[{name}]");
    }
}
