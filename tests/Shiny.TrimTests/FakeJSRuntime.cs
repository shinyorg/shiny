using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Infrastructure;

namespace Shiny.TrimTests;


/// <summary>
/// A JSRuntime with no browser behind it. Everything Shiny sends goes through JSInterop's own serializer and
/// dispatcher - the same code Blazor WebAssembly runs - so a type the trimmer stripped fails here exactly as it
/// does in a published app, instead of only in front of a user.
/// </summary>
/// <remarks>
/// Calls into JavaScript are answered by handlers (<c>Handle</c>) keyed on the identifier (module functions
/// included - the target module is ignored). Calls back into .NET go through
/// <see cref="DotNetDispatcher.BeginInvokeDotNet"/>, which is what <c>invokeMethodAsync</c> lands on.
/// </remarks>
public partial class FakeJSRuntime : JSRuntime
{
    readonly ConcurrentDictionary<string, Func<string?, string?>> handlers = new();
    readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> dotNetCalls = new();
    readonly ConcurrentDictionary<string, string?> lastArgs = new();
    long nextJsObjectId;
    long nextCallId;


    public FakeJSRuntime()
    {
        // IJSObjectReference.DisposeAsync releases the JS side through this
        this.Handle("DotNet.disposeJSObjectReferenceById", (string?)null);

        // With reflection-based JSON off (run.sh --no-reflection) JSInterop resolves only its own types (object
        // references, byte[]); the host supplies the primitives, as a MAUI app's IJSRuntime (Platform.Maui.Web.JSInterop)
        // does. Anything else a library sends or reads has to come through its own generated context.
        if (!JsonSerializer.IsReflectionEnabledByDefault)
            this.JsonSerializerOptions.TypeInfoResolverChain.Add(TrimTestJsonContext.Default);
    }


    readonly ConcurrentDictionary<int, byte[]> byteArrays = new();

    /// <summary>The byte arrays JSInterop sent out of band (a <c>byte[]</c> argument travels as <c>{"__byte[]":id}</c>).</summary>
    public IReadOnlyCollection<byte[]> SentByteArrays => this.byteArrays.Values.ToList();

    protected override void SendByteArray(int id, byte[] data)
        => this.byteArrays[id] = data;


    /// <summary>Answers a JS call with raw JSON (or null for a void call). Receives the call's arguments as JSON.</summary>
    public FakeJSRuntime Handle(string identifier, Func<string?, string?> handler)
    {
        this.handlers[identifier] = handler;
        return this;
    }

    /// <summary>Answers a JS call with a fixed JSON result.</summary>
    public FakeJSRuntime Handle(string identifier, string? resultJson)
        => this.Handle(identifier, _ => resultJson);

    /// <summary>Answers <c>import(...)</c> with a fresh JS object reference.</summary>
    public FakeJSRuntime HandleImport()
        => this.Handle("import", _ => $$"""{"__jsObjectId":{{Interlocked.Increment(ref this.nextJsObjectId)}}}""");


    /// <summary>The arguments JSON of the last call to <paramref name="identifier"/>.</summary>
    public string? ArgsOf(string identifier)
        => this.lastArgs.TryGetValue(identifier, out var args) ? args : throw new InvalidOperationException($"'{identifier}' was never called");

    /// <summary>The id of the first <c>DotNetObjectReference</c> passed to <paramref name="identifier"/>.</summary>
    public long DotNetObjectIdPassedTo(string identifier)
    {
        var match = DotNetObjectRegex().Match(this.ArgsOf(identifier) ?? "");
        if (!match.Success)
            throw new InvalidOperationException($"'{identifier}' was not passed a DotNetObjectReference");

        return Int64.Parse(match.Groups[1].Value);
    }


    /// <summary>
    /// Calls a <c>[JSInvokable]</c> instance method the way <c>dotNet.invokeMethodAsync(method, ...args)</c> does,
    /// and throws what the dispatcher reported if the call failed.
    /// </summary>
    public async Task<string?> InvokeDotNet(long dotNetObjectId, string method, string argsJson)
    {
        var callId = Interlocked.Increment(ref this.nextCallId).ToString();
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.dotNetCalls[callId] = tcs;

        DotNetDispatcher.BeginInvokeDotNet(this, new DotNetInvocationInfo(null, method, dotNetObjectId, callId), argsJson);
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }


    protected override void BeginInvokeJS(long taskId, string identifier, string? argsJson, JSCallResultType resultType, long targetInstanceId)
    {
        this.lastArgs[identifier] = argsJson;

        string completion;
        if (this.handlers.TryGetValue(identifier, out var handler))
        {
            try
            {
                var result = handler(argsJson) ?? "null";
                completion = $"[{taskId},true,{result}]";
            }
            catch (Exception ex)
            {
                completion = $"[{taskId},false,{JsonSerializer.Serialize(ex.Message, TrimTestJsonContext.Default.String)}]";
            }
        }
        else
        {
            completion = $"[{taskId},false,{JsonSerializer.Serialize($"No fake handler for '{identifier}'", TrimTestJsonContext.Default.String)}]";
        }

        // complete off the caller's stack, as a browser would on a later turn of its event loop
        ThreadPool.QueueUserWorkItem(_ => DotNetDispatcher.EndInvokeJS(this, completion));
    }


    protected override void EndInvokeDotNet(DotNetInvocationInfo invocationInfo, in DotNetInvocationResult invocationResult)
    {
        if (invocationInfo.CallId == null || !this.dotNetCalls.TryRemove(invocationInfo.CallId, out var tcs))
            return;

        if (invocationResult.Success)
            tcs.TrySetResult(invocationResult.ResultJson);
        else
            tcs.TrySetException(new InvalidOperationException(
                $"[JSInvokable] {invocationInfo.MethodIdentifier} failed: {invocationResult.Exception}",
                invocationResult.Exception
            ));
    }


    [GeneratedRegex("\"__dotNetObject\"\\s*:\\s*(\\d+)")]
    private static partial Regex DotNetObjectRegex();
}
