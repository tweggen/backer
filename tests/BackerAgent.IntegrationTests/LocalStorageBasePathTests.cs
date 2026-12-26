using FluentAssertions;
using Hannibal.Models;
using NSubstitute;
using TestSupport.Agent;
using Xunit;
using Endpoint = Hannibal.Models.Endpoint;

namespace BackerAgent.IntegrationTests;

/// <summary>
/// BAK-97: a job may reach an agent on another system than the one the base
/// path was written for.
/// </summary>
public class LocalStorageBasePathTests
{
    [Theory]
    [InlineData("D:/Data", true)]
    [InlineData("D:", true)]
    [InlineData("//server/share", true)]
    [InlineData("/srv/data", false)]
    [InlineData("/", false)]
    public async Task ABasePath_IsUsedOnlyOnTheSystemItIsFor(string basePath, bool isForWindows)
    {
        using var agent = await AgentHostFactory.CreateAsync();
        var endpoint = new Endpoint
        {
            Path = "Documents", Storage = new Storage { Technology = "local", UriSchema = "mypc", Host = basePath }
        };

        var create = () => agent.Service._createEndpointStateAsync(null!, endpoint, CancellationToken.None);

        if (OperatingSystem.IsWindows() == isForWindows)
        {
            (await create()).Uri.Should().Be($"mypc:{basePath.TrimEnd('/')}/Documents");
        }
        else
        {
            await create.Should().ThrowAsync<UnusableStorageException>().WithMessage("*not one of this computer*");
        }
    }


    /// <summary>
    /// A job whose paths lead nowhere must not come back at once and forever;
    /// one that failed otherwise, here because rclone is gone, is tried again.
    /// </summary>
    [Theory]
    [InlineData("../other", true)]
    [InlineData("other", false)]
    public async Task AJobWithRefusedPaths_FailsForGood(string path, bool isTerminal)
    {
        using var agent = await AgentHostFactory.CreateAsync();
        var endpoint = new Endpoint
        {
            Path = path, Storage = new Storage
            {
                Technology = "local", UriSchema = "mypc",
                Host = OperatingSystem.IsWindows() ? "C:/srv/data" : "/srv/data"
            }
        };
        agent.Hannibal.AcquireNextJobAsync(
                Arg.Is<AcquireParams>(p => p.Capabilities == "rclone,local-base-path"), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await agent.Stub.DisposeAsync();
                return new Job
                {
                    Id = 97, Operation = Rule.RuleOperation.Copy,
                    SourceEndpoint = endpoint, DestinationEndpoint = endpoint
                };
            }, _ => Task.FromResult<Job>(null!));
        var reported = new TaskCompletionSource<JobStatus>();
        agent.Hannibal.ReportJobAsync(
            Arg.Do<JobStatus>(status => reported.TrySetResult(status)), Arg.Any<CancellationToken>());

        await agent.StartAgentAsync();

        (await reported.Task.WaitAsync(TimeSpan.FromSeconds(30))).Should().Match<JobStatus>(
            s => s.JobId == 97 && s.State == Job.JobState.DoneFailure && s.Terminal == isTerminal);
    }
}
