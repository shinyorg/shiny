using Sample.Shared.Maui.Delegates;
using Sample.Shared.Maui.Services;

namespace Sample.Shared.Maui.Pages.Locations;

[ShellMap<VisitsPage>("visits")]
public partial class VisitsViewModel(IVisitManager manager, IEventStore events) : ObservableObject, IPageLifecycleAware
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleText))]
    bool isStarted;

    [ObservableProperty] string status = string.Empty;

    public string ToggleText => this.IsStarted ? "Stop Visit Monitoring" : "Start Visit Monitoring";

    // iOS / Mac Catalyst use CoreLocation visit monitoring; Android detects dwells from a low-power, batched
    // location stream (VisitOptions: 100 m for 5 minutes by default)
    public string PlatformNote => OperatingSystem.IsAndroid()
        ? "Android: a visit is reported once you stay within 100 m for 5 minutes."
        : "iOS: CoreLocation reports visits when it is confident you stayed somewhere - expect minutes of delay.";

    public ObservableCollection<EventRecord> Visits { get; } = new();

    public void OnAppearing()
    {
        this.IsStarted = manager.IsStarted;
        _ = this.Load();
    }

    public void OnDisappearing() { }

    [RelayCommand]
    async Task Toggle()
    {
        try
        {
            if (this.IsStarted)
            {
                await manager.Stop();
                this.IsStarted = false;
                this.Status = "Stopped";
                return;
            }

            // visits need "always" location access - they are delivered with the app in the background or terminated
            var access = await manager.RequestAccess();
            if (access != AccessState.Available)
            {
                this.Status = $"Access: {access}";
                return;
            }

            await manager.Start();
            this.IsStarted = true;
            this.Status = "Monitoring - visits appear below (and on the Events page)";
        }
        catch (Exception ex)
        {
            this.Status = "Error: " + ex.Message;
        }
    }

    [RelayCommand]
    async Task Load()
    {
        var records = await events.GetAll(SampleVisitDelegate.Category, limit: 50);
        this.Visits.Clear();
        foreach (var record in records)
            this.Visits.Add(record);
    }
}
