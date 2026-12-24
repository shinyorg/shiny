using Shiny.AppStore.Infrastructure;
using Xunit;

namespace Shiny.AppStore.Tests;


public class StoreVersionTests
{
    [Theory]
    [InlineData("2", 2, 0, -1)]
    [InlineData("2.1", 2, 1, -1)]
    [InlineData(" 1.10.3 ", 1, 10, 3)]
    public void Parses_SinglePartAndMultiPart(string value, int major, int minor, int build)
    {
        Assert.True(StoreVersion.TryParse(value, out var version));
        Assert.Equal(major, version.Major);
        Assert.Equal(minor, version.Minor);
        Assert.Equal(build, version.Build);
    }


    [Fact]
    public void SinglePart_ComparesWithPaddedAppVersion()
    {
        Assert.True(StoreVersion.TryParse("3", out var store));
        Assert.True(store > new Version(2, 0));
        Assert.False(store > new Version(3, 0));
    }


    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("beta")]
    public void Invalid_ReturnsFalse(string? value)
        => Assert.False(StoreVersion.TryParse(value, out _));


    [Theory]
    [InlineData("281565382770688", 1, 21, 3231, 0)]
    [InlineData("844706512715579392", 3001, 25, 3551, 0)]
    [InlineData("1.2.3.4", 1, 2, 3, 4)]
    public void Msix_PackedAndDotted(string value, int major, int minor, int build, int revision)
    {
        Assert.True(StoreVersion.TryParseMsix(value, out var version));
        Assert.Equal(new Version(major, minor, build, revision), version);
    }


    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-1")]
    public void Msix_Invalid_ReturnsFalse(string? value)
        => Assert.False(StoreVersion.TryParseMsix(value, out _));
}
