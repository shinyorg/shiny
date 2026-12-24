using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.JSInterop;

namespace Shiny.Infrastructure;


/// <summary>
/// The stream <see cref="UnoJSRuntime"/> returns from <see cref="IJSStreamReference.OpenReadStreamAsync"/> - what
/// Blazor WebAssembly's <c>PullFromJSDataStream</c> does. Each read pulls the next chunk of the JS Blob / typed array
/// across as a byte array (<c>ShinyUnoInterop.getJSDataStreamChunk</c> in wwwroot/shiny-uno-interop.js), so nothing is
/// buffered beyond the chunk being read.
/// </summary>
/// <remarks>
/// Read-only, forward-only and asynchronous only: the browser thread can't block on JS, so synchronous reads throw. The
/// <see cref="IJSStreamReference"/> stays the caller's to dispose, as it does in Blazor.
/// </remarks>
sealed class UnoJSDataStream : Stream
{
    internal const string GetChunkIdentifier = "ShinyUnoInterop.getJSDataStreamChunk";

    // each chunk is a JS -> .NET round trip and a copy on both sides: big enough to keep a recording's tens of
    // megabytes to a few dozen calls, small enough not to double a large Blob in memory
    internal const int MaxChunkSize = 1024 * 1024;

    readonly IJSRuntime runtime;
    readonly IJSStreamReference reference;
    readonly CancellationToken streamToken;
    readonly long totalLength;
    long offset;


    internal UnoJSDataStream(IJSRuntime runtime, IJSStreamReference reference, long totalLength, CancellationToken cancellationToken)
    {
        this.runtime = runtime;
        this.reference = reference;
        this.totalLength = totalLength;
        this.streamToken = cancellationToken;
    }


    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => this.totalLength;

    public override long Position
    {
        get => this.offset;
        set => throw new NotSupportedException();
    }


    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var remaining = this.totalLength - this.offset;
        var count = (int)Math.Min(Math.Min(buffer.Length, MaxChunkSize), remaining);
        if (count <= 0)
            return 0;

        byte[] chunk;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(this.streamToken, cancellationToken))
        {
            chunk = await this.runtime
                .InvokeAsync<byte[]>(GetChunkIdentifier, cts.Token, this.reference, this.offset, count)
                .ConfigureAwait(false);
        }

        // a Blob reports its size up front: fewer bytes than asked means the data changed under the reference
        if (chunk.Length != count)
            throw new EndOfStreamException($"Expected {count} bytes at offset {this.offset} of the JS data, but received {chunk.Length}");

        chunk.CopyTo(buffer);
        this.offset += count;
        return count;
    }


    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => this.ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count)
        => throw new NotSupportedException("Synchronous reads are not supported - use ReadAsync / CopyToAsync");

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
