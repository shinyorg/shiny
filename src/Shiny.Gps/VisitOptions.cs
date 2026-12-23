using System;

namespace Shiny.Locations;


/// <summary>
/// Tunes Shiny's own visit detection on Android. iOS, Mac Catalyst and macOS use the OS visit service, which
/// has no settings, so these values are ignored there.
/// </summary>
public class VisitOptions
{
    /// <summary>
    /// How far readings may wander from the place's center and still count as staying there, in meters.
    /// Default 100.
    /// </summary>
    public double DwellRadiusMeters { get; set; } = 100;

    /// <summary>
    /// How long readings must stay within <see cref="DwellRadiusMeters"/> before the stay is reported as an
    /// arrival. Default 5 minutes.
    /// </summary>
    public TimeSpan DwellTime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Readings less accurate than this (in meters) are ignored. Default 250.
    /// </summary>
    public double MaxAccuracyMeters { get; set; } = 250;

    /// <summary>
    /// How often a location is taken. Default 1 minute. Locations come from the balanced-power provider
    /// (Wi-Fi and cell, GPS only when nothing else is available).
    /// </summary>
    public TimeSpan SampleInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long the OS may hold locations back and deliver them as a batch, so the app is woken rarely
    /// (see <see cref="GpsRequest.MaxBatchDelay"/>). Arrivals and departures keep the times the readings were
    /// taken, but may be reported up to this much later. Default 5 minutes; <see cref="TimeSpan.Zero"/> turns
    /// batching off.
    /// </summary>
    public TimeSpan MaxBatchDelay { get; set; } = TimeSpan.FromMinutes(5);
}
