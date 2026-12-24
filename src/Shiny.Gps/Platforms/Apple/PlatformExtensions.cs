using System;
using CoreLocation;

namespace Shiny.Locations;


static class PlatformExtensions
{

    public static Position FromNative(this CLLocationCoordinate2D native)
        => new Position(native.Latitude, native.Longitude);


    public static GpsReading FromNative(this CLLocation location) => new GpsReading(
        location.Coordinate.FromNative(),
        location.HorizontalAccuracy,
        location.Timestamp.ToTimestamp(),
        location.Course,
        location.CourseAccuracy,
        location.Altitude,
        location.Speed,
        location.SpeedAccuracy
    );


    // to the millisecond - whole seconds made readings a second apart compare equal or out of order
    public static DateTimeOffset ToTimestamp(this Foundation.NSDate date)
        => DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(date.SecondsSince1970 * 1000));


    public static CLLocationCoordinate2D ToNative(this Position position)
        => new CLLocationCoordinate2D(position.Latitude, position.Longitude);
}
