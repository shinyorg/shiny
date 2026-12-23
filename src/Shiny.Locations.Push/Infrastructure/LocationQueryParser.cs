using System;
using System.Collections.Generic;
using System.Linq;

namespace Shiny.Locations.Infrastructure;


/// <summary>Reads a location query out of a push's top-level string values (an FCM data map, or APNs userInfo).</summary>
static class LocationQueryParser
{
    /// <summary>True when the push carries <c>shinyLocationQueryId</c> - it is a location query, valid or not.</summary>
    public static bool IsLocationQuery(IEnumerable<KeyValuePair<string, string>> data)
        => data.Any(x => x.Key == LocationPushWire.QueryIdKey);


    /// <summary>
    /// Returns true when the push is a location query. <paramref name="query"/> is null when it is one but cannot be
    /// answered: an empty id, or no absolute reply URL in the push and no <paramref name="defaultReplyUri"/>.
    /// </summary>
    public static bool TryParse(IEnumerable<KeyValuePair<string, string>> data, Uri? defaultReplyUri, out LocationQuery? query)
    {
        query = null;
        var values = data.ToList();
        var queryId = values.FirstOrDefault(x => x.Key == LocationPushWire.QueryIdKey).Value;
        if (queryId == null)
            return false;

        var rawReply = values.FirstOrDefault(x => x.Key == LocationPushWire.ReplyUriKey).Value;
        var replyUri = ToReplyUri(rawReply) ?? defaultReplyUri;

        if (!String.IsNullOrWhiteSpace(queryId) && replyUri != null)
        {
            var extra = values
                .Where(x => x.Key != LocationPushWire.QueryIdKey && x.Key != LocationPushWire.ReplyUriKey && x.Key != LocationPushWire.ApsKey)
                .Where(x => x.Value != null)
                .GroupBy(x => x.Key)
                .ToDictionary(x => x.Key, x => x.First().Value);

            query = new LocationQuery(queryId, replyUri, extra);
        }
        return true;
    }


    // the reply URL is opaque (server-signed) - it is only checked for being an absolute http(s) URL, never rewritten
    static Uri? ToReplyUri(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri))
            return null;

        return uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp ? uri : null;
    }
}
