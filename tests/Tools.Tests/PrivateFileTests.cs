using FluentAssertions;
using Xunit;

namespace Tools.Tests;

public sealed class PrivateFileTests : IDisposable
{
    private const UnixFileMode ForEverybody =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private readonly string _directory = Directory.CreateTempSubdirectory("backer-private-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>
    /// Also when an earlier version left files that everybody can read, the temporary one included.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheOwnerCanReadIt(bool isUpdate)
    {
        var path = Path.Combine(_directory, "config.json");
        if (isUpdate)
        {
            foreach (var old in new[] { path, path + ".tmp" })
            {
                File.WriteAllText(old, "an old and longer content");
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(old, ForEverybody);
                }
            }
        }

        PrivateFile.Write(path, "content");

        File.ReadAllText(path).Should().Be("content");
        Directory.GetFiles(_directory).Should().Equal(path);
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(path).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
