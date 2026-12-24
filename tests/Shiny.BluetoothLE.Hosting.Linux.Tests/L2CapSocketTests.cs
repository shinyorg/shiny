using Shiny.BluetoothLE.Hosting.Bluez;
using Xunit;

namespace Shiny.BluetoothLE.Hosting.Linux.Tests;


public class L2CapSocketTests
{
    [Fact]
    public void ReadBuffer_HoldsTheLargestSdu()
        // a SOCK_SEQPACKET read drops what does not fit - 4096 cut every larger SDU short without an error
        => Assert.Equal(ushort.MaxValue, L2CapSocket.ReadBufferSize);
}
