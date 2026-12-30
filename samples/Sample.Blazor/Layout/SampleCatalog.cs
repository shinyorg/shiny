namespace Sample.Blazor.Layout;


// A demo page: what the sidebar and the home page list. Route is a public contract - the docs embed these
// (see CLAUDE.md), so renaming one breaks a docs page.
internal record SampleDemo(string Route, string Title, string Icon, string Description, string Api);

internal record SampleGroup(string Title, string Accent, IReadOnlyList<SampleDemo> Demos);


// Every demo in the sample, in navigation order.
internal static class SampleCatalog
{
    public static IReadOnlyList<SampleGroup> Groups { get; } =
    [
        new("Bluetooth", "blue",
        [
            new("blescan", "BLE Scanner", "bluetooth", "Scan for nearby LE devices, connect, then read, write and subscribe to their characteristics.", "Web Bluetooth")
        ]),
        new("Notifications", "violet",
        [
            new("push", "Push", "bell", "Subscribe to Web Push through a service worker and inspect the subscription it returns.", "Push API")
        ]),
        new("Background Work", "teal",
        [
            new("httptransfers", "HTTP Transfers", "transfer", "Queue downloads and uploads that keep going through Service Worker Background Sync.", "Background Sync")
        ]),
        new("Location", "green",
        [
            new("gps", "GPS", "pin", "Live position readings from the browser, plus reverse geocoding through OpenStreetMap.", "Geolocation")
        ]),
        new("Devices & Peripherals", "amber",
        [
            new("printing", "Printing", "printer", "Print ESC/POS receipts over Web Bluetooth, Web Serial or WebUSB, or through the OS print dialog.", "Web Serial · WebUSB"),
            new("screenrecorder", "Screen Recorder", "record", "Record a screen, window or tab to a video file, with the microphone and tab audio.", "Screen Capture")
        ]),
        new("Device", "rose",
        [
            new("battery", "Battery", "battery", "Charge level and charging state, updated live as they change.", "Battery Status"),
            new("connectivity", "Connectivity", "wifi", "Online state, connection type and whether the connection is metered.", "Network Information")
        ])
    ];
}
