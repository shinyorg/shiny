using System.Text.Json;
using System.Text.Json.Serialization;

namespace Shiny.TrimTests;


// The test's own JSON, and the primitives a host's JSRuntime resolves when reflection-based JSON is off (see
// FakeJSRuntime): JSInterop serializes every argument list as object[] and reads results and [JSInvokable] parameters
// by their declared type.
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(double))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(object[]))]
[JsonSerializable(typeof(string[]))]
partial class TrimTestJsonContext : JsonSerializerContext;
