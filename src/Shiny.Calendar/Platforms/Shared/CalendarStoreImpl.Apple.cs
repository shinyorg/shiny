#if APPLE
using CoreFoundation;
using CoreGraphics;
using EventKit;
using Foundation;
using Shiny.Calendar.Internals;

namespace Shiny.Calendar;

/// <summary>
/// EventKit-backed calendar store shared across iOS, Mac Catalyst, and macOS.
/// </summary>
/// <remarks>
/// This lives under Platforms/Shared (not Platforms/Apple) because Directory.Build.targets only
/// compiles Platforms/Apple for the ios/maccatalyst TFMs - Platforms/Shared is the only folder
/// that also flows into net11.0-macos. The #if APPLE guard compiles it away on Android/Windows.
/// </remarks>
public class CalendarStoreImpl : ICalendarStore
{
    readonly EKEventStore store = new();
    readonly object changedLock = new();
    EventHandler? changed;
    NSObject? changedObserver;

    public event EventHandler? Changed
    {
        add
        {
            lock (this.changedLock)
            {
                this.changed += value;

                // EventKit posts this for every store whenever the calendar database changes, whoever changed it.
                this.changedObserver ??= NSNotificationCenter.DefaultCenter.AddObserver(
                    EKEventStore.ChangedNotification,
                    _ => this.changed?.Invoke(this, EventArgs.Empty),
                    this.store
                );
            }
        }
        remove
        {
            lock (this.changedLock)
            {
                this.changed -= value;
                if (this.changed == null && this.changedObserver != null)
                {
                    NSNotificationCenter.DefaultCenter.RemoveObserver(this.changedObserver);
                    this.changedObserver = null;
                }
            }
        }
    }

    public AccessState GetCurrentAccess()
    {
        var status = EKEventStore.GetAuthorizationStatus(EKEntityType.Event);
        return FromNative(status);
    }

    static AccessState FromNative(EKAuthorizationStatus status) => status switch
    {
        EKAuthorizationStatus.Authorized => AccessState.Available, // iOS 17+ full access reuses this value
        EKAuthorizationStatus.WriteOnly => AccessState.Restricted,
        EKAuthorizationStatus.Restricted => AccessState.Restricted,
        EKAuthorizationStatus.Denied => AccessState.Denied,
        _ => AccessState.Unknown
    };

