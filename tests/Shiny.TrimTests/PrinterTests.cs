using System.Text.Json;
using Shiny.Printers.Blazor;

namespace Shiny.TrimTests;


static class PrinterTests
{
    public static TrimTest[] All =>
    [
        new("Printers: a Web Bluetooth request sends its profiles and connects", RequestBluetooth),
        new("Printers: a WebUSB request sends its filters", RequestUsb),
        new("Printers: browser support is read", GetSupport)
    ];


    static FakeJSRuntime CreateJs() => new FakeJSRuntime()
        .HandleImport()
        .Handle("getSupport", """{"bluetooth":true,"serial":false,"usb":true,"secureContext":true}""")
        .Handle("requestBluetooth", """{"__jsObjectId":100}""")
        .Handle("requestUsb", """{"__jsObjectId":101}""")
        .Handle("describe", """{"transport":"bluetooth","name":"TM-m30","id":"abc","detail":null}""")
        .Handle("disconnect", (string?)null);


    static async Task RequestBluetooth()
    {
        var js = CreateJs();
        await using var manager = new BrowserPrinterManager(js);
        await using var printer = await manager.RequestBluetooth();

        // args: [config, dotNetRef]
        using var args = JsonDocument.Parse(js.ArgsOf("requestBluetooth")!);
        var config = args.RootElement[0];
        Assert.True(config.TryGetProperty("profiles", out var profiles) && profiles.GetArrayLength() > 0, $"profiles missing from {config}");
        Assert.True(profiles[0].TryGetProperty("service", out var service) && service.GetString()?.Length > 0, $"profile service missing from {profiles[0]}");
        Assert.True(config.TryGetProperty("chunkSize", out _), $"chunkSize missing from {config}");
    }


    static async Task RequestUsb()
    {
        var js = CreateJs();
        await using var manager = new BrowserPrinterManager(js);
        await using var printer = await manager.RequestUsb(new WebUsbPrinterConfig { Filters = [new WebUsbFilter(VendorId: 0x04b8)] });

        using var args = JsonDocument.Parse(js.ArgsOf("requestUsb")!);
        var filters = args.RootElement[0].GetProperty("filters");
        Assert.Equal(0x04b8, filters[0].GetProperty("vendorId").GetInt32(), "vendor id");
    }


    static async Task GetSupport()
    {
        await using var manager = new BrowserPrinterManager(CreateJs());
        var support = await manager.GetSupport();
        Assert.True(support.Bluetooth && support.Usb && !support.Serial, $"support was {support}");
    }
}
