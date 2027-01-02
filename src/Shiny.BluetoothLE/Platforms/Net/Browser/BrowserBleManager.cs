using System;
using System.Collections.Generic;
using System.Linq;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.JSInterop;
using Shiny.BluetoothLE.Infrastructure;

namespace Shiny.BluetoothLE;


/// <summary>
/// An <see cref="IBleManager"/> backed by Web Bluetooth, for Blazor WebAssembly.
/// </summary>
/// <remarks>
/// See <see cref="Scan"/> for the one behavioural difference from the native implementations: no
/// shipping browser enables free-running BLE scanning by default, so a chooser is used instead.
/// </remarks>
public class BrowserBleManager(IJSRuntime jsRuntime) : IBleManager, IAsyncDisposable
{
    IJSObjectReference? jsModule;
    readonly Dictionary<string, BrowserPeripheral> peripherals = new();


    async Task<IJSObjectReference> GetModule()
    {
        this.jsModule ??= await jsRuntime
            .InvokeAsync<IJSObjectReference>("import", "./_content/Shiny.BluetoothLE/ble.js")
            .ConfigureAwait(false);

        return this.jsModule;
    }


    public bool IsScanning { get; private set; }

    public AccessState CurrentAccess => AccessState.Unknown;

    public IPeripheral? GetKnownPeripheral(string peripheralUuid)
        => this.peripherals.Values.FirstOrDefault(x => x.Uuid.Equals(peripheralUuid, StringComparison.InvariantCultureIgnoreCase));

    public IEnumerable<IPeripheral> GetConnectedPeripherals()
        => this.peripherals.Values.Where(x => x.Status == ConnectionState.Connected);

    // The running advertisement scan. StopScan used to only clear IsScanning, leaving the browser's LE scan
    // running and its results flowing into the subscription.
    IDisposable? activeScan;

    public void StopScan()
    {
        var scan = Interlocked.Exchange(ref this.activeScan, null);
        this.IsScanning = false;
        scan?.Dispose();
    }


    /// <summary>
    /// Reports which Web Bluetooth discovery mechanisms this browser offers:
    /// <c>Advertisements</c> is free-running scanning via <c>requestLEScan</c> (Chromium only, and only
    /// behind <c>#enable-experimental-web-platform-features</c>); <c>Chooser</c> is <c>requestDevice</c>,
    /// which is always present. <see cref="Scan"/> picks between them automatically.
    /// </summary>
    public async Task<(bool Advertisements, bool Chooser)> GetScanSupport()
    {
        var module = await this.GetModule().ConfigureAwait(false);
        var result = await ReadScanSupport(module).ConfigureAwait(false);
        return (result.Advertisements, result.Chooser);
    }


    static async Task<JsScanSupport> ReadScanSupport(IJSObjectReference module)
    {
        var json = await module.InvokeAsync<JsonElement>("scanSupport").ConfigureAwait(false);
        return json.Deserialize(BrowserBleJsonContext.Default.JsScanSupport) ?? new JsScanSupport();
    }


    /// <summary>
    /// The peripherals this site was already granted in an earlier visit (<c>navigator.bluetooth.getDevices</c>), so a
    /// saved peripheral can be reconnected after a reload without opening the chooser again. Each is also returned by
    /// <see cref="GetKnownPeripheral"/> afterwards, and reaches the services declared when it was first chosen.
    /// </summary>
    /// <remarks>
    /// Empty where the browser has no <c>getDevices</c> (in Chromium it comes with the new Web Bluetooth permissions
    /// backend, <c>chrome://flags/#enable-web-bluetooth-new-permissions-backend</c>) or no Web Bluetooth at all: the
    /// chooser is then the only way back to a peripheral. A granted peripheral that is out of range is still
    /// returned; connecting to it fails.
    /// </remarks>
    public async Task<IReadOnlyList<IPeripheral>> GetPermittedPeripherals()
    {
        var module = await this.GetModule().ConfigureAwait(false);
        var json = await module.InvokeAsync<JsonElement>("getDevices").ConfigureAwait(false);
        var devices = json.ValueKind == JsonValueKind.Array
            ? json.Deserialize(BrowserBleJsonContext.Default.JsDeviceArray) ?? []
            : [];

        return devices
            .Select(x => (IPeripheral)this.GetOrAddPeripheral(x.DeviceId, x.DeviceName))
            .ToList();
    }


    public IObservable<AccessState> RequestAccess() => ObservableTask.FromAsync(async () =>
    {
        var module = await this.GetModule().ConfigureAwait(false);
        var result = await module.InvokeAsync<string>("requestAccess").ConfigureAwait(false);
        return result switch
        {
            "granted" => AccessState.Available,
            "denied" => AccessState.Denied,
            "prompt" => AccessState.Unknown,
            "notsupported" => AccessState.NotSupported,
            _ => AccessState.Unknown
        };
    });


