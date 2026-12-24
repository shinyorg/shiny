using System.Reactive.Linq;

namespace Shiny.BluetoothLE.Tests;


public class CharacteristicExtensionsTests
{
    [Theory]
    [InlineData(new byte[] { 0x00, 72 }, 72)]                 // UINT8
    [InlineData(new byte[] { 0x06, 180, 0x10, 0x00 }, 180)]   // UINT8 with contact + energy bits set
    [InlineData(new byte[] { 0x01, 0x2C, 0x01 }, 300)]        // UINT16 little endian
    public void HeartRateMeasurement_ReadsTheValueNotTheFlags(byte[] data, int expected)
        => Assert.Equal(expected, Extensions.ParseHeartRateMeasurement(data));


    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 0x00 })]
    [InlineData(new byte[] { 0x01, 0x2C })]
    public void HeartRateMeasurement_TooShort_IsNull(byte[] data)
        => Assert.Null(Extensions.ParseHeartRateMeasurement(data));


    [Fact]
    public async Task HeartRateSensor_SubscribesToNotifications()
    {
        // 0x2A37 is notify-only - the old code read it (which fails on a real sensor) and returned the flags byte
        var peripheral = new FakePeripheral();
        var task = peripheral.HeartRateSensor().Take(1).ToTask();

        peripheral.Notifications.OnNext(new BleCharacteristicResult(FakePeripheral.Info, BleCharacteristicEvent.Notification, [0x00, 64]));

        Assert.Equal(64, await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, peripheral.ReadCount);
        Assert.Equal([("180D", "2A37")], peripheral.NotifyRequests);
    }


    [Fact]
    public async Task WriteCharacteristicBlob_SendsOnlyTheBytesRead()
    {
        var peripheral = new FakePeripheral { Mtu = 4 };
        var payload = Enumerable.Range(1, 10).Select(x => (byte)x).ToArray();

        var segments = await peripheral
            .WriteCharacteristicBlob("180D", "2A37", new MemoryStream(payload))
            .ToList()
            .ToTask()
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(3, peripheral.Writes.Count);
        Assert.Equal(payload, peripheral.Writes.SelectMany(x => x).ToArray());
        Assert.Equal([4, 8, 10], segments.Select(x => x.Position));

        // each segment keeps its own bytes - the buffer is not shared between them
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, segments[0].Chunk);
        Assert.Equal(new byte[] { 9, 10 }, segments[2].Chunk);
    }


    [Fact]
    public async Task WriteCharacteristicBlob_ShortReadMidStream_DoesNotSendStaleBytes()
    {
        var peripheral = new FakePeripheral { Mtu = 4 };
        var stream = new TrickleStream([1, 2, 3, 4, 5, 6, 7], maxRead: 3);

        await peripheral
            .WriteCharacteristicBlob("180D", "2A37", stream)
            .ToList()
            .ToTask()
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7 }, peripheral.Writes.SelectMany(x => x).ToArray());
    }


    // a stream that returns fewer bytes than asked for, as network and pipe streams do
    sealed class TrickleStream(byte[] data, int maxRead) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count)
            => base.Read(buffer, offset, Math.Min(count, maxRead));
    }
}
