namespace ClinicApp.Services;

/// <summary>
/// The clinic's own time (India). Times are stored in UTC, and the server also runs in UTC, so ToLocalTime() and
/// DateTime.Now are 5½ hours behind the clinic. Use these instead wherever a person sees or types a time.
/// </summary>
public static class ClinicTime
{
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    public static DateTime Now => FromUtc(DateTime.UtcNow);

    /// <summary>Today's date at the clinic. Marked UTC so databases store the date itself without shifting it.</summary>
    public static DateTime Today => DateTime.SpecifyKind(Now.Date, DateTimeKind.Utc);

    /// <summary>A stored time, as the clinic's clock shows it.</summary>
    public static DateTime FromUtc(DateTime stored) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(stored, DateTimeKind.Utc), Zone);

    /// <summary>A time typed by someone at the clinic, ready to store.</summary>
    public static DateTime ToUtc(DateTime typed) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(typed, DateTimeKind.Unspecified), Zone);
}
