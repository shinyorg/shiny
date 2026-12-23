using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Shiny.Locations.Infrastructure;


/// <summary>Builds reply bodies and converts records to and from their queue lines.</summary>
static class LocationReplies
{
    /// <summary>The reply for a query. A fix is only sent with <see cref="LocationQueryOutcome.Ok"/>.</summary>
    public static LocationReplyBody Create(string queryId, LocationQueryOutcome outcome, LocationFix? fix, LocationPushPlatform platform)
    {
        if (outcome == LocationQueryOutcome.Ok && fix == null)
            throw new ArgumentException("An ok reply needs a fix", nameof(fix));

        var sent = outcome == LocationQueryOutcome.Ok ? fix : null;
        return new LocationReplyBody
        {
            QueryId = queryId,
            Outcome = outcome.ToWire(),
            Latitude = sent?.Latitude,
            Longitude = sent?.Longitude,
            HorizontalAccuracy = sent?.HorizontalAccuracy,
            Altitude = sent?.Altitude,
            VerticalAccuracy = sent?.VerticalAccuracy,
            Speed = sent?.Speed,
            Course = sent?.Course,
            Timestamp = sent == null ? null : LocationPushWire.FormatTimestamp(sent.Timestamp),
            Platform = platform.ToWire()
        };
    }


    public static byte[] Serialize(LocationReplyBody body)
        => JsonSerializer.SerializeToUtf8Bytes(body, LocationPushJsonContext.Default.LocationReplyBody);


    public static string ToLine(LocationQueryRecord record, LocationPushPlatform platform)
    {
        var line = new LocationQueryRecordLine
        {
            QueryId = record.Query.QueryId,
            ReplyUri = record.Query.ReplyUri.OriginalString,
            Data = record.Query.Data.ToDictionary(x => x.Key, x => x.Value),
            Outcome = record.Outcome.ToWire(),
            Fix = record.Fix == null ? null : new LocationFixLine
            {
                Latitude = record.Fix.Latitude,
                Longitude = record.Fix.Longitude,
                HorizontalAccuracy = record.Fix.HorizontalAccuracy,
                Altitude = record.Fix.Altitude,
                VerticalAccuracy = record.Fix.VerticalAccuracy,
                Speed = record.Fix.Speed,
                Course = record.Fix.Course,
                Timestamp = LocationPushWire.FormatTimestamp(record.Fix.Timestamp)
            },
            At = LocationPushWire.FormatTimestamp(record.At),
            Delivered = record.Delivered,
            Platform = platform.ToWire()
        };
        return JsonSerializer.Serialize(line, LocationPushJsonContext.Default.LocationQueryRecordLine);
    }


    /// <summary>Null for a line that is not a complete record (a torn write, an unknown outcome) - it is skipped.</summary>
    public static LocationQueryRecord? FromLine(string json)
    {
        LocationQueryRecordLine? line;
        try
        {
            line = JsonSerializer.Deserialize(json, LocationPushJsonContext.Default.LocationQueryRecordLine);
        }
        catch (JsonException)
        {
            return null;
        }
        if (line?.QueryId == null || !Uri.TryCreate(line.ReplyUri, UriKind.Absolute, out var replyUri))
            return null;

        var outcome = LocationPushWire.ParseOutcome(line.Outcome);
        var at = LocationPushWire.ParseTimestamp(line.At);
        if (outcome == null || at == null)
            return null;

        var fix = ToFix(line.Fix);
        var query = new LocationQuery(line.QueryId, replyUri, line.Data ?? new Dictionary<string, string>(0));
        return new LocationQueryRecord(query, outcome.Value, fix, at.Value, line.Delivered);
    }


    static LocationFix? ToFix(LocationFixLine? line)
    {
        var timestamp = LocationPushWire.ParseTimestamp(line?.Timestamp);
        if (line == null || timestamp == null)
            return null;

        return new LocationFix(
            line.Latitude,
            line.Longitude,
            line.HorizontalAccuracy,
            timestamp.Value,
            line.Altitude,
            line.VerticalAccuracy,
            line.Speed,
            line.Course
        );
    }


    public static LocationPushConfigFile ToConfigFile(LocationPushConfig config, IReadOnlyDictionary<string, string>? headers) => new()
    {
        Accuracy = config.DesiredAccuracy.ToWire(),
        TimeoutSeconds = config.Timeout.TotalSeconds,
        DefaultReplyUri = config.DefaultReplyUri?.OriginalString,
        Headers = headers == null || headers.Count == 0 ? null : headers.ToDictionary(x => x.Key, x => x.Value)
    };


    public static string Serialize(LocationPushConfigFile file)
        => JsonSerializer.Serialize(file, LocationPushJsonContext.Default.LocationPushConfigFile);
}
