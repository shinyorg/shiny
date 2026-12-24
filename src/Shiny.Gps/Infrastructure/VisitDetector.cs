using System;
using System.Collections.Generic;

namespace Shiny.Locations.Infrastructure;


/// <summary>
/// What <see cref="VisitDetector"/> knows between readings. Persisted as JSON on Android, where a batch of
/// locations can wake a fresh process, so it is plain data with public setters.
/// </summary>
internal sealed class VisitDetectorState
{
    /// <summary>True while a candidate place is being tracked.</summary>
    public bool HasCandidate { get; set; }

    /// <summary>Running mean latitude of the readings that fell inside the candidate.</summary>
    public double Latitude { get; set; }

    /// <summary>Running mean longitude of the readings that fell inside the candidate.</summary>
    public double Longitude { get; set; }

    /// <summary>Sum of the horizontal accuracies of those readings (for the mean).</summary>
    public double AccuracySum { get; set; }

    /// <summary>How many readings fell inside the candidate.</summary>
    public int Samples { get; set; }

    /// <summary>Time of the first reading inside the candidate - the arrival time.</summary>
    public DateTimeOffset FirstSeen { get; set; }

    /// <summary>Time of the latest reading inside the candidate - the departure time once it ends.</summary>
    public DateTimeOffset LastSeen { get; set; }

    /// <summary>True once the candidate was reported as an arrival.</summary>
    public bool Arrived { get; set; }

    /// <summary>Time of the newest reading processed; anything at or before it is a duplicate or out of order.</summary>
    public DateTimeOffset? LastProcessed { get; set; }
}


/// <summary>
/// Detects visits from a stream of readings - the managed stand-in for iOS's <c>CLVisit</c> on platforms without
/// one. Compiled on every target and unit-tested on plain .NET.
/// </summary>
/// <remarks>
/// <para>
/// A candidate place starts at the first reading. Each later reading within <see cref="VisitOptions.DwellRadiusMeters"/>
/// of its center joins it (the center is the running mean); once the candidate spans
/// <see cref="VisitOptions.DwellTime"/> it is reported as an arrival.
/// </para>
/// <para>
/// Leaving has hysteresis. Before arrival, any reading outside the radius restarts the candidate there. After
/// arrival, a reading only ends the visit when it is outside the radius by more than its own accuracy - a
/// reading that might still be inside is ignored, so one noisy fix does not split a visit in two. The departure
/// time is the last reading seen inside: the newest moment the device is known to have been there.
/// </para>
/// </remarks>
internal sealed class VisitDetector
{
    readonly VisitOptions options;


    public VisitDetector(VisitOptions options, VisitDetectorState? state = null)
    {
        this.options = options;
        this.State = state ?? new VisitDetectorState();
    }


    public VisitDetectorState State { get; private set; }


    /// <summary>
    /// Feeds one reading. Readings must come oldest first; a reading no newer than the last one processed is
    /// ignored.
    /// </summary>
    /// <returns>
    /// The arrivals and departures this reading causes, oldest first - usually none or one, but a departure can be
    /// followed by the arrival at the new place when <see cref="VisitOptions.DwellTime"/> is zero.
    /// </returns>
    public IReadOnlyList<LocationVisit> Process(GpsReading reading)
    {
        var accuracy = NormalizeAccuracy(reading.PositionAccuracy);
        var usable = accuracy <= this.options.MaxAccuracyMeters &&
                     (this.State.LastProcessed is not { } last || reading.Timestamp > last);

        var results = new List<LocationVisit>(2);
        if (usable)
        {
            this.State.LastProcessed = reading.Timestamp;
            if (this.State.HasCandidate)
                this.ProcessAgainstCandidate(reading, accuracy, results);
            else
                this.StartCandidate(reading, accuracy, results);
        }
        return results;
    }


    /// <summary>Forgets the candidate and everything processed so far.</summary>
    public void Reset() => this.State = new VisitDetectorState();


    void ProcessAgainstCandidate(GpsReading reading, double accuracy, List<LocationVisit> results)
    {
        var center = new Position(this.State.Latitude, this.State.Longitude);
        var distance = center.GetDistanceTo(reading.Position).TotalMeters;

        if (distance <= this.options.DwellRadiusMeters)
        {
            this.Absorb(reading, accuracy, results);
        }
        else if (!this.State.Arrived)
        {
            this.StartCandidate(reading, accuracy, results);
        }
        else if (distance - accuracy > this.options.DwellRadiusMeters)
        {
            // arrived: only a reading that cannot be inside ends the visit - the departure comes first, then
            // (with a zero dwell time) the arrival at the new place
            results.Add(this.CreateVisit(this.State.LastSeen));
            this.StartCandidate(reading, accuracy, results);
        }
    }


    void Absorb(GpsReading reading, double accuracy, List<LocationVisit> results)
    {
        var s = this.State;
        s.Samples++;
        s.Latitude += (reading.Position.Latitude - s.Latitude) / s.Samples;

        // averaged as the shortest signed difference, so readings either side of the antimeridian (179.99 and
        // -179.99) average to 180 rather than 0
        s.Longitude = NormalizeLongitude(s.Longitude + LongitudeDelta(s.Longitude, reading.Position.Longitude) / s.Samples);
        s.AccuracySum += accuracy;
        s.LastSeen = reading.Timestamp;

        if (!s.Arrived && s.LastSeen - s.FirstSeen >= this.options.DwellTime)
        {
            s.Arrived = true;
            results.Add(this.CreateVisit(null));
        }
    }


    void StartCandidate(GpsReading reading, double accuracy, List<LocationVisit> results)
    {
        var lastProcessed = this.State.LastProcessed;
        this.State = new VisitDetectorState
        {
            HasCandidate = true,
            Latitude = reading.Position.Latitude,
            Longitude = reading.Position.Longitude,
            AccuracySum = accuracy,
            Samples = 1,
            FirstSeen = reading.Timestamp,
            LastSeen = reading.Timestamp,
            LastProcessed = lastProcessed
        };

        // a zero dwell time arrives on the first reading
        if (this.options.DwellTime <= TimeSpan.Zero)
        {
            this.State.Arrived = true;
            results.Add(this.CreateVisit(null));
        }
    }


    // the signed difference to - from, in (-180, 180]
    static double LongitudeDelta(double from, double to)
    {
        var delta = (to - from) % 360;
        if (delta > 180)
            delta -= 360;
        else if (delta <= -180)
            delta += 360;

        return delta;
    }


    // into [-180, 180)
    static double NormalizeLongitude(double longitude)
    {
        var lon = (longitude + 180) % 360;
        if (lon < 0)
            lon += 360;

        return lon - 180;
    }


    LocationVisit CreateVisit(DateTimeOffset? departure) => new(
        new Position(this.State.Latitude, this.State.Longitude),
        this.State.AccuracySum / this.State.Samples,
        this.State.FirstSeen,
        departure
    );


    // Android reports 0 when a location has no accuracy; NaN and negatives mean the same
    static double NormalizeAccuracy(double accuracy)
        => Double.IsFinite(accuracy) && accuracy > 0 ? accuracy : 0;
}
