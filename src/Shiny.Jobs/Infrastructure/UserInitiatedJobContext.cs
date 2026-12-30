using System;
using System.Threading;

namespace Shiny.Jobs.Infrastructure;


/// <summary>
/// The platform-neutral half of <see cref="IUserInitiatedJobContext"/>: argument checks, progress clamping and
/// render coalescing. Platforms only draw (<see cref="Render"/>).
/// </summary>
abstract class UserInitiatedJobContext : IUserInitiatedJobContext
{
    readonly object sync = new();
    readonly TimeProvider timeProvider;
    readonly TimeSpan minimumRenderInterval;
    DateTimeOffset? lastRender;


    /// <param name="request">The request being run.</param>
    /// <param name="minimumRenderInterval">
    /// The floor between two renders. A final progress report (completed == total) and a new title always render.
    /// </param>
    /// <param name="timeProvider">The clock - injectable for tests.</param>
    protected UserInitiatedJobContext(
        UserInitiatedJobRequest request,
        TimeSpan minimumRenderInterval,
        TimeProvider? timeProvider = null
    )
    {
        this.Request = request;
        this.Title = request.Title;
        this.Subtitle = request.Subtitle;
        this.minimumRenderInterval = minimumRenderInterval;
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }


    public UserInitiatedJobRequest Request { get; }

    /// <inheritdoc />
    public virtual bool IsSystemSupervised => false;

    /// <summary>The current headline.</summary>
    public string Title { get; private set; }

    /// <summary>The current supporting text.</summary>
    public string? Subtitle { get; private set; }

    /// <summary>Units done, always within <c>0..Total</c>.</summary>
    public long Completed { get; private set; }

    /// <summary>Total units, 0 while progress is indeterminate.</summary>
    public long Total { get; private set; }

    /// <summary>True until a progress report with a non-zero total arrives.</summary>
    public bool IsIndeterminate => this.Total == 0;

    int stoppedByUser;

    /// <inheritdoc />
    public bool IsStoppedByUser => Volatile.Read(ref this.stoppedByUser) == 1;

    /// <summary>Records that the user stopped the job - call before cancelling the run's token.</summary>
    internal void MarkStoppedByUser() => Interlocked.Exchange(ref this.stoppedByUser, 1);


    /// <summary>
    /// How recently progress must have advanced for an iOS task expiry to count as the user's stop. Progress
    /// that moves (transfers report every couple of seconds) is well inside it; iOS only expires a task for lack of
    /// progress after a much longer stall.
    /// </summary>
    internal static readonly TimeSpan UserStopProgressWindow = TimeSpan.FromSeconds(10);

    DateTimeOffset? lastAdvance;


    /// <summary>
    /// True when a progress report moved <see cref="Completed"/> forward within <paramref name="window"/>. Reports
    /// that repeat the same value, and indeterminate progress, don't count.
    /// </summary>
    internal bool HasProgressedWithin(TimeSpan window)
    {
        lock (this.sync)
            return this.lastAdvance is { } last && this.timeProvider.GetUtcNow() - last <= window;
    }


    public void ReportProgress(long completed, long total)
    {
        if (total < 0)
            throw new ArgumentOutOfRangeException(nameof(total), total, "Total cannot be negative");

        bool render;
        lock (this.sync)
        {
            var clamped = Math.Clamp(completed, 0, total);
            if (total > 0 && clamped > this.Completed)
                this.lastAdvance = this.timeProvider.GetUtcNow();

            this.Total = total;
            this.Completed = clamped;
            render = this.ShouldRender(total > 0 && this.Completed == total);
        }
        if (render)
            this.Render();
    }


    public void UpdateText(string title, string? subtitle = null)
    {
        if (String.IsNullOrWhiteSpace(title))
            throw new ArgumentException("Title cannot be empty", nameof(title));

        bool render;
        lock (this.sync)
        {
            var titleChanged = !String.Equals(this.Title, title, StringComparison.Ordinal);
            var changed = titleChanged || !String.Equals(this.Subtitle, subtitle, StringComparison.Ordinal);

            this.Title = title;
            this.Subtitle = subtitle;
            render = changed && this.ShouldRender(titleChanged);
        }
        if (render)
            this.Render();
    }


    // callers hold the lock
    bool ShouldRender(bool force)
    {
        var now = this.timeProvider.GetUtcNow();
        if (!force && this.lastRender is { } last && now - last < this.minimumRenderInterval)
            return false;

        this.lastRender = now;
        return true;
    }


    /// <summary>Draws the current <see cref="Title"/>, <see cref="Subtitle"/> and progress.</summary>
    protected abstract void Render();
}


/// <summary>
/// The context for platforms with no system progress UI - progress and text are kept, nothing is drawn.
/// </summary>
sealed class InProcessUserInitiatedJobContext(UserInitiatedJobRequest request)
    : UserInitiatedJobContext(request, TimeSpan.Zero)
{
    protected override void Render() { }
}


static class UserInitiatedJobValidation
{
    /// <summary>
    /// Throws <see cref="ArgumentException"/> unless the request can be submitted on every platform: iOS task
    /// identifiers are reverse-DNS style, so only letters, digits, '.', '-' and '_' are accepted.
    /// </summary>
    internal static void AssertValid(this UserInitiatedJobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (String.IsNullOrWhiteSpace(request.Identifier))
            throw new ArgumentException("A user-initiated job needs an identifier", nameof(request));

        if (!IsValidIdentifier(request.Identifier))
            throw new ArgumentException($"'{request.Identifier}' is not a valid user-initiated job identifier - use letters, digits, '.', '-' and '_' only", nameof(request));

        if (String.IsNullOrWhiteSpace(request.Title))
            throw new ArgumentException("A user-initiated job needs a title - the system progress UI shows it", nameof(request));
    }


    internal static bool IsValidIdentifier(string identifier)
    {
        if (identifier.Length == 0 || identifier.Length > 200)
            return false;

        foreach (var c in identifier)
        {
            if (!IsValidChar(c))
                return false;
        }
        return identifier[0] != '.' && identifier[^1] != '.';
    }


    static bool IsValidChar(char c)
        => c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_';
}
