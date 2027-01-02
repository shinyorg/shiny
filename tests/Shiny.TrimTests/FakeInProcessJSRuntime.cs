using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.JSInterop;
using Microsoft.JSInterop.Implementation;
using Microsoft.JSInterop.Infrastructure;

namespace Shiny.TrimTests;


/// <summary>
/// <see cref="FakeJSRuntime"/>, but in-process - the way Blazor WebAssembly's runtime is. Modules imported through it
/// are <see cref="IJSInProcessObjectReference"/>s, so the browser monitors that read synchronously (Shiny.Core's
/// connectivity, battery and screen) take their real code path. Synchronous and asynchronous calls share one set of
/// handlers.
/// </summary>
public partial class FakeInProcessJSRuntime : JSInProcessRuntime
{
    readonly ConcurrentDictionary<string, Func<string?, string?>> handlers = new();
    readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> dotNetCalls = new();
    readonly ConcurrentDictionary<string, string?> lastArgs = new();
    long nextJsObjectId;
    long nextCallId;


    public FakeInProcessJSRuntime()
    {
        this.Handle("DotNet.disposeJSObjectReferenceById", (string?)null);

        // what Blazor's WebAssemblyJSObjectReferenceJsonConverter does: an imported module is an in-process reference
        this.JsonSerializerOptions.Converters.Insert(0, new InProcessReferenceConverter(this));

        // the primitives a host supplies with reflection-based JSON off - see FakeJSRuntime
        if (!JsonSerializer.IsReflectionEnabledByDefault)
            this.JsonSerializerOptions.TypeInfoResolverChain.Add(TrimTestJsonContext.Default);
    }


    public FakeInProcessJSRuntime Handle(string identifier, Func<string?, string?> handler)
    {
        this.handlers[identifier] = handler;
        return this;
    }

    public FakeInProcessJSRuntime Handle(string identifier, string? resultJson)
        => this.Handle(identifier, _ => resultJson);

    public FakeInProcessJSRuntime HandleImport()
        => this.Handle("import", _ => $$"""{"__jsObjectId":{{Interlocked.Increment(ref this.nextJsObjectId)}}}""");


    public long DotNetObjectIdPassedTo(string identifier)
    {
        if (!this.lastArgs.TryGetValue(identifier, out var args))
            throw new InvalidOperationException($"'{identifier}' was never called");

        var match = DotNetObjectRegex().Match(args ?? "");
        if (!match.Success)
            throw new InvalidOperationException($"'{identifier}' was not passed a DotNetObjectReference");

        return Int64.Parse(match.Groups[1].Value);
    }


    public async Task<string?> InvokeDotNet(long dotNetObjectId, string method, string argsJson)
    {
        var callId = Interlocked.Increment(ref this.nextCallId).ToString();
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        this.dotNetCalls[callId] = tcs;

        DotNetDispatcher.BeginInvokeDotNet(this, new DotNetInvocationInfo(null, method, dotNetObjectId, callId), argsJson);
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }


    protected override string? InvokeJS(string identifier, string? argsJson, JSCallResultType resultType, long targetInstanceId)
    {
        this.lastArgs[identifier] = argsJson;
        if (!this.handlers.TryGetValue(identifier, out var handler))
            throw new JSException($"No fake handler for '{identifier}'");

        return handler(argsJson);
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


    sealed class InProcessReference(JSInProcessRuntime runtime, long id) : JSInProcessObjectReference(runtime, id);


    sealed class InProcessReferenceConverter(JSInProcessRuntime runtime) : JsonConverter<IJSObjectReference>
    {
        public override bool CanConvert(Type typeToConvert)
            => typeToConvert == typeof(IJSObjectReference) || typeToConvert == typeof(InProcessReference);

        public override IJSObjectReference Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => new InProcessReference(runtime, JSObjectReferenceJsonWorker.ReadJSObjectReferenceIdentifier(ref reader));

        public override void Write(Utf8JsonWriter writer, IJSObjectReference value, JsonSerializerOptions options)
            => JSObjectReferenceJsonWorker.WriteJSObjectReference(writer, (JSObjectReference)value);
    }


    [GeneratedRegex("\"__dotNetObject\"\\s*:\\s*(\\d+)")]
    private static partial Regex DotNetObjectRegex();
}
