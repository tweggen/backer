using FluentAssertions;
using Xunit;

namespace Tools.Tests;

public class SystemIdTests
{
    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef\n", true)] // Linux
    [InlineData("01234567-89AB-CDEF-0123-456789ABCDEF", true)] // Windows
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("\n", false)]
    [InlineData("uninitialized\n", false)]
    [InlineData("00000000000000000000000000000000", false)]
    public void OnlyARealId_Counts(string? text, bool isId)
        => SystemId.Parse(text).Should().Be(isId ? Guid.Parse("0123456789abcdef0123456789abcdef") : null);


    [Fact]
    public void ThisComputer_CanBeAsked()
    {
        var id = new SystemId().Read();

        // Nothing else is certain about whatever computer the tests run on.
        if (OperatingSystem.IsWindows())
        {
            id.Should().NotBeNull();
        }
        else if (OperatingSystem.IsLinux() && File.Exists("/etc/machine-id"))
        {
            id.Should().Be(SystemId.Parse(File.ReadAllText("/etc/machine-id")));
        }
    }
}
