using Shiny.Infrastructure;

namespace Sample.Shared.Maui.Pages.Device;

[ShellMap<ConnectivityPage>("connectivity")]
public partial class ConnectivityViewModel(
    Shiny.Net.IConnectivity connectivity,
    IDispatcher dispatcher
) : ObservableObject, IPageLifecycleAware
{
    [ObservableProperty] string access = "Unknown";
    [ObservableProperty] string connectionTypes = "Unknown";
    [ObservableProperty] bool isMetered;

    public ObservableCollection<ConnectivityHistoryEntry> History { get; } = new();

    public void OnAppearing()
    {
        this.Access = connectivity.Access.ToString();
        this.ConnectionTypes = connectivity.ConnectionTypes.ToString();
        this.IsMetered = connectivity.IsMetered;
        this.AddHistory(this.Access, this.ConnectionTypes, this.IsMetered);

        connectivity.Changed += this.OnChanged;
    }

    public void OnDisappearing()
    {
        connectivity.Changed -= this.OnChanged;
        this.History.Clear();
    }

    void OnChanged(object? sender, EventArgs e)
    {
        dispatcher.DispatchAsync(() =>
        {
            var access = connectivity.Access.ToString();
            var types = connectivity.ConnectionTypes.ToString();
            var metered = connectivity.IsMetered;
            this.Access = access;
            this.ConnectionTypes = types;
            this.IsMetered = metered;
            this.AddHistory(access, types, metered);
        });
    }

    [RelayCommand]
    void ClearHistory() => this.History.Clear();

    void AddHistory(string access, string connectionTypes, bool metered)
    {
        this.History.Insert(0, new ConnectivityHistoryEntry(DateTime.Now, access, connectionTypes, metered ? "Metered" : "Unmetered"));
        while (this.History.Count > 100)
            this.History.RemoveAt(this.History.Count - 1);
    }
}

public record ConnectivityHistoryEntry(DateTime Timestamp, string Access, string ConnectionTypes, string Cost);
