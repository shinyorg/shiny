using System;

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
    /// <returns>An arrival or a departure, or null when this reading changes nothing worth reporting.</returns>
    public LocationVisit? Process(GpsReading reading)
    {
        var accuracy = NormalizeAccuracy(reading.PositionAccuracy);
        var usable = accuracy <= this.options.MaxAccuracyMeters &&
                     (this.State.LastProcessed is not { } last || reading.Timestamp > last);

        LocationVisit? result = null;
        if (usable)
        {
            this.State.LastProcessed = reading.Timestamp;
            result = this.State.HasCandidate
                ? this.ProcessAgainstCandidate(reading, accuracy)
                : this.StartCandidate(reading, accuracy);
        }
        return result;
    }


    /// <summary>Forgets the candidate and everything processed so far.</summary>
    public void Reset() => this.State = new VisitDetectorState();


    LocationVisit? ProcessAgainstCandidate(GpsReading reading, double accuracy)
    {
        var center = new Position(this.State.Latitude, this.State.Longitude);
        var distance = center.GetDistanceTo(reading.Position).TotalMeters;

        if (distance <= this.options.DwellRadiusMeters)
            return this.Absorb(reading, accuracy);

        if (!this.State.Arrived)
            return this.StartCandidate(reading, accuracy);

        // arrived: only a reading that cannot be inside ends the visit
        var certainlyOutside = distance - accuracy > this.options.DwellRadiusMeters;
        if (!certainlyOutside)
            return null;

        var departure = this.CreateVisit(this.State.LastSeen);
        this.StartCandidate(reading, accuracy);
        return departure;
    }


    LocationVisit? Absorb(GpsReading reading, double accuracy)
    {
        var s = this.State;
        s.Samples++;
        s.Latitude += (reading.Position.Latitude - s.Latitude) / s.Samples;
        s.Longitude += (reading.Position.Longitude - s.Longitude) / s.Samples;
        s.AccuracySum += accuracy;
        s.LastSeen = reading.Timestamp;

        LocationVisit? arrival = null;
        if (!s.Arrived && s.LastSeen - s.FirstSeen >= this.options.DwellTime)
        {
            s.Arrived = true;
            arrival = this.CreateVisit(null);
        }
        return arrival;
    }


    LocationVisit? StartCandidate(GpsReading reading, double accuracy)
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
        LocationVisit? arrival = null;
        if (this.options.DwellTime <= TimeSpan.Zero)
        {
            this.State.Arrived = true;
            arrival = this.CreateVisit(null);
        }
        return arrival;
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
