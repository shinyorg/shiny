using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Shiny.Notifications;


/// <summary>
/// A repeating trigger that fires a notification on a recurring interval, daily at a fixed time, weekly on a chosen day,
/// monthly on a day of the month, or yearly on a date - optionally between <see cref="StartAt"/> and <see cref="EndAt"/>.
/// </summary>
public class IntervalTrigger
{
    /// <summary>
    /// When combined with <see cref="TimeOfDay"/>, restricts firing to this day of the week.
    /// </summary>
    public DayOfWeek? DayOfWeek { get; set; }

    /// <summary>
    /// The local time-of-day at which the notification fires. Mutually exclusive with <see cref="Interval"/>.
    /// </summary>
    public TimeSpan? TimeOfDay { get; set; }

    /// <summary>
    /// The repeating interval between fires. Mutually exclusive with <see cref="TimeOfDay"/>.
    /// </summary>
    public TimeSpan? Interval { get; set; }

    /// <summary>
    /// With <see cref="TimeOfDay"/>, fires monthly on this day of the month (1-31). Months without that day are skipped,
    /// as iOS and cron do. Cannot be combined with <see cref="DayOfWeek"/> or <see cref="Interval"/>.
    /// </summary>
    public int? DayOfMonth { get; set; }

    /// <summary>
    /// With <see cref="DayOfMonth"/> and <see cref="TimeOfDay"/>, fires yearly in this month (1-12).
    /// </summary>
    public int? Month { get; set; }

    /// <summary>
    /// With <see cref="Interval"/>: the first fire, every later one is a whole number of intervals after it. With a
    /// time-of-day rule: nothing fires before it. Null starts from the time the notification is sent.
    /// </summary>
    public DateTimeOffset? StartAt { get; set; }

    /// <summary>
    /// Nothing fires after this time - the notification stops being pending once its last occurrence has fired.
    /// </summary>
    public DateTimeOffset? EndAt { get; set; }

    /// <summary>
    /// Clock source used by <see cref="CalculateNextAlarm()"/>. Defaults to <see cref="TimeProvider.System"/>;
    /// tests can substitute a <see cref="FakeTimeProvider"/> for deterministic alarm calculation.
    /// </summary>
    /// <remarks>Not persisted - a stored notification's trigger uses <see cref="TimeProvider.System"/>.</remarks>
    [JsonIgnore]
    public TimeProvider TimeProvider { get; set; } = TimeProvider.System;


    /// <summary>
    /// Throws if both <see cref="Interval"/> and <see cref="TimeOfDay"/> are set, neither is set, or <see cref="TimeOfDay"/> exceeds 24 hours.
    /// </summary>
    public void AssertValid()
    {
        if (this.Interval == null && this.TimeOfDay == null)
            throw new InvalidOperationException("You must set TimeOfDay or Interval");

        if (this.Interval != null && this.TimeOfDay != null)
            throw new InvalidOperationException("TimeOfDay and Interval cannot be set");

        if (this.TimeOfDay != null && (this.TimeOfDay.Value < TimeSpan.Zero || this.TimeOfDay.Value.TotalMinutes > (24 * 60)))
            throw new InvalidOperationException("TimeOfDay must be within 24 hours");

        if (this.DayOfMonth != null)
        {
            if (this.TimeOfDay == null)
                throw new InvalidOperationException("DayOfMonth requires TimeOfDay");

            if (this.DayOfWeek != null)
                throw new InvalidOperationException("DayOfMonth and DayOfWeek cannot both be set");

            if (this.DayOfMonth < 1 || this.DayOfMonth > 31)
                throw new InvalidOperationException("DayOfMonth must be between 1 and 31");
        }

        if (this.Month != null)
        {
            if (this.DayOfMonth == null)
                throw new InvalidOperationException("Month requires DayOfMonth");

            if (this.Month < 1 || this.Month > 12)
                throw new InvalidOperationException("Month must be between 1 and 12");

            if (this.DayOfMonth > DateTime.DaysInMonth(2024, this.Month.Value))
                throw new InvalidOperationException($"Month {this.Month} never has day {this.DayOfMonth}");
        }

        if (this.EndAt != null)
        {
            if (this.StartAt != null && this.EndAt <= this.StartAt)
                throw new InvalidOperationException("EndAt must be after StartAt");

            if (this.EndAt <= this.TimeProvider.GetUtcNow())
                throw new InvalidOperationException("EndAt must be in the future");
        }
    }


