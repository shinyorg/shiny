using System;
using System.Reactive.Subjects;
using System.Text.Json;
using Microsoft.JSInterop;

namespace Shiny.BluetoothLE;


public class ScanCallback : IDisposable
{
    readonly Subject<JsScanResult> subject = new();

    public IObservable<JsScanResult> WhenScanResult() => this.subject;

    /// <summary>Called from JavaScript for each advertisement, with a <see cref="JsScanResult"/> as JSON.</summary>
    /// <remarks>
    /// JsonElement rather than JsScanResult: JSInterop would deserialize a typed parameter by reflection, which
    /// loses nested types in a trimmed publish. <see cref="BrowserBleJsonContext"/> reads it instead.
    /// </remarks>
    [JSInvokable("OnScan")]
    public void OnScan(JsonElement result)
    {
        var parsed = result.Deserialize(BrowserBleJsonContext.Default.JsScanResult);
        if (parsed != null)
            this.subject.OnNext(parsed);
    }

    public void Dispose()
        => this.subject.Dispose();
}
