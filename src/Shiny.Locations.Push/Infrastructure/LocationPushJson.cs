using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// The reply body - <c>POST {replyUri}</c>. Every key is always written; the numbers and timestamp are null when
/// there is no fix. The property order is the documented contract order.
/// </summary>
sealed class LocationReplyBody
{
    public string QueryId { get; set; } = "";
    public string Outcome { get; set; } = "";
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public double? HorizontalAccuracy { get; set; }
    public double? Altitude { get; set; }
    public double? VerticalAccuracy { get; set; }
    public double? Speed { get; set; }
    public double? Course { get; set; }
    public string? Timestamp { get; set; }
    public string Platform { get; set; } = "";
}


/// <summary>A fix as stored in a queued record.</summary>
sealed class LocationFixLine
{
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public double HorizontalAccuracy { get; set; }
    public double? Altitude { get; set; }
    public double? VerticalAccuracy { get; set; }
    public double? Speed { get; set; }
    public double? Course { get; set; }
    public string? Timestamp { get; set; }
}


/// <summary>One line of queue.jsonl / recent.jsonl - also written by the iOS extension.</summary>
sealed class LocationQueryRecordLine
{
    public string? QueryId { get; set; }
    public string? ReplyUri { get; set; }
    public Dictionary<string, string>? Data { get; set; }
    public string? Outcome { get; set; }
    public LocationFixLine? Fix { get; set; }
    public string? At { get; set; }
    public bool Delivered { get; set; }
    public string? Platform { get; set; }
}


/// <summary>config.json in the app group, written by the app and read by the iOS extension.</summary>
sealed class LocationPushConfigFile
{
    public string Accuracy { get; set; } = "best";
    public double TimeoutSeconds { get; set; } = 10;
    public string? DefaultReplyUri { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
}


[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    PropertyNameCaseInsensitive = true
)]
[JsonSerializable(typeof(LocationReplyBody))]
[JsonSerializable(typeof(LocationQueryRecordLine))]
[JsonSerializable(typeof(LocationPushConfigFile))]
[JsonSerializable(typeof(Dictionary<string, string>))]
partial class LocationPushJsonContext : JsonSerializerContext;
