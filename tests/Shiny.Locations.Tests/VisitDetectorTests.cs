using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Shiny.Locations.Infrastructure;
using Xunit;

namespace Shiny.Locations.Tests;


public class VisitDetectorTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    static readonly Position Home = new(43.6532, -79.3832);
    static readonly Position Work = new(43.6629, -79.3957); // ~1.5 km away


    static GpsReading R(Position p, double minutes, double accuracy = 20)
        => new(p, accuracy, T0.AddMinutes(minutes), 0, 0, 0, 0, 0);


    // ~111,000 meters per degree of latitude
    static Position North(Position origin, double meters)
        => new(origin.Latitude + meters / 111_000.0, origin.Longitude);


    static VisitOptions Options(double radius = 100, double dwellMinutes = 5) => new()
    {
        DwellRadiusMeters = radius,
        DwellTime = TimeSpan.FromMinutes(dwellMinutes)
    };


    static List<LocationVisit> Feed(VisitDetector detector, IEnumerable<GpsReading> readings)
        => readings
            .SelectMany(detector.Process)
            .ToList();


    [Fact]
    public void StayingForTheDwellTime_ReportsArrivalAtFirstReading()
    {
        var detector = new VisitDetector(Options());
        var visits = Feed(detector, Enumerable.Range(0, 7).Select(i => R(North(Home, i % 2 * 30), i)));

        var arrival = Assert.Single(visits);
        Assert.False(arrival.IsDeparture);
        Assert.Equal(T0, arrival.Arrival);
        Assert.Null(arrival.Departure);
        Assert.True(arrival.Position.GetDistanceTo(Home).TotalMeters < 30);
        Assert.Equal(20, arrival.HorizontalAccuracy, 3);
    }


    [Fact]
    public void ShorterThanTheDwellTime_ReportsNothing()
    {
        var detector = new VisitDetector(Options());
        var visits = Feed(detector, [R(Home, 0), R(Home, 2), R(Home, 4), R(Work, 6), R(Work, 8)]);
        Assert.Empty(visits);
    }


    [Fact]
    public void Leaving_ReportsDepartureAtLastReadingInside()
    {
        var detector = new VisitDetector(Options());
        var visits = Feed(detector, [R(Home, 0), R(Home, 3), R(Home, 6), R(Home, 30), R(Work, 45)]);

        Assert.Equal(2, visits.Count);
        var departure = visits[1];
        Assert.True(departure.IsDeparture);
        Assert.Equal(T0, departure.Arrival);
        Assert.Equal(T0.AddMinutes(30), departure.Departure);
    }


    [Fact]
    public void FullDay_HomeWorkHome_ReportsThreeVisits()
    {
        var detector = new VisitDetector(Options());
        var trace = new List<GpsReading>();
        trace.AddRange(Enumerable.Range(0, 60).Select(i => R(Home, i)));                     // home 08:00-08:59
        trace.AddRange(Enumerable.Range(0, 20).Select(i => R(North(Home, 200 + i * 80), 60 + i))); // commuting
        trace.AddRange(Enumerable.Range(0, 120).Select(i => R(Work, 80 + i)));               // work 09:20-11:19
        trace.AddRange(Enumerable.Range(0, 30).Select(i => R(Home, 200 + i)));               // home again

        var visits = Feed(detector, trace);

        // home arrival, home departure, work arrival, work departure, home arrival
        Assert.Equal(5, visits.Count);
        Assert.Equal([false, true, false, true, false], visits.Select(x => x.IsDeparture));
        Assert.Equal(T0.AddMinutes(59), visits[1].Departure);
        Assert.Equal(T0.AddMinutes(80), visits[2].Arrival);
        Assert.Equal(T0.AddMinutes(199), visits[3].Departure);
        Assert.Equal(T0.AddMinutes(200), visits[4].Arrival);
    }


    [Fact]
    public void WalkingThrough_NeverArrives()
    {
        // 80 m a minute for 30 minutes - never 5 minutes within 100 m
        var detector = new VisitDetector(Options());
        var visits = Feed(detector, Enumerable.Range(0, 30).Select(i => R(North(Home, i * 80), i)));
        Assert.Empty(visits);
    }


    [Fact]
    public void NoisyReadingThatMightBeInside_DoesNotEndVisit()
    {
        var detector = new VisitDetector(Options());
        Feed(detector, Enumerable.Range(0, 10).Select(i => R(Home, i)));

        // 150 m away with 80 m accuracy - could still be inside a 100 m radius
        Assert.Empty(detector.Process(R(North(Home, 150), 11, accuracy: 80)));
        Assert.Empty(detector.Process(R(Home, 12)));
        Assert.True(detector.State.Arrived);
    }


    [Fact]
    public void ReadingCertainlyOutside_EndsVisit()
    {
        var detector = new VisitDetector(Options());
        Feed(detector, Enumerable.Range(0, 10).Select(i => R(Home, i)));

        var departure = Assert.Single(detector.Process(R(North(Home, 150), 11, accuracy: 10)));
        Assert.True(departure.IsDeparture);
        Assert.Equal(T0.AddMinutes(9), departure.Departure);
    }


    [Fact]
    public void BeforeArrival_AnyReadingOutsideRestartsCandidate()
    {
        var detector = new VisitDetector(Options());
        Feed(detector, [R(Home, 0), R(Home, 3)]);
        detector.Process(R(North(Home, 150), 4, accuracy: 80));

        Assert.Equal(T0.AddMinutes(4), detector.State.FirstSeen);
        Assert.Equal(1, detector.State.Samples);
    }


    [Fact]
    public void InaccurateReadings_AreIgnored()
    {
        var detector = new VisitDetector(Options());
        Feed(detector, Enumerable.Range(0, 10).Select(i => R(Home, i)));

        // a cell-tower fix 2 km off with 1.5 km accuracy must not end the visit
        Assert.Empty(detector.Process(R(North(Home, 2000), 11, accuracy: 1500)));
        Assert.True(detector.State.Arrived);
        Assert.Equal(T0.AddMinutes(9), detector.State.LastSeen);
    }


    [Fact]
    public void DuplicateAndOutOfOrderReadings_AreIgnored()
    {
        var detector = new VisitDetector(Options());
        Feed(detector, [R(Home, 0), R(Home, 6)]);
        Assert.True(detector.State.Arrived);

        // an older reading far away (a late batch) must not end the visit
        Assert.Empty(detector.Process(R(Work, 3)));
        Assert.Empty(detector.Process(R(Work, 6)));
        Assert.True(detector.State.Arrived);
    }


    [Fact]
    public void Arrival_IsReportedOnce()
    {
        var detector = new VisitDetector(Options());
        var visits = Feed(detector, Enumerable.Range(0, 120).Select(i => R(Home, i)));
        Assert.Single(visits);
    }


    [Fact]
    public void CustomRadiusAndDwell_AreHonored()
    {
        var detector = new VisitDetector(Options(radius: 30, dwellMinutes: 2));

        // 50 m wander is outside a 30 m radius - restarts, then 2 minutes at the new spot arrives
        var visits = Feed(detector, [R(Home, 0), R(North(Home, 50), 1), R(North(Home, 50), 2), R(North(Home, 50), 3)]);
        var arrival = Assert.Single(visits);
        Assert.Equal(T0.AddMinutes(1), arrival.Arrival);
    }


    [Fact]
    public void ZeroAccuracy_IsTreatedAsUnknownNotRejected()
    {
        var detector = new VisitDetector(Options());
        var visits = Feed(detector, [R(Home, 0, accuracy: 0), R(Home, 6, accuracy: double.NaN)]);
        Assert.Single(visits);
    }


    [Fact]
    public void State_RoundTripsThroughJson_AndContinues()
    {
        // Android persists the state between batches - a new process must carry on where the old one stopped
        var detector = new VisitDetector(Options());
        Feed(detector, Enumerable.Range(0, 10).Select(i => R(Home, i)));

        var json = JsonSerializer.Serialize(detector.State);
        var restored = new VisitDetector(Options(), JsonSerializer.Deserialize<VisitDetectorState>(json));

        var departure = Assert.Single(restored.Process(R(Work, 20)));
        Assert.Equal(T0, departure.Arrival);
        Assert.Equal(T0.AddMinutes(9), departure.Departure);
    }


    [Fact]
    public void Reset_ForgetsEverything()
    {
        var detector = new VisitDetector(Options());
        Feed(detector, Enumerable.Range(0, 10).Select(i => R(Home, i)));
        detector.Reset();

        Assert.False(detector.State.HasCandidate);
        Assert.Null(detector.State.LastProcessed);
        Assert.Empty(detector.Process(R(Work, 1))); // an "older" reading is accepted again after a reset
    }


    [Fact]
    public void ZeroDwellTime_ReportsDepartureThenArrivalAtTheNewPlace()
    {
        var detector = new VisitDetector(Options(dwellMinutes: 0));

        var first = Assert.Single(detector.Process(R(Home, 0)));
        Assert.False(first.IsDeparture);
        Assert.Empty(detector.Process(R(Home, 5)));

        // leaving Home for Work in one reading: the departure from Home, then the arrival at Work
        var visits = detector.Process(R(Work, 10, accuracy: 10));
        Assert.Equal(2, visits.Count);
        Assert.True(visits[0].IsDeparture);
        Assert.Equal(T0, visits[0].Arrival);
        Assert.Equal(T0.AddMinutes(5), visits[0].Departure);
        Assert.False(visits[1].IsDeparture);
        Assert.Equal(T0.AddMinutes(10), visits[1].Arrival);
        Assert.True(visits[1].Position.GetDistanceTo(Work).TotalMeters < 1);

        // and Work's departure later pairs with that arrival
        var departure = Assert.Single(detector.Process(R(Home, 20, accuracy: 10)), x => x.IsDeparture);
        Assert.Equal(T0.AddMinutes(10), departure.Arrival);
    }


    [Fact]
    public void CandidateAcrossTheAntimeridian_StaysOneVisit()
    {
        // ~22 m either side of 180 degrees at the equator
        var east = new Position(0, 179.9998);
        var west = new Position(0, -179.9998);
        var detector = new VisitDetector(Options());

        var visits = Feed(detector, Enumerable.Range(0, 12).Select(i => R(i % 2 == 0 ? east : west, i)));

        var arrival = Assert.Single(visits);
        Assert.False(arrival.IsDeparture);
        Assert.True(Math.Abs(arrival.Position.Longitude) > 179.99, $"center longitude {arrival.Position.Longitude}");
        Assert.True(arrival.Position.GetDistanceTo(east).TotalMeters < 50);
        Assert.Equal(12, detector.State.Samples);
    }
}


public class VisitTimestampsTests
{
    [Fact]
    public void DistantPast_IsNull()
        => Assert.Null(VisitTimestamps.FromSecondsSince1970(-62_135_769_600)); // NSDate.distantPast (0001-01-01)


    [Fact]
    public void DistantFuture_IsNull()
        => Assert.Null(VisitTimestamps.FromSecondsSince1970(64_092_211_200)); // NSDate.distantFuture (4001-01-01)


    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFinite_IsNull(double seconds)
        => Assert.Null(VisitTimestamps.FromSecondsSince1970(seconds));


    [Fact]
    public void RealTime_Maps()
    {
        var expected = new DateTimeOffset(2026, 12, 23, 14, 30, 15, TimeSpan.Zero);
        Assert.Equal(expected, VisitTimestamps.FromSecondsSince1970(expected.ToUnixTimeSeconds()));
    }


    [Fact]
    public void FractionalSeconds_AreKept()
    {
        var actual = VisitTimestamps.FromSecondsSince1970(1_800_000_000.5);
        Assert.Equal(500, actual!.Value.Millisecond);
    }
}