    public Task<AccessState> RequestAccess(CalendarAccessType accessType = CalendarAccessType.ReadWrite, CancellationToken ct = default)
    {
        // Access is only ever decided once - iOS will not re-present the prompt after the user has
        // answered, so requesting again on a Denied/Restricted status just returns Denied without any UI.
        // Only run the request flow when the status is still undetermined - or, on iOS 17+ / macOS 14+, when a
        // write-only app asks for full access, which presents the upgrade prompt.
        var useNewApi =
            OperatingSystem.IsIOSVersionAtLeast(17) ||
            OperatingSystem.IsMacCatalystVersionAtLeast(17) ||
            OperatingSystem.IsMacOSVersionAtLeast(14);

        var current = EKEventStore.GetAuthorizationStatus(EKEntityType.Event);
        var canUpgrade = useNewApi && current == EKAuthorizationStatus.WriteOnly && accessType == CalendarAccessType.ReadWrite;
        if (current != EKAuthorizationStatus.NotDetermined && !canUpgrade)
            return Task.FromResult(FromNative(current));

        var tcs = new TaskCompletionSource<AccessState>();

        void Handle(bool granted, NSError? error)
            => tcs.TrySetResult(error == null && granted ? AccessState.Available : AccessState.Denied);

        void Request()
        {
            try
            {
                if (useNewApi)
                {
                    if (accessType == CalendarAccessType.WriteOnly)
                        this.store.RequestWriteOnlyAccessToEvents(Handle);
                    else
                        this.store.RequestFullAccessToEvents(Handle);
                }
                else
                {
#pragma warning disable CA1422 // pre-iOS17 API
                    this.store.RequestAccess(EKEntityType.Event, Handle);
#pragma warning restore CA1422
                }
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }

        // The EventKit TCC prompt must be presented from the main thread. RequestAccess may be called
        // from a background thread (e.g. a page-lifecycle hook), in which case the prompt silently fails
        // to appear and the completion returns "denied" - which is the classic "it never asked me" bug.
        if (NSThread.Current.IsMainThread)
            Request();
        else
            DispatchQueue.MainQueue.DispatchAsync(Request);

        return tcs.Task;
    }

    // ── Calendars ────────────────────────────────────────────────────

    public Task<IReadOnlyList<Calendar>> GetAll(CancellationToken ct = default)
    {
        var cals = this.store.GetCalendars(EKEntityType.Event) ?? [];
        IReadOnlyList<Calendar> results = cals.Select(ToCalendar).ToList();
        return Task.FromResult(results);
    }

    public Task<Calendar?> GetById(string calendarId, CancellationToken ct = default)
    {
        var cal = this.store.GetCalendar(calendarId);
        return Task.FromResult(cal == null ? null : ToCalendar(cal));
    }

    public Task<string> Create(string name, string? color = null, CancellationToken ct = default)
    {
        var cal = EKCalendar.Create(EKEntityType.Event, this.store);
        cal.Title = name;

        var source = this.store.DefaultCalendarForNewEvents?.Source
            ?? this.store.Sources?.FirstOrDefault(s => s.SourceType == EKSourceType.Local)
            ?? this.store.Sources?.FirstOrDefault();
        if (source != null)
            cal.Source = source;

        var cg = ToCGColor(color);
        if (cg != null)
            cal.CGColor = cg;

        if (!this.store.SaveCalendar(cal, true, out var error))
            throw new InvalidOperationException($"Failed to create calendar: {error?.LocalizedDescription}");

        return Task.FromResult(cal.CalendarIdentifier);
    }

    public Task Update(string calendarId, string newName, string? newColor = null, CancellationToken ct = default)
    {
        var cal = this.store.GetCalendar(calendarId)
            ?? throw new InvalidOperationException($"Calendar with Id '{calendarId}' not found.");

        cal.Title = newName;
        var cg = ToCGColor(newColor);
        if (cg != null)
            cal.CGColor = cg;

        if (!this.store.SaveCalendar(cal, true, out var error))
            throw new InvalidOperationException($"Failed to update calendar: {error?.LocalizedDescription}");

        return Task.CompletedTask;
    }

    public Task Delete(string calendarId, CancellationToken ct = default)
    {
        var cal = this.store.GetCalendar(calendarId)
            ?? throw new InvalidOperationException($"Calendar with Id '{calendarId}' not found.");

        if (!this.store.RemoveCalendar(cal, true, out var error))
            throw new InvalidOperationException($"Failed to delete calendar: {error?.LocalizedDescription}");

        return Task.CompletedTask;
    }

    // ── Events ───────────────────────────────────────────────────────

    public Task<IReadOnlyList<CalendarEvent>> GetEvents(
        string? calendarId = null,
        DateTimeOffset? start = null,
        DateTimeOffset? end = null,
        CancellationToken ct = default
    )
    {
        IReadOnlyList<CalendarEvent> results = this.FetchEvents(calendarId, start, end).Select(ToEvent).ToList();
        return Task.FromResult(results);
    }

    public Task<CalendarEvent?> GetEvent(string eventId, CancellationToken ct = default)
    {
        var ev = this.FindEvent(eventId);
        return Task.FromResult(ev == null ? null : ToEvent(ev));
    }

    public CalendarEventQuery Query() => new((descriptor, ct) => Task.Run(
        () => this.FetchEvents(descriptor.CalendarId, descriptor.StartAfter, descriptor.EndBefore).Select(ToEvent),
        ct
    ));

    EKEvent[] FetchEvents(string? calendarId, DateTimeOffset? start, DateTimeOffset? end)
    {
        var (from, to) = ResolveWindow(start, end);

        EKCalendar[]? calendars = null;
        if (!string.IsNullOrWhiteSpace(calendarId))
        {
            var cal = this.store.GetCalendar(calendarId);
            if (cal == null)
                return [];
            calendars = [cal];
        }

        // EventKit silently cuts a predicate's range to its first four years, so a longer range is queried in windows;
        // an event that spans a window boundary comes back from both, hence the de-duplication
        var seen = new HashSet<string>();
        return DateWindows
            .Split(from, to, DateWindows.EventKitMaxSpan)
            .SelectMany(w => this.store.EventsMatching(this.store.PredicateForEvents(ToNsDate(w.From), ToNsDate(w.To), calendars)) ?? [])
            .Where(x => seen.Add(x.EventIdentifier + "|" + (x.OccurrenceDate?.SecondsSinceReferenceDate.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? String.Empty)))
            .ToArray();
    }

    public Task<string> CreateEvent(CalendarEvent calendarEvent, CancellationToken ct = default)
    {
        var ev = EKEvent.FromStore(this.store);
        this.PopulateEvent(ev, calendarEvent, isNew: true);

        if (!this.store.SaveEvent(ev, EKSpan.ThisEvent, out var error))
            throw new InvalidOperationException($"Failed to create event: {error?.LocalizedDescription}");

        return Task.FromResult(ev.EventIdentifier);
    }

    public Task UpdateEvent(CalendarEvent calendarEvent, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(calendarEvent.Id))
            throw new ArgumentException("Event Id is required for update.", nameof(calendarEvent));

        var ev = this.FindEvent(calendarEvent.Id)
            ?? throw new InvalidOperationException($"Event with Id '{calendarEvent.Id}' not found.");

        this.PopulateEvent(ev, calendarEvent, isNew: false);

        // a plain series id resolves to the first occurrence; saving that with ThisEvent detached just that one
        // occurrence instead of editing the series. FutureEvents from the first occurrence is the whole series,
        // which is what Android does with a series id; an occurrence id still edits only that occurrence
        var (_, occurrence) = EventOccurrenceId.Decode(calendarEvent.Id);
        var span = occurrence == null && ev.HasRecurrenceRules ? EKSpan.FutureEvents : EKSpan.ThisEvent;

        if (!this.store.SaveEvent(ev, span, out var error))
            throw new InvalidOperationException($"Failed to update event: {error?.LocalizedDescription}");

        return Task.CompletedTask;
    }

