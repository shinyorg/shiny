using Microsoft.Extensions.Logging;
using Sample.Shared.Maui.Services;
using Shiny.Locations;

namespace Sample.Shared.Maui.Delegates;

// Visits arrive in the background (and after the app was terminated), so they are written to the event store and
// the Visits page reads them back from there.
public class SampleVisitDelegate(
    ILogger<SampleVisitDelegate> logger,
    IEventStore events
) : IVisitDelegate
{
    public const string Category = "Visit";

    public Task OnVisit(LocationVisit visit)
    {
        var kind = visit.IsDeparture ? "Departed" : "Arrived";
        logger.LogInformation("Visit {Kind}: {Lat}, {Lng} (±{Accuracy} m)",
            kind, visit.Position.Latitude, visit.Position.Longitude, visit.HorizontalAccuracy);

        return events.Add(
            Category,
            $"{kind} {visit.Position.Latitude:F5}, {visit.Position.Longitude:F5}",
            new Dictionary<string, string?>
            {
                ["Latitude"] = visit.Position.Latitude.ToString("F6"),
                ["Longitude"] = visit.Position.Longitude.ToString("F6"),
                ["HorizontalAccuracy"] = visit.HorizontalAccuracy.ToString("F1"),
                ["Arrival"] = visit.Arrival?.ToString("O"),
                ["Departure"] = visit.Departure?.ToString("O")
            }
        );
    }
}
