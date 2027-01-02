using Shiny.TrimTests;

// A tiny runner rather than xunit: a test framework discovers tests by reflection, which is exactly what a trimmed
// app can't rely on. Each scenario calls only the public API an app would, so the trimmer keeps no more of the
// library than a real app's build would.
TrimTest[] tests =
[
    .. GamepadTests.All,
    .. GpsTests.All,
    .. BleTests.All,
    .. PushTests.All,
    .. HttpTransferTests.All,
    .. PrinterTests.All,
    .. ScreenRecorderTests.All,
    .. CoreConnectivityTests.All,
    .. CoreScreenTests.All
];

// each argument is a name filter; a test runs when it matches any of them (or there are none)
var filters = args;
var failed = 0;
var ran = 0;

foreach (var test in tests.Where(x => filters.Length == 0 || filters.Any(f => x.Name.Contains(f, StringComparison.OrdinalIgnoreCase))))
{
    ran++;
    try
    {
        await test.Run().WaitAsync(TimeSpan.FromSeconds(30));
        Console.WriteLine($"  PASS  {test.Name}");
    }
    catch (Exception ex)
    {
        failed++;
        Console.WriteLine($"  FAIL  {test.Name}");
        Console.WriteLine($"        {ex.GetType().Name}: {ex.Message}");
        if (ex.InnerException != null)
            Console.WriteLine($"        {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
    }
}

Console.WriteLine();
var mode = System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported ? "trimmed" : "native AOT";
Console.WriteLine($"{ran - failed}/{ran} passed ({mode})");
return failed == 0 && ran > 0 ? 0 : 1;
