using System;

namespace Shiny.Locations;


/// <summary>
/// A stay at one place, reported once on arrival and again on departure.
/// </summary>
/// <param name="Position">The center of the place.</param>
/// <param name="HorizontalAccuracy">The radius of uncertainty around <paramref name="Position"/>, in meters.</param>
/// <param name="Arrival">
/// When the stay began, or <c>null</c> when it is not known (iOS can report a departure whose arrival it never saw).
/// </param>
/// <param name="Departure">When the stay ended, or <c>null</c> while it is still in progress (an arrival).</param>
public record LocationVisit(
    Position Position,
    double HorizontalAccuracy,
    DateTimeOffset? Arrival,
    DateTimeOffset? Departure
)
{
    /// <summary>
    /// True when this reports leaving the place (<see cref="Departure"/> is set); false for an arrival.
    /// </summary>
    public bool IsDeparture => this.Departure != null;
}
