using System.Buffers.Binary;
using Shiny.AirPlay.Protocol.Crypto;

namespace Shiny.AirPlay.Protocol.Hap;


/// <summary>
/// HomeKit Accessory Protocol session framing: each frame is a 2-byte little-endian length (also the
/// AAD), up to 1024 bytes of ChaCha20-Poly1305 ciphertext and a 16-byte tag. Each direction has its own
/// key and a 64-bit nonce counter starting at 0.
/// </summary>
internal sealed class HapStream : Stream
{
    const int MaxFrame = 1024;
    const int TagSize = 16;

    readonly Stream inner;
    readonly byte[] writeKey;
    readonly byte[] readKey;
    ulong writeCounter;
    ulong readCounter;
    byte[] plain = Array.Empty<byte>();
    int plainOffset;


    public HapStream(Stream inner, byte[] writeKey, byte[] readKey)
    {
        this.inner = inner;
        this.writeKey = writeKey;
        this.readKey = readKey;
    }


    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var size = Math.Min(MaxFrame, buffer.Length - offset);
            var frame = new byte[2 + size + TagSize];
            BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)size);
            var nonce = ChaCha20Poly1305Cipher.Nonce(this.writeCounter++);
            ChaCha20Poly1305Cipher.Encrypt(
                this.writeKey,
                nonce,
                buffer.Span.Slice(offset, size),
                frame.AsSpan(0, 2),
                frame.AsSpan(2, size),
                frame.AsSpan(2 + size, TagSize)
            );
            await this.inner.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            offset += size;
        }
    }


    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (this.plainOffset >= this.plain.Length)
        {
            var header = new byte[2];
            if (!await this.ReadFully(header, cancellationToken).ConfigureAwait(false))
                return 0;

            var size = BinaryPrimitives.ReadUInt16LittleEndian(header);
            if (size > MaxFrame)
                throw new AirPlayException($"HAP frame of {size} bytes exceeds {MaxFrame}");

            var body = new byte[size + TagSize];
            if (!await this.ReadFully(body, cancellationToken).ConfigureAwait(false))
                throw new AirPlayException("Connection closed in the middle of an encrypted frame");

            var decrypted = new byte[size];
            var nonce = ChaCha20Poly1305Cipher.Nonce(this.readCounter++);
            ChaCha20Poly1305Cipher.Decrypt(this.readKey, nonce, body.AsSpan(0, size), body.AsSpan(size, TagSize), header, decrypted);
            this.plain = decrypted;
            this.plainOffset = 0;
        }

        var take = Math.Min(buffer.Length, this.plain.Length - this.plainOffset);
        this.plain.AsSpan(this.plainOffset, take).CopyTo(buffer.Span);
        this.plainOffset += take;
        return take;
    }


    async Task<bool> ReadFully(byte[] destination, CancellationToken ct)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var read = await this.inner.ReadAsync(destination.AsMemory(offset), ct).ConfigureAwait(false);
            if (read == 0)
                return offset == 0 ? false : throw new AirPlayException("Connection closed in the middle of an encrypted frame");

            offset += read;
        }
        return true;
    }


    public override void Write(byte[] buffer, int offset, int count) => this.WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override int Read(byte[] buffer, int offset, int count) => this.ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
    public override Task FlushAsync(CancellationToken cancellationToken) => this.inner.FlushAsync(cancellationToken);
    public override void Flush() => this.inner.Flush();
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            this.inner.Dispose();
        base.Dispose(disposing);
    }
}
