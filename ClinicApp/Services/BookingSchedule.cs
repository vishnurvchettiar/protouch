using System.Text.Json;

namespace ClinicApp.Services;

/// <summary>One bookable time on a day. Label is in India time.</summary>
public record BookingSlot(DateTime StartUtc, string Label, bool Available);

/// <summary>When the clinic takes bookings. Edited in the admin Settings page; all times are India time.</summary>
public record BookingSchedule
{
    public TimeOnly Opens { get; init; } = new(9, 0);
    public TimeOnly Closes { get; init; } = new(18, 0);
    public TimeOnly BreakStarts { get; init; } = new(12, 0);
    public TimeOnly BreakEnds { get; init; } = new(13, 0);
    public int SlotMinutes { get; init; } = 60;
    public int PeoplePerSlot { get; init; } = 1;
    public DayOfWeek[] ClosedDays { get; init; } = [];

    /// <summary>The start times on a clinic date, in India time. Slots never run past closing or into the break.</summary>
    public IEnumerable<DateTime> StartsOn(DateTime clinicDate)
    {
        if (ClosedDays.Contains(clinicDate.DayOfWeek)) yield break;
        var closes = clinicDate.Date + Closes.ToTimeSpan();
        var breakStarts = clinicDate.Date + BreakStarts.ToTimeSpan();
        var breakEnds = clinicDate.Date + BreakEnds.ToTimeSpan();
        var start = clinicDate.Date + Opens.ToTimeSpan();
        while (start.AddMinutes(SlotMinutes) <= closes)
        {
            if (breakEnds > breakStarts && start < breakEnds && start.AddMinutes(SlotMinutes) > breakStarts)
            {
                start = breakEnds;
                continue;
            }
            yield return start;
            start = start.AddMinutes(SlotMinutes);
        }
    }

    /// <summary>What is wrong with these settings, or null when they are fine.</summary>
    public string? Problem() =>
        Closes <= Opens ? "Closing time must be after opening time."
        : BreakEnds < BreakStarts ? "The break must end after it starts."
        : SlotMinutes is < 10 or > 240 ? "Slot length must be between 10 and 240 minutes."
        : PeoplePerSlot is < 1 or > 50 ? "People per slot must be between 1 and 50."
        : ClosedDays.Distinct().Count() == 7 ? "The clinic must be open on at least one day."
        : null;

    public string ToJson() => JsonSerializer.Serialize(this);

    public static BookingSchedule FromJson(string? json)
    {
        try
        {
            var saved = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<BookingSchedule>(json);
            return saved != null && saved.Problem() == null ? saved : new BookingSchedule();
        }
        catch (JsonException) { return new BookingSchedule(); }
    }
}

/// <summary>Tells every open booking page that a time was taken or freed, so they all refresh at once.</summary>
public sealed class BookingChanges
{
    public event Action? Changed;
    public void Raise() => Changed?.Invoke();
}
