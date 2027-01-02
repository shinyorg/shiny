using System.Text.Json.Serialization;

namespace Shiny.Infrastructure;


// The browser monitors' JS payloads are read through this rather than by JSInterop's reflection: an app that turns
// reflection-based System.Text.Json off (JsonSerializerIsReflectionEnabledByDefault=false, the trimmed WebAssembly
// default outside Blazor) has no metadata for JsScreen / JsPosture, and the read threw. JSInterop's own options:
// camelCase names, read case-insensitively.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(JsScreen))]
[JsonSerializable(typeof(JsPosture))]
partial class BrowserCoreJsonContext : JsonSerializerContext;
