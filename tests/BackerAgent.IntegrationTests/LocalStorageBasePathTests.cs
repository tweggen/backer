using FluentAssertions;
using Hannibal.Models;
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
    [Fact]
    public async Task ABasePathOfWindows_IsUsedThereOnly()
    {
        using var agent = await AgentHostFactory.CreateAsync();
        var endpoint = new Endpoint
        {
            Path = "Documents", Storage = new Storage { Technology = "local", UriSchema = "mypc", Host = "D:/Data" }
        };

        var create = () => agent.Service._createEndpointStateAsync(null!, endpoint, CancellationToken.None);

        if (OperatingSystem.IsWindows())
        {
            (await create()).Uri.Should().Be("mypc:D:/Data/Documents");
        }
        else
        {
            await create.Should().ThrowAsync<ArgumentException>().WithMessage("*not one of this computer*");
        }
    }
}