    public Task DeleteEvent(string eventId, bool deleteSeries = false, CancellationToken ct = default)
    {
        var ev = this.FindEvent(eventId)
            ?? throw new InvalidOperationException($"Event with Id '{eventId}' not found.");

        var span = deleteSeries ? EKSpan.FutureEvents : EKSpan.ThisEvent;
        if (!this.store.RemoveEvent(ev, span, true, out var error))
            throw new InvalidOperationException($"Failed to delete event: {error?.LocalizedDescription}");

        return Task.CompletedTask;
    }

    /// <summary>
    /// Resolves an event id. EventFromIdentifier returns a series' FIRST occurrence, so an occurrence id
    /// (see <see cref="EventOccurrenceId"/>) is looked up by its original start instead.
    /// </summary>
    EKEvent? FindEvent(string id)
    {
        var (eventId, occurrence) = EventOccurrenceId.Decode(id);
        var first = this.store.EventFromIdentifier(eventId);
        if (first == null || occurrence == null)
            return first;

        EKCalendar[]? calendars = first.Calendar == null ? null : [first.Calendar];

        // a moved (detached) occurrence starts away from its original date, so widen the window once
        return this.FindOccurrence(eventId, occurrence.Value, TimeSpan.FromDays(1), calendars)
            ?? this.FindOccurrence(eventId, occurrence.Value, TimeSpan.FromDays(366), calendars);
    }

    EKEvent? FindOccurrence(string eventId, DateTimeOffset originalStart, TimeSpan margin, EKCalendar[]? calendars)
    {
        var predicate = this.store.PredicateForEvents(ToNsDate(originalStart - margin), ToNsDate(originalStart + margin), calendars);
        var matches = this.store.EventsMatching(predicate) ?? [];
        return matches.FirstOrDefault(x =>
            x.EventIdentifier == eventId &&
            x.OccurrenceDate != null &&
            Math.Abs((ToDto(x.OccurrenceDate) - originalStart).TotalSeconds) < 1
        );
    }

