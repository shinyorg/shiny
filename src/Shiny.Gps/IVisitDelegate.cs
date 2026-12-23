using System.Threading.Tasks;

namespace Shiny.Locations;


/// <summary>
/// Background listener invoked when a visit starts or ends. Register one with
/// <c>services.AddVisits&lt;TDelegate&gt;()</c>.
/// </summary>
public interface IVisitDelegate
{
    /// <summary>
    /// Invoked on arrival at a place (<see cref="LocationVisit.Departure"/> is <c>null</c>) and again on leaving
    /// it (<see cref="LocationVisit.Departure"/> is set).
    /// </summary>
    /// <param name="visit">The visit.</param>
    Task OnVisit(LocationVisit visit);
}
