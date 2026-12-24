using Xunit;
using Microsoft.JSInterop;
using Shiny.Infrastructure;

namespace Shiny.Hosting.Uno.WebAssembly.Tests;


public class UnoJSDataStreamTests
{
    [Fact]
    public async Task CopyTo_ReadsEveryChunkInOrder()
    {
        var data = new byte[UnoJSDataStream.MaxChunkSize * 2 + 123];
        new Random(42).NextBytes(data);
        var runtime = new ChunkRuntime(data);
        var reference = new FakeStreamReference(data.Length);

        await using var stream = new UnoJSDataStream(runtime, reference, data.Length, CancellationToken.None);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, UnoJSDataStream.MaxChunkSize * 4);

        Assert.Equal(data, ms.ToArray());
        Assert.Equal(data.Length, stream.Position);
        Assert.Equal(3, runtime.Calls.Count);
        Assert.All(runtime.Calls, c =>
        {
            Assert.Equal(UnoJSDataStream.GetChunkIdentifier, c.Identifier);
            Assert.Same(reference, c.Args[0]);
        });
        Assert.Equal([0L, (long)UnoJSDataStream.MaxChunkSize, UnoJSDataStream.MaxChunkSize * 2L], runtime.Calls.Select(c => (long)c.Args[1]!));
        Assert.Equal([UnoJSDataStream.MaxChunkSize, UnoJSDataStream.MaxChunkSize, 123], runtime.Calls.Select(c => (int)c.Args[2]!));
    }


    [Fact]
    public async Task Read_AtEnd_ReturnsZeroWithoutCallingJS()
    {
        var data = new byte[10];
        var runtime = new ChunkRuntime(data);
        await using var stream = new UnoJSDataStream(runtime, new FakeStreamReference(data.Length), data.Length, CancellationToken.None);

        var buffer = new byte[64];
        Assert.Equal(10, await stream.ReadAsync(buffer));
        Assert.Equal(0, await stream.ReadAsync(buffer));
        Assert.Single(runtime.Calls);
    }


    [Fact]
    public async Task Read_ShortChunk_Throws()
    {
        var runtime = new ChunkRuntime(new byte[5]);
        await using var stream = new UnoJSDataStream(runtime, new FakeStreamReference(10), 10, CancellationToken.None);

        await Assert.ThrowsAsync<EndOfStreamException>(async () => await stream.ReadExactlyAsync(new byte[10]));
    }


    [Fact]
    public async Task Read_StreamTokenCancelled_PassesCancellationToJS()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var runtime = new ChunkRuntime(new byte[10]);
        await using var stream = new UnoJSDataStream(runtime, new FakeStreamReference(10), 10, cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.ReadExactlyAsync(new byte[10]));
    }


    [Fact]
    public void Read_Synchronous_NotSupported()
    {
        using var stream = new UnoJSDataStream(new ChunkRuntime([]), new FakeStreamReference(1), 1, CancellationToken.None);
        Assert.Throws<NotSupportedException>(() => stream.Read(new byte[1], 0, 1));
    }


    sealed record Call(string Identifier, object?[] Args);


    // plays the JS side: getJSDataStreamChunk(data, position, length) slices the source bytes
    sealed class ChunkRuntime(byte[] source) : IJSRuntime
    {
        public List<Call> Calls { get; } = [];

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => this.InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.Calls.Add(new Call(identifier, args!));

            var position = (int)(long)args![1]!;
            var length = (int)args[2]!;
            var count = Math.Max(0, Math.Min(length, source.Length - position));
            object chunk = source.AsSpan(position, count).ToArray();
            return ValueTask.FromResult((TValue)chunk);
        }
    }


    sealed class FakeStreamReference(long length) : IJSStreamReference
    {
        public long Length => length;
        public ValueTask<Stream> OpenReadStreamAsync(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