    // ── Mapping ──────────────────────────────────────────────────────

    void PopulateEvent(EKEvent ev, CalendarEvent src, bool isNew)
    {
        // reminder offsets as they were read, before the start moves - see the alarm reconciliation below
        var existingAlarms = (ev.Alarms ?? []).Select(x => (Alarm: x, Offset: ReadOffset(x, ev.StartDate))).ToList();

        ev.Title = src.Title ?? string.Empty;
        ev.Notes = src.Description;
        ev.Location = src.Location;
        ev.StartDate = ToNsDate(src.Start);
        ev.EndDate = ToNsDate(src.End);
        ev.AllDay = src.IsAllDay;
        ev.Availability = ToNativeAvailability(src.Availability);
        ev.Url = string.IsNullOrWhiteSpace(src.Url) ? null : new NSUrl(src.Url);

        // Target calendar
        EKCalendar? cal = null;
        if (!string.IsNullOrWhiteSpace(src.CalendarId))
            cal = this.store.GetCalendar(src.CalendarId);

        // only a new event falls back to the default calendar - an update with no CalendarId keeps the
        // event where it is (it used to be moved to the default calendar), as on Android
        if (cal != null)
            ev.Calendar = cal;
        else if (isNew)
            ev.Calendar = this.store.DefaultCalendarForNewEvents ?? ev.Calendar;

        // Reminders: an alarm whose offset still matches a requested reminder is kept as it is, so an absolute-date
        // alarm ("at 9:00 Monday"), which reads back as an offset from the start, survives an unrelated update rather
        // than being rebuilt as a relative one. The rest are removed, and new offsets added as relative alarms.
        var requested = src.Reminders.Select(x => x.Offset).ToList();
        foreach (var (alarm, offset) in existingAlarms)
        {
            if (!requested.Remove(offset))
                ev.RemoveAlarm(alarm);
        }
        foreach (var offset in requested)
            ev.AddAlarm(EKAlarm.FromTimeInterval(-offset.TotalSeconds));

        // NOTE: EventKit does not allow setting attendees programmatically - src.Attendees is ignored on Apple.
    }

    static Calendar ToCalendar(EKCalendar cal) => new()
    {
        Id = cal.CalendarIdentifier,
        Name = cal.Title,
        Color = ToHex(cal.CGColor),
        IsReadOnly = !cal.AllowsContentModifications,
        Account = cal.Source?.Title
    };

    static CalendarEvent ToEvent(EKEvent ev)
    {
        var result = new CalendarEvent
        {
            // every occurrence of a series shares EventIdentifier; the occurrence id lets update/delete reach this one
            Id = (ev.HasRecurrenceRules || ev.IsDetached) && ev.OccurrenceDate != null
                ? EventOccurrenceId.Encode(ev.EventIdentifier, ToDto(ev.OccurrenceDate))
                : ev.EventIdentifier,
            CalendarId = ev.Calendar?.CalendarIdentifier,
            Title = ev.Title ?? string.Empty,
            Description = ev.Notes,
            Location = ev.Location,
            Start = ToDto(ev.StartDate),
            End = ToDto(ev.EndDate),
            IsAllDay = ev.AllDay,
            Availability = FromNativeAvailability(ev.Availability),
            Url = ev.Url?.AbsoluteString,
            IsRecurring = ev.HasRecurrenceRules,
            RecurrenceRule = ev.HasRecurrenceRules ? ev.RecurrenceRules?.FirstOrDefault()?.ToString() : null
        };

        if (ev.Alarms != null)
        {
            foreach (var alarm in ev.Alarms)
                result.Reminders.Add(new EventReminder(ReadOffset(alarm, ev.StartDate)));
        }

        if (ev.Attendees != null)
        {
            foreach (var p in ev.Attendees)
                result.Attendees.Add(ToAttendee(p));
        }

        if (ev.Organizer != null)
            result.Organizer = ToAttendee(ev.Organizer);

        return result;
    }

