using FluentAssertions;
using Hannibal.Models;
using Xunit;

namespace Hannibal.Tests.Models;

/// <summary>What the website decides with it. The table of who gets a job is in ComputerTests.</summary>
public class StorageComputerTests
{
    [Theory]
    [InlineData("local", "", true)]
    [InlineData("local", "D:/Data", true)]
    [InlineData("git", "/srv/git", true)]
    [InlineData("git", "D:/git", true)]
    [InlineData("git", @"\\server\share", true)]
    [InlineData("git", "https://github.com/", false)]
    [InlineData("git", "HTTP://forge.home/", false)]
    [InlineData("smb", "nas", false)]
    [InlineData("nextcloud", "cloud.example.com", false)]
    [InlineData("onedrive", "", false)]
    public void IsInFolder_LocalStoragesAndGitFolders(string technology, string host, bool expected)
        => StorageComputer.IsInFolder(technology, host).Should().Be(expected);


    [Theory]
    [InlineData("local", null, true, true)]
    [InlineData("local", null, false, false)]
    [InlineData("local", "pc", true, false)]
    [InlineData("smb", null, true, false)]
    public void IsMissing_OnlyOnceAComputerIsKnown(string technology, string? computerId, bool hasComputers, bool expected)
        => StorageComputer.IsMissing(
                new Storage { Technology = technology, ComputerId = computerId }, hasComputers)
            .Should().Be(expected);


    [Theory]
    [InlineData("pc", "laptop", true)]
    [InlineData("pc", "pc", false)]
    [InlineData("pc", null, false)]
    [InlineData(null, null, false)]
    public void AreApart_TwoDifferentComputers(string? source, string? destination, bool expected)
        => StorageComputer.AreApart(new Storage { ComputerId = source }, new Storage { ComputerId = destination })
            .Should().Be(expected);
}
