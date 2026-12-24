using Shiny.BluetoothLE.Hosting.Infrastructure;
using Xunit;

namespace Shiny.BluetoothLE.Hosting.Tests;


public class GattOptionsTests
{
    [Fact]
    public void Flags_AreDistinctBits()
    {
        Assert.Equal(1, (int)WriteOptions.Write);
        Assert.Equal(2, (int)WriteOptions.WriteWithoutResponse);
        Assert.Equal(4, (int)WriteOptions.AuthenticatedSignedWrites);
        Assert.Equal(8, (int)WriteOptions.EncryptionRequired);

        Assert.Equal(1, (int)NotificationOptions.Notify);
        Assert.Equal(2, (int)NotificationOptions.Indicate);
        Assert.Equal(4, (int)NotificationOptions.EncryptionRequired);

        // these used to be true for every value, Write and Notify being 0
        Assert.False(WriteOptions.WriteWithoutResponse.HasFlag(WriteOptions.Write));
        Assert.False(NotificationOptions.Indicate.HasFlag(NotificationOptions.Notify));
        Assert.False(WriteOptions.EncryptionRequired.HasFlag(WriteOptions.WriteWithoutResponse));
    }


    [Theory]
    [InlineData((WriteOptions)0, WriteOptions.Write)]
    [InlineData(WriteOptions.EncryptionRequired, WriteOptions.Write | WriteOptions.EncryptionRequired)]
    [InlineData(WriteOptions.WriteWithoutResponse, WriteOptions.WriteWithoutResponse)]
    [InlineData(WriteOptions.WriteWithoutResponse | WriteOptions.EncryptionRequired, WriteOptions.WriteWithoutResponse | WriteOptions.EncryptionRequired)]
    [InlineData(WriteOptions.AuthenticatedSignedWrites, WriteOptions.AuthenticatedSignedWrites)]
    public void Write_ModifierOnlyMeansWriteWithResponse(WriteOptions options, WriteOptions expected)
        => Assert.Equal(expected, options.Normalize());


    [Theory]
    [InlineData((NotificationOptions)0, NotificationOptions.Notify)]
    [InlineData(NotificationOptions.EncryptionRequired, NotificationOptions.Notify | NotificationOptions.EncryptionRequired)]
    [InlineData(NotificationOptions.Indicate, NotificationOptions.Indicate)]
    [InlineData(NotificationOptions.Notify | NotificationOptions.Indicate, NotificationOptions.Notify | NotificationOptions.Indicate)]
    public void Notification_ModifierOnlyMeansNotify(NotificationOptions options, NotificationOptions expected)
        => Assert.Equal(expected, options.Normalize());
}