    // an absolute-date alarm has no relative offset (it reads 0), so it is expressed as its distance before the start
    static TimeSpan ReadOffset(EKAlarm alarm, NSDate? start)
        => alarm.AbsoluteDate != null && start != null
            ? TimeSpan.FromSeconds(start.SecondsSinceReferenceDate - alarm.AbsoluteDate.SecondsSinceReferenceDate)
            : TimeSpan.FromSeconds(-alarm.RelativeOffset);

    static EventAttendee ToAttendee(EKParticipant p) => new()
    {
        Name = p.Name,
        Email = ExtractEmail(p),
        Role = p.ParticipantRole switch
        {
            EKParticipantRole.Required => AttendeeRole.Required,
            EKParticipantRole.Optional => AttendeeRole.Optional,
            EKParticipantRole.NonParticipant => AttendeeRole.Resource,
            _ => AttendeeRole.Unknown
        },
        Status = p.ParticipantStatus switch
        {
            EKParticipantStatus.Pending => AttendeeStatus.Pending,
            EKParticipantStatus.Accepted => AttendeeStatus.Accepted,
            EKParticipantStatus.Declined => AttendeeStatus.Declined,
            EKParticipantStatus.Tentative => AttendeeStatus.Tentative,
            _ => AttendeeStatus.Unknown
        }
    };

    static string? ExtractEmail(EKParticipant p)
    {
        // The participant URL is typically a mailto: URI.
        var url = p.Url?.AbsoluteString;
        if (string.IsNullOrWhiteSpace(url))
            return null;
        return url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? url.Substring(7) : url;
    }

    static EventAvailability FromNativeAvailability(EKEventAvailability a) => a switch
    {
        EKEventAvailability.Busy => EventAvailability.Busy,
        EKEventAvailability.Free => EventAvailability.Free,
        EKEventAvailability.Tentative => EventAvailability.Tentative,
        EKEventAvailability.Unavailable => EventAvailability.Unavailable,
        _ => EventAvailability.Busy
    };

    static EKEventAvailability ToNativeAvailability(EventAvailability a) => a switch
    {
        EventAvailability.Busy => EKEventAvailability.Busy,
        EventAvailability.Free => EKEventAvailability.Free,
        EventAvailability.Tentative => EKEventAvailability.Tentative,
        EventAvailability.Unavailable => EKEventAvailability.Unavailable,
        _ => EKEventAvailability.Busy
    };

    // ── Helpers ──────────────────────────────────────────────────────

    static (DateTimeOffset From, DateTimeOffset To) ResolveWindow(DateTimeOffset? start, DateTimeOffset? end)
    {
        if (start.HasValue && end.HasValue)
            return (start.Value, end.Value);
        if (start.HasValue)
            return (start.Value, start.Value.AddYears(1));
        if (end.HasValue)
            return (end.Value.AddYears(-1), end.Value);

        var now = DateTimeOffset.Now;
        return (now.AddMonths(-1), now.AddMonths(3));
    }

    static NSDate ToNsDate(DateTimeOffset dto) => (NSDate)dto.UtcDateTime;

    static DateTimeOffset ToDto(NSDate? date)
    {
        if (date == null)
            return default;
        return new DateTimeOffset((DateTime)date, TimeSpan.Zero);
    }

    static string? ToHex(CGColor? color)
    {
        var comps = color?.Components;
        if (comps == null || comps.Length < 3)
            return null;

        int r = (int)Math.Round(comps[0] * 255);
        int g = (int)Math.Round(comps[1] * 255);
        int b = (int)Math.Round(comps[2] * 255);
        return $"#{r:X2}{g:X2}{b:X2}";
    }

    static CGColor? ToCGColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return null;

        var s = hex.TrimStart('#');
        if (s.Length != 6 || !int.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var rgb))
            return null;

        var r = ((rgb >> 16) & 0xFF) / 255f;
        var g = ((rgb >> 8) & 0xFF) / 255f;
        var b = (rgb & 0xFF) / 255f;
        return new CGColor(r, g, b, 1f);
    }
}
#endif
