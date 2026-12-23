using Shiny.Infrastructure;

namespace Sample.Shared.Maui.Pages.Device;

[ShellMap<BatteryPage>("battery")]
public partial class BatteryViewModel(Shiny.Power.IBattery battery, Shiny.Power.IThermalMonitor thermal, IDispatcher dispatcher) : ObservableObject, IPageLifecycleAware
{
    [ObservableProperty] string status = "Unknown";
    [ObservableProperty] double level;
    [ObservableProperty] string thermalState = "Unknown";
    [ObservableProperty] bool isThrottled;

    public ObservableCollection<BatteryHistoryEntry> History { get; } = new();

    public void OnAppearing()
    {
        this.Status = battery.Status.ToString();
        this.Level = battery.Level;
        this.AddHistory(battery.Status.ToString(), battery.Level);

        this.ReadThermal();

        battery.Changed += this.OnChanged;
        thermal.Changed += this.OnThermalChanged;
    }

    public void OnDisappearing()
    {
        battery.Changed -= this.OnChanged;
        thermal.Changed -= this.OnThermalChanged;
        this.History.Clear();
    }

    void OnChanged(object? sender, EventArgs e)
    {
        dispatcher.DispatchAsync(() =>
        {
            this.Status = battery.Status.ToString();
            this.Level = battery.Level;
            this.AddHistory(battery.Status.ToString(), battery.Level);
        });
    }

    void OnThermalChanged(object? sender, EventArgs e) => dispatcher.DispatchAsync(() =>
    {
        this.ReadThermal();
        this.AddHistory($"Thermal: {thermal.State}", battery.Level);
    });

    void ReadThermal()
    {
        // IsThrottled = Serious or Critical: the point at which optional work (sync, prefetch, effects) should back off
        this.ThermalState = thermal.State.ToString();
        this.IsThrottled = thermal.IsThrottled();
    }

    [RelayCommand]
    void ClearHistory() => this.History.Clear();

    void AddHistory(string status, double level)
    {
        this.History.Insert(0, new BatteryHistoryEntry(DateTime.Now, status, level));
        while (this.History.Count > 100)
            this.History.RemoveAt(this.History.Count - 1);
    }
}

public record BatteryHistoryEntry(DateTime Timestamp, string Status, double Level);
