using Shiny.BluetoothLE.Hosting.Infrastructure;
using Xunit;

namespace Shiny.BluetoothLE.Hosting.Tests;


public class CccdWriteTests
{
    [Theory]
    [InlineData(new byte[] { 0x00, 0x00 }, 0)]
    [InlineData(new byte[] { 0x01, 0x00 }, 1)]
    [InlineData(new byte[] { 0x02, 0x00 }, 2)]
    [InlineData(new byte[] { 0x03, 0x00 }, 2)] // both - valid when both are supported
    public void ValidValues_Succeed(byte[] value, int expected) // CccdSubscription is internal
    {
        var (status, subscription) = CccdWrite.Evaluate(value, 0, true, true);
        Assert.Equal(GattStateExtensions.AttSuccess, status);
        Assert.Equal((CccdSubscription)expected, subscription);
    }


    [Theory]
    [InlineData(new byte[] { 0x02, 0x00 }, true, false)]  // indicate on a notify-only characteristic
    [InlineData(new byte[] { 0x01, 0x00 }, false, true)]  // notify on an indicate-only characteristic
    [InlineData(new byte[] { 0x04, 0x00 }, true, true)]   // reserved bit
    [InlineData(new byte[] { 0x00, 0x01 }, true, true)]   // reserved bit in the high byte
    public void UnsupportedBits_AreImproperlyConfigured(byte[] value, bool canNotify, bool canIndicate)
    {
        var (status, subscription) = CccdWrite.Evaluate(value, 0, canNotify, canIndicate);
        Assert.Equal(CccdWrite.AttCccdImproperlyConfigured, status);
        Assert.Null(subscription);
    }


    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x01 })]
    [InlineData(new byte[] { 0x01, 0x00, 0x00 })]
    public void WrongLength_IsInvalidLength(byte[] value)
    {
        var (status, subscription) = CccdWrite.Evaluate(value, 0, true, true);
        Assert.Equal(CccdWrite.AttInvalidAttributeValueLength, status);
        Assert.Null(subscription);
    }


    [Fact]
    public void NonZeroOffset_IsInvalidOffset()
        => Assert.Equal(CccdWrite.AttInvalidOffset, CccdWrite.Evaluate([0x01, 0x00], 1, true, true).AttStatus);
}