    /// <summary>
    /// Discovers peripherals. Where the browser supports free-running scanning
    /// (<c>navigator.bluetooth.requestLEScan</c>) this behaves like the native implementations: a hot
    /// stream of advertisements until the subscription is disposed.
    /// </summary>
    /// <remarks>
    /// Otherwise it falls back to the Web Bluetooth chooser, which changes the semantics in ways callers
    /// must plan for:
    /// <list type="bullet">
    /// <item>It must be subscribed from a user gesture (a click handler), or the browser rejects it.</item>
    /// <item>It emits at most one peripheral - the one the user picked - and then completes.</item>
    /// <item>Dismissing the chooser completes the sequence without emitting.</item>
    /// <item><see cref="ScanResult.Rssi"/> is 0; the chooser reports no signal strength.</item>
    /// <item>
    /// Only services listed in <paramref name="scanConfig"/> are reachable afterwards. Web Bluetooth
    /// permits access solely to UUIDs declared up front, so pass every service you intend to use.
    /// </item>
    /// </list>
    /// </remarks>
    public IObservable<ScanResult> Scan(ScanConfig? scanConfig = null) => Observable.Create<ScanResult>(async ob =>
    {
        if (this.IsScanning)
            throw new InvalidOperationException("There is already an existing scan");

        var module = await this.GetModule().ConfigureAwait(false);
        var support = await ReadScanSupport(module).ConfigureAwait(false);

        this.IsScanning = true;

        if (!support.Advertisements)
        {
            if (!support.Chooser)
            {
                this.IsScanning = false;
                throw new NotSupportedException("Web Bluetooth is not available in this browser.");
            }

            return await this.ScanWithChooser(module, scanConfig, ob).ConfigureAwait(false);
        }

        return this.ScanAdvertisements(module, ob);
    });


    async Task<IDisposable> ScanWithChooser(IJSObjectReference module, ScanConfig? scanConfig, IObserver<ScanResult> ob)
    {
        try
        {
            var uuids = scanConfig?.ServiceUuids ?? [];
            // (object): a string[] passed as the params object[] was the argument list itself, so ble.js received the
            // first UUID as a string instead of the array and threw on .map - every filtered chooser scan failed
            var json = await module.InvokeAsync<JsonElement>("requestDevice", (object)uuids).ConfigureAwait(false);
            var result = json.ValueKind == JsonValueKind.Object
                ? json.Deserialize(BrowserBleJsonContext.Default.JsScanResult)
                : null;

            // null means the user dismissed the chooser - complete quietly rather than erroring.
            if (result is not null)
                ob.OnNext(this.ToScanResult(result));

            ob.OnCompleted();
        }
        catch (Exception ex)
        {
            ob.OnError(ex);
        }
        finally
        {
            this.IsScanning = false;
        }

        return Disposable.Empty;
    }


    IDisposable ScanAdvertisements(IJSObjectReference module, IObserver<ScanResult> ob)
    {
        var callback = new ScanCallback();
        var dotNetRef = DotNetObjectReference.Create(callback);

        var disp = new CompositeDisposable(
            callback,
            dotNetRef,
            callback
                .WhenScanResult()
                .Subscribe(x => ob.OnNext(this.ToScanResult(x)))
        );

        _ = Task.Run(async () =>
        {
            try
            {
                await module.InvokeVoidAsync("startScan", dotNetRef).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                ob.OnError(ex);
            }
        });

        var scan = new CompositeDisposable(disp, Disposable.Create(() =>
        {
            this.IsScanning = false;
            _ = Task.Run(async () =>
            {
                try
                {
                    await module.InvokeVoidAsync("stopScan").ConfigureAwait(false);
                }
                catch
                {
                    // best effort cleanup
                }
            });
        }));
        this.activeScan = scan;

        // StopScan and the subscription's dispose both end up here - CompositeDisposable runs it once
        return Disposable.Create(() =>
        {
            Interlocked.CompareExchange(ref this.activeScan, null, scan);
            scan.Dispose();
        });
    }


    ScanResult ToScanResult(JsScanResult result)
        => new(this.GetOrAddPeripheral(result.DeviceId, result.DeviceName), result.Rssi, new BrowserAdvertisementData(result));


    BrowserPeripheral GetOrAddPeripheral(string deviceId, string? deviceName)
    {
        if (!this.peripherals.TryGetValue(deviceId, out var peripheral))
        {
            peripheral = new BrowserPeripheral(this.GetModule, deviceId, deviceName);
            this.peripherals[deviceId] = peripheral;
        }
        return peripheral;
    }


    public async ValueTask DisposeAsync()
    {
        foreach (var peripheral in this.peripherals.Values)
            await peripheral.DisposeAsync().ConfigureAwait(false);

        this.peripherals.Clear();

        if (this.jsModule != null)
        {
            try
            {
                await this.jsModule.DisposeAsync().ConfigureAwait(false);
            }
            catch (JSDisconnectedException)
            {
            }

            this.jsModule = null;
        }
    }
}
