namespace Sample.Shared.Maui.Pages.Locations;


[ShellMap<LocationPushPage>("locationpush")]
public partial class LocationPushViewModel(ILocationPushManager manager) : ObservableObject, IPageLifecycleAware
{
    [ObservableProperty] string status = "Not registered";
    [ObservableProperty] string access = "Unknown";
    [ObservableProperty] string token = string.Empty;
    [ObservableProperty] string platform = string.Empty;
    [ObservableProperty] string capabilities = string.Empty;
    [ObservableProperty] IReadOnlyList<LocationQueryRecordViewModel> queries = [];


    public void OnAppearing()
    {
        this.Show(manager.CurrentRegistration);
        this.LoadQueries();
    }

    public void OnDisappearing() { }


    [RelayCommand]
    async Task RequestAccess()
    {
        var result = await manager.RequestAccess();
        this.Access = result.ToString();
    }


    [RelayCommand]
    async Task Register()
    {
        try
        {
            this.Show(await manager.Register());
        }
        catch (Exception ex)
        {
            // iOS needs Apple's com.apple.developer.location.push entitlement - see Sample.Maui.csproj (ShinyLocationPushSample)
            this.Status = ex.Message;
        }
    }


    [RelayCommand]
    async Task Unregister()
    {
        await manager.Unregister();
        this.Show(null);
    }


    [RelayCommand]
    async Task CopyToken()
    {
        if (string.IsNullOrWhiteSpace(this.Token))
        {
            this.Status = "No token to copy";
            return;
        }
        // what a server needs: the token and the platform it belongs to
        await Clipboard.Default.SetTextAsync($"{this.Platform}:{this.Token}");
        this.Status = "Copied platform:token to the clipboard";
    }


    [RelayCommand]
    void LoadQueries() => this.Queries = manager
        .GetRecentQueries()
        .Select(x => new LocationQueryRecordViewModel(x))
        .ToList();


    void Show(LocationPushRegistration? registration)
    {
        this.Status = registration == null ? "Not registered" : "Registered";
        this.Token = registration?.Token ?? string.Empty;
        this.Platform = registration?.Platform.ToString() ?? string.Empty;
        this.Capabilities = registration?.Capabilities.ToString() ?? string.Empty;
    }
}


public class LocationQueryRecordViewModel(LocationQueryRecord record)
{
    public string Title => $"{record.Outcome} - {record.Query.QueryId}";
    public string Detail => record.Fix == null
        ? $"{record.At.ToLocalTime():g} · {(record.Delivered ? "delivered" : "NOT delivered")}"
        : $"{record.At.ToLocalTime():g} · {record.Fix.Latitude:F5}, {record.Fix.Longitude:F5} ±{record.Fix.HorizontalAccuracy:F0}m · {(record.Delivered ? "delivered" : "NOT delivered")}";
}
