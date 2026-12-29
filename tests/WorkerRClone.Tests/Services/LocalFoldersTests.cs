using System.Diagnostics;
using FluentAssertions;
using Hannibal.Models;
using Microsoft.Extensions.Logging.Abstractions;
using WorkerRClone.Services;
using Xunit;

namespace WorkerRClone.Tests.Services;

/// <summary>
/// What the agent sees when it looks at a folder of its computer (BAK-130). The mounts are
/// texts, the folders and links are real.
/// </summary>
public sealed class LocalFoldersTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("backer-folders-").FullName;
    private readonly LocalFolders _folders;

    public LocalFoldersTests()
    {
        _folders = new LocalFolders(NullLogger.Instance)
        {
            _fstab = Path.Combine(_root, "fstab"), _mountinfo = Path.Combine(_root, "mountinfo")
        };
        File.WriteAllText(_folders._mountinfo, "35 2 8:2 / / rw - ext4 /dev/sda2 rw\n");
    }

    public void Dispose() => Directory.Delete(_root, true);


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABasePath_HasToExist_ButNotTheFolderBelowIt(bool isSource)
    {
        await _checkAsync(_root, "new/folder", isSource);

        var check = () => _checkAsync(Path.Combine(_root, "usb"), "x", isSource);
        await check.Should().ThrowAsync<FolderNotReadyException>().WithMessage("*usb' does not exist*");
    }


    /// <summary>The host of the others is no folder.</summary>
    [Fact]
    public async Task OnlyLocalStorages_AreLookedAt()
        => await _folders.CheckAsync(new Endpoint
        {
            Path = "x", Storage = new Storage { Technology = "smb", UriSchema = "nas", Host = "/does/not/exist" }
        }, true, CancellationToken.None);


    [SkippableFact]
    public async Task ADriveThatIsNotMounted_StopsTheJob_UntilItIsThere()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        var drive = Directory.CreateDirectory(Path.Combine(_root, "drive")).FullName;
        File.WriteAllText(_folders._fstab, $"UUID=1 {drive} ext4 defaults 0 2\n");

        var check = () => _checkAsync("", drive + "/backup", false);
        await check.Should().ThrowAsync<FolderNotReadyException>().WithMessage($"*nothing is mounted at {drive}*");

        File.AppendAllText(_folders._mountinfo, $"60 35 8:17 / {drive} rw - ext4 /dev/sdb1 rw\n");
        await check.Should().NotThrowAsync();
    }


    [SkippableFact]
    public async Task ALinkIntoADrive_IsFollowed_AlsoIfItLeadsNowhere()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        var drive = Directory.CreateDirectory(Path.Combine(_root, "drive")).FullName;
        File.WriteAllText(_folders._fstab, $"UUID=1 {drive} ext4 defaults 0 2\n");
        // The second one is relative, and leads to a folder that only the mounted drive has.
        File.CreateSymbolicLink(Path.Combine(_root, "first"), Path.Combine(_root, "second"));
        File.CreateSymbolicLink(Path.Combine(_root, "second"), "./x/../drive/photos");

        var check = () => _checkAsync("", Path.Combine(_root, "first", "2026"), true);
        await check.Should().ThrowAsync<FolderNotReadyException>().WithMessage($"*nothing is mounted at {drive}*");
    }


    /// <summary>What the kernel does is done here by the test: a drive comes when its folder is opened.</summary>
    [SkippableFact]
    public async Task AnAutomount_GetsTheChanceToMount()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        var drive = Directory.CreateDirectory(Path.Combine(_root, "drive")).FullName;
        File.WriteAllText(_folders._fstab, $"nas:/x {drive} nfs x-systemd.automount 0 0\n");
        File.AppendAllText(_folders._mountinfo, $"50 35 0:45 / {drive} rw - autofs systemd-1 rw\n");
        var opened = new List<string>();
        _folders._open = opened.Add;
        var check = () => _checkAsync("", drive + "/backup", false);
        await check.Should().ThrowAsync<FolderNotReadyException>("nothing came");

        _folders._open = _ => File.AppendAllText(_folders._mountinfo, $"61 50 0:46 / {drive} rw - nfs4 nas:/x rw\n");
        await check.Should().NotThrowAsync();
        opened.Should().Equal(drive);
    }


    /// <summary>An agent is no root, and some systems keep fstab from everybody else.</summary>
    [SkippableTheory]
    [InlineData("fstab")]
    [InlineData("mountinfo")]
    public async Task AFileThatCannotBeRead_OnlyEndsTheSearchForDrives(string name)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        File.WriteAllText(_folders._fstab, "");
        var path = Path.Combine(_root, name);
        File.SetUnixFileMode(path, UnixFileMode.None);
        Skip.If(_canRead(path), "root can read everything");

        await _checkAsync(_root, "x", true);
        var check = () => _checkAsync(Path.Combine(_root, "usb"), "x", true);
        await check.Should().ThrowAsync<FolderNotReadyException>().WithMessage("*usb' does not exist*");
    }

    private static bool _canRead(string path)
    {
        try
        {
            File.ReadAllText(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }


    /// <summary>Any other exception would bring the job back at once, again and again.</summary>
    [SkippableFact]
    public async Task WhateverGoesWrong_TheRuleTriesAgainLater()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        var drive = Directory.CreateDirectory(Path.Combine(_root, "drive")).FullName;
        File.WriteAllText(_folders._fstab, $"UUID=1 {drive} ext4 defaults 0 2\n");
        _folders._open = _ => throw new NotSupportedException("something unexpected");

        var check = () => _checkAsync("", drive, true);
        await check.Should().ThrowAsync<FolderNotReadyException>().WithMessage("*something unexpected*");
    }


    /// <summary>
    /// A pipe that nobody writes to blocks its reader like a network drive that is gone.
    /// </summary>
    [SkippableFact]
    public async Task AFolderThatDoesNotAnswer_CountsAsFailed_AndBlocksOnlyOneThread()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows has no fstab");
        using (var mkfifo = Process.Start("mkfifo", _folders._fstab))
        {
            await mkfifo.WaitForExitAsync();
        }

        _folders._timeLimit = TimeSpan.FromSeconds(0.5);
        var check = () => _checkAsync("", "/mnt/nas", true);

        await check.Should().ThrowAsync<FolderNotReadyException>().WithMessage("*did not answer*");
        var look = _folders._looks.Values.Single();
        await check.Should().ThrowAsync<FolderNotReadyException>();
        _folders._looks.Values.Single().Should().BeSameAs(look);
        look.IsCompleted.Should().BeFalse();

        await File.WriteAllTextAsync(_folders._fstab, "");
        await look;
        File.Delete(_folders._fstab);
        await check.Should().NotThrowAsync("it is looked at again as soon as it answers");
    }


    private Task _checkAsync(string basePath, string path, bool isSource)
        => _folders.CheckAsync(new Endpoint
        {
            Path = path, Storage = new Storage { Technology = "local", UriSchema = "mypc", Host = basePath }
        }, isSource, CancellationToken.None);
}
