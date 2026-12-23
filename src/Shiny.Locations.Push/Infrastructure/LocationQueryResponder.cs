using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// Answers one query on a platform where C# runs when it arrives (Android): refusal and permission checks, one fix
/// within the timeout, the reply POST, and the record. The iOS extension does the same in Swift.
/// </summary>
sealed class LocationQueryResponder(
    LocationPushConfig config,
    LocationPushPlatform platform,
    LocationQueryStore store,
    HttpClient http,
    ILogger logger
)
{
    /// <summary>How long the reply POST may take.</summary>
    public static TimeSpan ReplyTimeout { get; } = TimeSpan.FromSeconds(8);


    public async Task<LocationQueryRecord> Respond(
        LocationQuery query,
        bool registered,
        IEnumerable<ILocationPushDelegate> delegates,
        Func<bool> hasPermission,
        Func<CancellationToken, Task<LocationFix?>> getFix,
        IReadOnlyDictionary<string, string>? headers
    )
    {
        var outcome = LocationQueryOutcome.Denied;
        LocationFix? fix = null;

        if (!registered)
            logger.LogInformation("Location query {QueryId} arrived while unregistered - answering denied", query.QueryId);

        else if (!await this.IsAccepted(query, delegates).ConfigureAwait(false))
            logger.LogInformation("Location query {QueryId} refused by a delegate", query.QueryId);

        else if (!hasPermission())
            logger.LogWarning("Location query {QueryId}: background location permission is missing - answering denied", query.QueryId);

        else
            (outcome, fix) = await this.GetFix(getFix).ConfigureAwait(false);

        var delivered = await this.Send(query, outcome, fix, headers).ConfigureAwait(false);
        var record = new LocationQueryRecord(query, outcome, fix, DateTimeOffset.UtcNow, delivered);
        store.Enqueue(record, platform);
        return record;
    }


    async Task<bool> IsAccepted(LocationQuery query, IEnumerable<ILocationPushDelegate> delegates)
    {
        var results = await Task.WhenAll(delegates.Select(async x =>
        {
            try
            {
                return await x.OnQuery(query).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // a broken delegate doesn't silence the device - the query is still answered
                logger.LogError(ex, "ILocationPushDelegate.OnQuery failed in {Type}", x.GetType().FullName);
                return true;
            }
        })).ConfigureAwait(false);

        return results.All(x => x);
    }


    async Task<(LocationQueryOutcome, LocationFix?)> GetFix(Func<CancellationToken, Task<LocationFix?>> getFix)
    {
        using var cts = new CancellationTokenSource(config.Timeout);
        LocationFix? fix = null;
        var timedOut = false;
        try
        {
            // WaitAsync as well: a platform call that ignores the token still can't hold the reply past the timeout
            fix = await getFix(cts.Token).WaitAsync(config.Timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            timedOut = true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            timedOut = true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not get a location fix");
        }
        return (LocationPushWire.Resolve(true, fix, timedOut), fix);
    }


    async Task<bool> Send(LocationQuery query, LocationQueryOutcome outcome, LocationFix? fix, IReadOnlyDictionary<string, string>? headers)
    {
        try
        {
            var body = LocationReplies.Create(query.QueryId, outcome, fix, platform);
            using var request = CreateRequest(query.ReplyUri, body, headers);
            using var cts = new CancellationTokenSource(ReplyTimeout);
            using var response = await http.SendAsync(request, cts.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                logger.LogWarning("Location query {QueryId}: the reply endpoint answered {Status}", query.QueryId, (int)response.StatusCode);

            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Location query {QueryId}: the reply could not be sent", query.QueryId);
            return false;
        }
    }


    /// <summary>The reply request: <c>POST {replyUri}</c>, <c>Content-Type: application/json</c>, plus the static headers.</summary>
    public static HttpRequestMessage CreateRequest(Uri replyUri, LocationReplyBody body, IReadOnlyDictionary<string, string>? headers)
    {
        var content = new ByteArrayContent(LocationReplies.Serialize(body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var request = new HttpRequestMessage(HttpMethod.Post, replyUri) { Content = content };
        foreach (var header in headers ?? new Dictionary<string, string>(0))
            request.Headers.TryAddWithoutValidation(header.Key, header.Value);

        return request;
    }
}
