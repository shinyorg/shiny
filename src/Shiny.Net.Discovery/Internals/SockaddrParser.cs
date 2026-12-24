using System.Buffers.Binary;
using System.Net;

namespace Shiny.Net.Discovery.Internals;


/// <summary>
/// Reads the raw BSD <c>sockaddr</c> structures Bonjour hands back for a resolved service.
/// </summary>
static class SockaddrParser
{
    // Darwin sockaddr layout: sa_len, sa_family, then the family specific payload
    const byte AfInet = 2;
    const byte AfInet6 = 30;


    /// <summary>
    /// The address in a <c>sockaddr_in</c> or <c>sockaddr_in6</c>, or null for anything else. An IPv6
    /// address keeps its scope id: a link-local (fe80::) address is unusable without the interface it
    /// belongs to, and connecting to it otherwise fails or picks the wrong interface.
    /// </summary>
    public static IPAddress? Parse(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2)
            return null;

        switch (bytes[1])
        {
            // sockaddr_in: len(1) family(1) port(2) addr(4)
            case AfInet when bytes.Length >= 8:
                return new IPAddress(bytes.Slice(4, 4));

            // sockaddr_in6: len(1) family(1) port(2) flowinfo(4) addr(16) scope_id(4, host order)
            case AfInet6 when bytes.Length >= 24:
                var scope = bytes.Length >= 28 ? BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(24, 4)) : 0u;
                return new IPAddress(bytes.Slice(8, 16), scope);

            default:
                return null;
        }
    }
}
