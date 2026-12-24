// Connects Microsoft.JSInterop's JS dispatcher to UnoJSRuntime - the job blazor.webassembly.js does in a Blazor app.
// .NET -> JS: UnoJSInterop's [JSImport]s below. JS -> .NET (DotNetObjectReference.invokeMethodAsync and friends):
// the dispatcher calls back into UnoJSInterop's [JSExport]s.
import { DotNet } from './Microsoft.JSInterop.js';

let dispatcher;

export async function init(assemblyName) {
    if (dispatcher)
        return;

    const runtime = await globalThis.getDotnetRuntime(0);
    const assemblyExports = await runtime.getAssemblyExports(assemblyName);
    const dotnet = assemblyExports.Shiny.Infrastructure.UnoJSInterop;

    dispatcher = DotNet.attachDispatcher({
        beginInvokeDotNetFromJS: (callId, assembly, method, dotNetObjectId, argsJson) =>
            dotnet.BeginInvokeDotNet(callId ? callId.toString() : null, assembly, method, dotNetObjectId || 0, argsJson),

        // the dispatcher has already serialized [asyncHandle, succeeded, resultOrError] - the shape EndInvokeJS reads
        endInvokeJSFromDotNet: (asyncHandle, succeeded, serialized) => dotnet.EndInvokeJS(serialized),

        invokeDotNetFromJS: (assembly, method, dotNetObjectId, argsJson) =>
            dotnet.InvokeDotNet(assembly, method, dotNetObjectId || 0, argsJson),

        sendByteArray: (id, data) => dotnet.ReceiveByteArray(id, data)
    });

    // .NET disposes JS object references through globalThis.DotNet.disposeJSObjectReferenceById
    globalThis.DotNet = DotNet;

    // UnoJSDataStream reads IJSStreamReference data through this, by identifier (it takes the reference as an argument)
    globalThis.ShinyUnoInterop = { getJSDataStreamChunk };
}

// one chunk of the Blob / typed array behind an IJSStreamReference - Blazor's getJSDataStreamChunk. A Uint8Array result
// crosses to .NET as a byte array (sendByteArray), not as JSON.
async function getJSDataStreamChunk(data, position, length) {
    if (data instanceof Blob)
        return new Uint8Array(await data.slice(position, position + length).arrayBuffer());

    const count = Math.max(0, Math.min(length, data.byteLength - position));
    return new Uint8Array(data.buffer, data.byteOffset + position, count);
}

// DotNetStreamReference arguments: UnoJSRuntime.TransmitStreamAsync sends the stream in chunks, then bytesRead 0 to end
// it (or an error message). The first chunk hands the dispatcher the ReadableStream its DotNetStream argument waits on.
const dotNetStreams = new Map();

export function receiveDotNetStreamChunk(streamId, data, bytesRead, errorMessage) {
    let controller = dotNetStreams.get(streamId);
    if (!controller) {
        const stream = new ReadableStream({
            start(c) {
                controller = c;
            }
        });
        dotNetStreams.set(streamId, controller);
        dispatcher.supplyDotNetStream(streamId, stream);
    }

    if (errorMessage) {
        controller.error(new Error(errorMessage));
        dotNetStreams.delete(streamId);
    }
    else if (bytesRead === 0) {
        controller.close();
        dotNetStreams.delete(streamId);
    }
    else {
        // the marshaller hands JS its own copy of the pooled buffer, so it can be queued as is
        controller.enqueue(data.length === bytesRead ? data : data.subarray(0, bytesRead));
    }
}

export function invokeJS(identifier, argsJson, resultType, targetInstanceId, callType) {
    return dispatcher.invokeJSFromDotNet(identifier, argsJson, resultType, targetInstanceId, callType);
}

export function beginInvokeJS(asyncHandle, identifier, argsJson, resultType, targetInstanceId, callType) {
    dispatcher.beginInvokeJSFromDotNet(asyncHandle, identifier, argsJson, resultType, targetInstanceId, callType);
}

export function endInvokeDotNet(callId, succeeded, resultJsonOrError) {
    dispatcher.endInvokeDotNetFromJS(callId, succeeded, resultJsonOrError);
}

export function receiveByteArray(id, data) {
    dispatcher.receiveByteArray(id, data);
}
