using FluentAssertions;
using Hannibal.Models;
using Xunit;

namespace Hannibal.Tests.Models;

/// <summary>BAK-117.</summary>
public class StorageNameTests
{
    /// <summary>Compared with what rclone 1.69.0 says to "name:/x", but for the single letters.</summary>
    [Theory]
    [InlineData("mypc", true)]
    [InlineData("Büro PC", true)]
    [InlineData("a.b+c@d_e-f", true)]
    [InlineData("a - b-", true)]
    [InlineData("日本", true)]
    [InlineData("7", true)]
    [InlineData("", false)]
    [InlineData("-a", false)]
    [InlineData(" a", false)]
    [InlineData("ab ", false)]
    [InlineData("ab\n", false)]
    [InlineData("a:b", false)]
    [InlineData("a,b", false)]
    [InlineData("a[b", false)]
    [InlineData("u\u0308ber", false)]
    [InlineData("/srv/data", false)]
    [InlineData("D:/data", false)]
    [InlineData(@"D\data", false)]
    [InlineData("D", false)]
    [InlineData("x", false)]
    public void AName_FollowsRclone(string name, bool isAccepted)
        => (StorageName.Error("onedrive", name) == null).Should().Be(isAccepted);


    [Fact]
    public void ALongName_IsCheckedAtOnce()
        => new Action(() => StorageName.Error("onedrive", "a" + new string('-', 2000) + "!"))
            .ExecutionTime().Should().BeLessThan(TimeSpan.FromSeconds(5));


    /// <summary>The name is that of a folder in the cache too, on systems with and without upper case.</summary>
    [Theory]
    [InlineData("github_mirror-1", true)]
    [InlineData("a", true)]
    [InlineData("GitHub", false)]
    [InlineData("my mirror", false)]
    [InlineData("_mirror", false)]
    [InlineData("mirror\n", false)]
    [InlineData("", false)]
    public void TheNameOfAGitStorage_IsMoreRestricted(string name, bool isAccepted)
        => (StorageName.Error("git", name) == null).Should().Be(isAccepted);
}
