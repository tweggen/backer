using FluentAssertions;
using Hannibal.Models;
using Xunit;

namespace Hannibal.Tests.Models;

/// <summary>
/// BAK-97. Plain text logic, so the Windows paths are checked on Linux too.
/// </summary>
public class LocalStorageTests
{
    [Theory]
    // Without a base path everything stays as it was.
    [InlineData("", "Users/Anna/Documents", "mypc:/Users/Anna/Documents")]
    [InlineData("", "/srv/data", "mypc://srv/data")]
    // Windows: nothing in front of the drive letter
    [InlineData("D:/x", "Documents", "mypc:D:/x/Documents")]
    [InlineData(@"D:\x", "Documents", "mypc:D:/x/Documents")]
    [InlineData(@"D:\x\y\", @"Documents\Work", @"mypc:D:/x/y/Documents\Work")]
    [InlineData(@"D:\", "Documents", "mypc:D:/Documents")]
    [InlineData("d:", "Documents", "mypc:d:/Documents")]
    [InlineData("D:/", "", "mypc:D:/")]
    [InlineData(@"C:\Users\Jörg Müller", "Eigene Dateien/Übung", "mypc:C:/Users/Jörg Müller/Eigene Dateien/Übung")]
    [InlineData(@"\\server\share", "Documents", "mypc://server/share/Documents")]
    // Linux
    [InlineData(@"//server\share\", "Documents", "mypc://server/share/Documents")]
    [InlineData("/srv/x", "Documents", "mypc:/srv/x/Documents")]
    [InlineData("/srv/x//", "/Documents/", "mypc:/srv/x/Documents/")]
    [InlineData("/", "srv/x", "mypc:/srv/x")]
    [InlineData("/", "", "mypc:/")]
    [InlineData("/srv/Büro Daten", "Fotos 2024/Äpfel", "mypc:/srv/Büro Daten/Fotos 2024/Äpfel")]
    [InlineData(@"/srv/a\b", "Documents", @"mypc:/srv/a\b/Documents")]
    [InlineData("/srv/x", "a..b/...", "mypc:/srv/x/a..b/...")]
    [InlineData("/srv/x./y", "Documents", "mypc:/srv/x./y/Documents")]
    public void RCloneUri_JoinsNameBasePathAndPath(string basePath, string path, string expected)
        => LocalStorage.RCloneUri(_storage(basePath), path).Should().Be(expected);


    [Theory]
    [InlineData("srv/data", "Documents", "*complete path*")]
    [InlineData("D:data", "Documents", "*complete path*")]
    [InlineData("~/data", "Documents", "*complete path*")]
    [InlineData(" ", "Documents", "*complete path*")]
    [InlineData(@"\Data", "Documents", "*complete path*")]
    [InlineData(@"\", "Documents", "*complete path*")]
    [InlineData("//", "Documents", "*complete path*")]
    [InlineData("///srv", "Documents", "*complete path*")]
    [InlineData("//server/share.", "Documents", "*end with a space or a dot*")]
    [InlineData("/srv/../etc", "Documents", "*must not contain '..'*")]
    [InlineData(@"D:\..\etc", "Documents", "*must not contain '..'*")]
    [InlineData("/srv/data ", "Documents", "*end with a space or a dot*")]
    [InlineData("D:/data ", "Documents", "*end with a space or a dot*")]
    [InlineData(@"D:\data.\x", "Documents", "*end with a space or a dot*")]
    [InlineData("/srv/data", "../other", "*must not contain '..'*")]
    [InlineData("D:/data", @"Documents\..\..\other", "*must not contain '..'*")]
    [InlineData("D:/data", "D:/data/Documents", "*must not name a drive*")]
    [InlineData("D:/data", "/C:", "*must not name a drive*")]
    public void RCloneUri_RefusesWhatLeadsElsewhere(string basePath, string path, string message)
    {
        var build = () => LocalStorage.RCloneUri(_storage(basePath), path);

        build.Should().Throw<UnusableStorageException>().WithMessage(message);
    }


    /// <summary>
    /// rclone would take such a name for a folder or a drive of this computer, and
    /// a backup would never reach the cloud.
    /// </summary>
    [Theory]
    [InlineData("local", "/srv/data", "/srv/data")]
    [InlineData("onedrive", "/Backups", "")]
    [InlineData("onedrive", "", "")]
    [InlineData("dropbox", "D", "")]
    [InlineData("smb", "D:/x", "nas")]
    public void RCloneUri_RefusesANameThatIsNone(string technology, string name, string host)
    {
        var build = () => LocalStorage.RCloneUri(
            new Storage { Technology = technology, UriSchema = name, Host = host }, "Documents");

        build.Should().Throw<UnusableStorageException>().WithMessage($"*'{technology}' needs another name*website*");
    }


    /// <summary>The web page used to ask for a path here, and it leads to that folder.</summary>
    [Fact]
    public void RCloneUri_KeepsAnOldNameOfALocalStorageWithoutBasePath()
        => LocalStorage.RCloneUri(new Storage { Technology = "local", UriSchema = "D" }, "Documents")
            .Should().Be("D:/Documents");


    private static Storage _storage(string basePath)
        => new() { Technology = "local", UriSchema = "mypc", Host = basePath };


    [Theory]
    [InlineData("D:/x", true)]
    [InlineData(@"d:\", true)]
    [InlineData("D:", true)]
    [InlineData(@"\\server\share", true)]
    [InlineData("//server/share", true)]
    [InlineData("/srv/x", false)]
    [InlineData("/", false)]
    public void ABasePath_IsOneOfWindowsOrOfLinux(string basePath, bool isWindows)
    {
        LocalStorage.BasePathError(basePath).Should().BeNull();
        LocalStorage.IsWindowsBasePath(basePath).Should().Be(isWindows);
    }
}
