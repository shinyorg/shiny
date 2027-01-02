namespace Shiny.LiveActivities;


/// <summary>
/// Which activities asked to keep the app in the foreground, and which one of them the Android foreground service is
/// holding. A service has exactly one notification, so the first activity promoted holds it; the others wait in the
/// order they were promoted and take over when the holder ends or is released.
/// </summary>
/// <remarks>
/// Pure bookkeeping, compiled on every target so it can be unit tested - the Android manager does the service calls
/// and owns the locking. Not thread safe.
/// </remarks>
sealed class ForegroundQueue
{
    readonly List<string> promoted = [];


    /// <summary>The activity whose notification the service is (or should be) in the foreground with.</summary>
    public string? Holder => this.promoted.Count == 0 ? null : this.promoted[0];

    /// <summary>How many activities are promoted, the holder included.</summary>
    public int Count => this.promoted.Count;

    /// <summary>True when the activity is holding the service or waiting to.</summary>
    public bool Contains(string activityId) => this.promoted.Contains(activityId);


    /// <summary>Promotes an activity. True when it became the holder - the service has to move onto it.</summary>
    public bool Add(string activityId)
    {
        if (this.promoted.Contains(activityId))
            return false;

        this.promoted.Add(activityId);
        return this.promoted.Count == 1;
    }


    /// <summary>
    /// Releases an activity. True when it was the holder - the service has to move onto the new
    /// <see cref="Holder"/>, or stop when there is none.
    /// </summary>
    public bool Remove(string activityId)
    {
        var wasHolder = this.Holder == activityId;
        this.promoted.Remove(activityId);
        return wasHolder;
    }


    /// <summary>Releases every activity.</summary>
    public void Clear() => this.promoted.Clear();
}
