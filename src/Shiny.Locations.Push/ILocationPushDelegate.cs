using System.Threading.Tasks;

namespace Shiny.Locations;


/// <summary>Receives location push events. All members have default (no-op) behavior in <see cref="LocationPushDelegate"/>.</summary>
public interface ILocationPushDelegate
{
    /// <summary>The token changed (first registration or the OS rotated it) - send it to your server.</summary>
    Task OnTokenChanged(LocationPushRegistration registration);

    /// <summary>
    /// A query arrived and is about to be answered. Return false to refuse it - the server gets <c>denied</c>.
    /// Android only: on iOS the reply is made by the extension with no C# running, so this is never called there.
    /// </summary>
    Task<bool> OnQuery(LocationQuery query);

    /// <summary>
    /// A query was answered. Android: right after the reply. iOS: the next time the app runs, from the records the
    /// extension left in the app group.
    /// </summary>
    Task OnReplied(LocationQueryRecord record);
}


/// <summary>Base <see cref="ILocationPushDelegate"/>: accepts every query and ignores the rest. Override what you need.</summary>
public class LocationPushDelegate : ILocationPushDelegate
{
    /// <inheritdoc />
    public virtual Task OnTokenChanged(LocationPushRegistration registration) => Task.CompletedTask;

    /// <inheritdoc />
    public virtual Task<bool> OnQuery(LocationQuery query) => Task.FromResult(true);

    /// <inheritdoc />
    public virtual Task OnReplied(LocationQueryRecord record) => Task.CompletedTask;
}