    /// <summary>
    /// True when the trigger is a plain interval with no <see cref="StartAt"/> anchor and no <see cref="EndAt"/> - the
    /// shape every platform can repeat natively.
    /// </summary>
    internal bool IsOpenEnded => this.EndAt == null && (this.Interval == null || this.StartAt == null);


    /// <summary>
    /// Calculates the next UTC time the trigger should fire based on the configured interval or time-of-day (and optional day-of-week).
    /// <see cref="TimeOfDay"/> is a local time in <see cref="TimeProvider"/>'s local time zone - today when it is still ahead,
    /// otherwise the next day (or the next matching <see cref="DayOfWeek"/>).
    /// </summary>
    /// <returns>The next fire time in UTC.</returns>
    /// <exception cref="InvalidOperationException">The trigger has passed its <see cref="EndAt"/>.</exception>
    public DateTime CalculateNextAlarm()
        => this.CalculateNextAlarm(this.TimeProvider.GetUtcNow()).UtcDateTime;


    /// <summary>
    /// The next time the trigger fires, or null once it has passed its <see cref="EndAt"/>.
    /// </summary>
    public DateTimeOffset? GetNextOccurrence()
        => this.GetNextOccurrence(this.TimeProvider.GetUtcNow());


    /// <summary>
    /// The first time the trigger fires strictly after <paramref name="after"/>.
    /// </summary>
    internal DateTimeOffset CalculateNextAlarm(DateTimeOffset after)
        => this.GetNextOccurrence(after) ?? throw new InvalidOperationException("The trigger has no occurrence left before its EndAt");


    /// <summary>
    /// The first time the trigger fires strictly after <paramref name="after"/>, or null when there is none before
    /// <see cref="EndAt"/>.
    /// </summary>
    internal DateTimeOffset? GetNextOccurrence(DateTimeOffset after)
    {
        var next = this.Interval == null
            ? this.NextCalendarOccurrence(this.StartAt != null && this.StartAt > after ? this.StartAt.Value.AddTicks(-1) : after)
            : this.NextIntervalOccurrence(after);

        if (next == null || (this.EndAt != null && next > this.EndAt))
            return null;

        return next.Value.ToUniversalTime();
    }


    /// <summary>
    /// The next <paramref name="count"/> fire times after <paramref name="after"/> - fewer when <see cref="EndAt"/> comes first.
    /// Used where a platform can't repeat the trigger natively and each occurrence is scheduled on its own.
    /// </summary>
    internal IReadOnlyList<DateTimeOffset> GetOccurrences(DateTimeOffset after, int count)
    {
        var list = new List<DateTimeOffset>(count);
        var at = after;
        while (list.Count < count && this.GetNextOccurrence(at) is { } next)
        {
            list.Add(next);
            at = next;
        }
        return list;
    }


    DateTimeOffset NextIntervalOccurrence(DateTimeOffset after)
    {
        var interval = this.Interval!.Value;
        if (this.StartAt == null)
            return after.ToUniversalTime().Add(interval);

        var start = this.StartAt.Value.ToUniversalTime();
        if (start > after)
            return start;

        // whole intervals since the anchor, so a late wake-up doesn't shift every later occurrence
        var elapsed = after.ToUniversalTime() - start;
        var steps = (elapsed.Ticks / interval.Ticks) + 1;
        return start.AddTicks(steps * interval.Ticks);
    }


    // Feb 29 yearly can be 8 years away (2096 -> 2104)
    const int MaxCalendarSearchDays = 366 * 9;

    DateTimeOffset? NextCalendarOccurrence(DateTimeOffset after)
    {
        var tz = this.TimeProvider.LocalTimeZone;
        var time = this.TimeOfDay!.Value;
        var day = TimeZoneInfo.ConvertTime(after, tz).Date;
        var next = AtLocal(day, time, tz);

        for (var i = 0; i < MaxCalendarSearchDays; i++)
        {
            if (next > after && this.IsMatchingDay(day))
                return next.ToUniversalTime();

            day = day.AddDays(1);
            next = AtLocal(day, time, tz);
        }
        return null;
    }


    bool IsMatchingDay(DateTime day)
    {
        if (this.DayOfWeek != null && day.DayOfWeek != this.DayOfWeek.Value)
            return false;

        if (this.DayOfMonth != null && day.Day != this.DayOfMonth.Value)
            return false;

        return this.Month == null || day.Month == this.Month.Value;
    }


    static DateTimeOffset AtLocal(DateTime day, TimeSpan time, TimeZoneInfo tz)
    {
        var local = DateTime.SpecifyKind(day.Add(time), DateTimeKind.Unspecified);
        return new DateTimeOffset(local, tz.GetUtcOffset(local));
    }
}
