# Bug-fix round 2 - hosting-build-browser

Rows owned by other agents and not touched here: printing (both rows), BrowserPeripheral/BLE (both rows), push.js/push-sw.js, the screen recorder picker cancel, GPS `OnReading`, Gamepad `DotNetObjectReference`, NFC session leak.

## Items

| scan item | status | files | what changed |
|---|---|---|---|
| medium - `UnoJSRuntime` has no `ReadJSDataAsStreamAsync` / `TransmitStreamAsync` | fixed | `src/Shiny.Hosting.Uno.WebAssembly/Infrastructure/UnoJSRuntime.cs`, `UnoJSDataStream.cs` (new), `UnoJSInterop.cs`, `wwwroot/shiny-uno-interop.js`, `Shiny.Hosting.Uno.WebAssembly.csproj` (InternalsVisibleTo), `tests/Shiny.Hosting.Uno.WebAssembly.Tests` (new), `Shiny.slnx` | `ReadJSDataAsStreamAsync` now returns `UnoJSDataStream`, a pull stream like Blazor WebAssembly's `PullFromJSDataStream`: each `ReadAsync` calls `ShinyUnoInterop.getJSDataStreamChunk(reference, offset, count)` (up to 1 MB). The script slices the Blob or typed array and returns a `Uint8Array`, which comes back over the existing `sendByteArray` → `ReceiveByteArray` path. `TransmitStreamAsync` (a .NET stream passed to JS as `DotNetStreamReference`) sends 32 KB chunks through a new `[JSImport] receiveDotNetStreamChunk`. That builds a `ReadableStream` and hands it to the dispatcher's `supplyDotNetStream`, which is the same scheme as Blazor's `receiveWebAssemblyDotNetDataStream`. This fixes `BlazorScreenRecordingResult.OpenRead()` on Uno WASM. |
| low - `deploy-blazor-sample.yml` filters on `src/**/*.Blazor/**` | fixed | `.github/workflows/deploy-blazor-sample.yml` | The trigger now covers `src/**/Platforms/Net/Browser/**`, `src/Shiny.Printers/Browser/**` (Printers keeps its browser code there) and `src/**/wwwroot/**`, plus the sample. A comment says that changes to shared net11.0 code need a manual run. |
| low - CI regenerates the LiveActivities `.xcodeproj` with xcodegen but release builds the committed one | fixed | `.github/workflows/release.yml`, `.github/workflows/ci.yml` (comment only) | release.yml now runs the same three steps as CI after selecting Xcode: install xcodegen, `xcodegen generate`, and the widget-template compile check. Both workflows therefore build from a freshly generated project. I didn't add a "fail if the committed project differs" check: xcodegen output changes between brew versions, so that check would fail for reasons unrelated to the change. Toolchain pins are unchanged and still match. |

## Release notes

#### Uno Platform Hosting (or whichever heading `Shiny.Hosting.Uno` notes use)
- type=fix platform=WebAssembly: On Uno's WebAssembly head, reading a JS stream (`IJSStreamReference.OpenReadStreamAsync`, so `BlazorScreenRecordingResult.OpenRead()` too) threw `NotSupportedException`. The data now streams in from the browser in chunks, and a `DotNetStreamReference` passed to JS reaches it as a stream.

The workflow changes are CI/build only, so they get no release note.

## Docs changes

- `src/content/docs/client/core/uno.mdx` (the Uno hosting page): if it lists what `UseShinyWebAssembly()`'s `IJSRuntime` supports, add JS → .NET streams (`IJSStreamReference`) and .NET → JS streams (`DotNetStreamReference`). Screen recording read-back (`OpenRead`) now works on Uno WASM. If the page doesn't list capabilities, nothing needs to change.

## Build / test results

- `dotnet build src/Shiny.Hosting.Uno.WebAssembly/Shiny.Hosting.Uno.WebAssembly.csproj -c Release`: succeeded. A `--no-dependencies` rebuild of the project gives 0 warnings (no IL2xxx/IL3xxx).
- `dotnet test tests/Shiny.Hosting.Uno.WebAssembly.Tests`: 5/5 passed. The tests cover multi-chunk reads with the right reference/offset/count, end of stream, short chunk → `EndOfStreamException`, stream-token cancellation, and synchronous `Read` → `NotSupportedException`.
- Workflow YAML: all three files parse (Ruby YAML). The workflows themselves haven't been run.
- Not verified: no real browser run of the Uno WASM head. The JS halves (`getJSDataStreamChunk`, `receiveDotNetStreamChunk`) follow Blazor's own implementations and the bundled dotnet-js-interop 10.0.0 dispatcher API (`supplyDotNetStream`, the `Uint8Array` → `__byte[]` result path, the `__jsObjectId` reviver unwrapping the Blob). I didn't add a TrimTests scenario: `UnoJSRuntime` needs `JSHost` and can't be constructed outside a browser, and pulling Uno into the trimmed console app would also bring in packages that the module scenarios don't use. The only type crossing the interop in the new code is `byte[]`, through JSInterop's own `ByteArrayJsonConverter`, which is exactly what Blazor's `PullFromJSDataStream` does.
