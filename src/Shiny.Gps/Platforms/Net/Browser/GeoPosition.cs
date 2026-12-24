using System.Text.Json.Serialization;

namespace Shiny.Locations.Blazor;


public class GeoPosition
{
    [JsonPropertyName("latitude")]
    public double Latitude { get; set; }

    [JsonPropertyName("longitude")]
    public double Longitude { get; set; }

    [JsonPropertyName("altitudeAccuracy")]
    public double? AltitudeAccuracy { get; set; }

    [JsonPropertyName("timestamp")]
    public long Epoch { get; set; }

    [JsonPropertyName("accuracy")]
    public double? RawAccuracy { get; set; }

    [JsonPropertyName("heading")]
    public double? RawHeading { get; set; }

    [JsonPropertyName("speed")]
    public double? RawSpeed { get; set; }

    [JsonPropertyName("altitude")]
    public double? RawAltitude { get; set; }
}


// JSInterop's own options: camelCase names, read case-insensitively
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GeoPosition))]
partial class GpsBrowserJsonContext : JsonSerializerContext;
