using System.Text.Json;
using FluentAssertions;
using Hannibal.Models;
using Microsoft.Extensions.Logging.Abstractions;
using WorkerRClone.Client.Models;
using WorkerRClone.Services;
using WorkerRClone.Services.Providers.Local;
using Xunit;

namespace WorkerRClone.Tests.Services;

/// <summary>Too many SMB connections take a small NAS down (BAK-144).</summary>
public class SmbLimitTests
{
    [Theory]
    [InlineData("local", "smb")]
    [InlineData("onedrive", "smb")]
    [InlineData("smb", "local")]
    [InlineData("smb", "dropbox")]
    [InlineData("smb", "smb")]
    public void AJobWithSmb_StaysWithinItsShare(string from, string to)
    {
        var config = new Config();

        SmbLimit.Apply(_job(from, to), config);

        // See SmbLimit for what needs how many.
        var connections = (from == "smb" ? config.Checkers + config.Transfers : 0)
                          + (to == "smb" ? config.Checkers + 2 * config.Transfers : 0);
        connections.Should().BeLessThanOrEqualTo(SmbLimit.ConnectionsPerJob);
        config.Transfers.Should().BePositive();
        config.Checkers.Should().BePositive();
        config.MultiThreadStreams.Should().Be(1, "each stream has a connection of its own");
    }


    [Fact]
    public void AJobWithoutSmb_LeavesItToRClone()
    {
        var config = new Config();

        SmbLimit.Apply(_job("local", "onedrive"), config);

        JsonSerializer.Serialize(config).Should()
            .NotContain("Transfers").And.NotContain("Checkers").And.NotContain("MultiThreadStreams");
    }


    [Theory]
    [InlineData(null, 2)]
    [InlineData(10, 2)]
    [InlineData(14, 2)]
    [InlineData(20, 4)]
    [InlineData(5, 1)]
    [InlineData(1, 1)]
    [InlineData(0, 1)]
    public void TheLimit_SaysHowManyJobsFit(int? maxConnections, int jobs)
        => SmbLimit.ParallelJobs(maxConnections).Should().Be(jobs);


    [Fact]
    public async Task UnusedConnections_AreClosedBeforeTheNextJob()
    {
        var provider = new SmbProvider(NullLogger<SmbProvider>.Instance);

        var parameters = await provider.BuildRCloneParametersAsync(
            new StorageState { Storage = new Storage { Technology = "smb", UriSchema = "nas", Host = "nas" } },
            CancellationToken.None);

        parameters["idle_timeout"].Should().EndWith("s");
        TimeSpan.FromSeconds(int.Parse(parameters["idle_timeout"].TrimEnd('s')))
            .Should().BeLessThan(new JobSlots()._smbTimeToClose);
    }


    internal static Job _job(string from, string to)
    {
        static Endpoint In(string technology) => new()
        {
            Path = "x", Storage = new Storage { Technology = technology, UriSchema = technology }
        };
        return new Job { SourceEndpoint = In(from), DestinationEndpoint = In(to) };
    }
}
