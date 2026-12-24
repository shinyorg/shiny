using Shiny.BluetoothLE.Hosting.Infrastructure;
using Xunit;

namespace Shiny.BluetoothLE.Hosting.Tests;


public class GattStateExtensionsTests
{
    [Theory]
    [InlineData(GattState.Success, 0x00)]
    [InlineData(GattState.ReadNotPermitted, 0x02)]
    [InlineData(GattState.WriteNotPermitted, 0x03)]
    [InlineData(GattState.InsufficientAuthentication, 0x05)]
    [InlineData(GattState.RequestNotSupported, 0x06)]
    [InlineData(GattState.InvalidOffset, 0x07)]
    [InlineData(GattState.InvalidAttributeLength, 0x0D)]
    [InlineData(GattState.InsufficientEncryption, 0x0F)]
    // Android status values, not ATT codes - cast to a byte they were 0x8F and 0x01 (Invalid Handle)
    [InlineData(GattState.InsufficientResources, 0x11)]
    [InlineData(GattState.Failure, 0x0E)]
    public void MapsToAttErrorCode(GattState state, byte expected)
        => Assert.Equal(expected, state.ToAttErrorCode());


    [Fact]
    public void EveryState_IsMapped()
    {
        // a new GattState member must not fall through to UnlikelyError by accident
        foreach (var state in Enum.GetValues<GattState>().Where(x => x != GattState.Failure))
            Assert.NotEqual(GattStateExtensions.AttUnlikelyError, state.ToAttErrorCode());
    }
}
