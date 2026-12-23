using Microsoft.Extensions.Logging;
using Sample.Shared.Maui.Services;

namespace Sample.Shared.Maui.Delegates;


public class SampleLocationPushDelegate(
    ILogger<SampleLocationPushDelegate> logger,
    IEventStore events
) : ILocationPushDelegate
{
    public Task OnTokenChanged(LocationPushRegistration registration)
    {
        // a real app sends registration.Token + Platform to its server here
        logger.LogInformation("Location Push Token: {Platform} {Token}", registration.Platform, registration.Token);
        return events.Add("Location Push", "Token Changed", new Dictionary<string, string?>
        {
            ["Platform"] = registration.Platform.ToString(),
            ["Capabilities"] = registration.Capabilities.ToString(),
            ["Token"] = registration.Token
        });
    }


    // Android only - iOS answers from the extension without running the app. Every query is accepted here.
    public async Task<bool> OnQuery(LocationQuery query)
    {
        logger.LogInformation("Location Query: {QueryId}", query.QueryId);
        var metadata = new Dictionary<string, string?> { ["QueryId"] = query.QueryId };
        foreach (var item in query.Data)
            metadata[$"data.{item.Key}"] = item.Value;

        await events.Add("Location Push", "Query", metadata);
        return true;
    }


    public Task OnReplied(LocationQueryRecord record)
    {
        logger.LogInformation("Location Query {QueryId} answered {Outcome}", record.Query.QueryId, record.Outcome);
        return events.Add("Location Push", "Replied", new Dictionary<string, string?>
        {
            ["QueryId"] = record.Query.QueryId,
            ["Outcome"] = record.Outcome.ToString(),
            ["Delivered"] = record.Delivered.ToString(),
            ["Latitude"] = record.Fix?.Latitude.ToString(),
            ["Longitude"] = record.Fix?.Longitude.ToString(),
            ["Accuracy"] = record.Fix?.HorizontalAccuracy.ToString()
        });
    }
}
