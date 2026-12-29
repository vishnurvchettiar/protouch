using System.Runtime.CompilerServices;
using ClinicApp.Services;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>People at the clinic see and type India time, whatever time zone the server uses.</summary>
public class ClinicTimeTests
{
    [Theory]
    [InlineData(DateTimeKind.Utc)]
    [InlineData(DateTimeKind.Unspecified)]
    public void StoredTime_IsShownInIndiaTime(DateTimeKind kind) =>
        Assert.Equal(new DateTime(2026, 12, 30, 0, 53, 0), ClinicTime.FromUtc(new DateTime(2026, 12, 29, 19, 23, 0, kind)));

    [Fact]
    public void TypedTime_ComesBackUnchanged()
    {
        var typed = new DateTime(2026, 12, 30, 10, 0, 0);
        Assert.Equal(new DateTime(2026, 12, 30, 4, 30, 0), ClinicTime.ToUtc(typed));
        Assert.Equal(typed, ClinicTime.FromUtc(ClinicTime.ToUtc(typed)));
    }

    [Theory]
    [InlineData("AdminDashboard.razor")]
    [InlineData("ClientDashboard.razor")]
    public void Dashboards_NeverUseTheServersClock(string page)
    {
        var text = File.ReadAllText(Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "ClinicApp", "Components", "Pages", page));
        foreach (var call in new[] { "ToLocalTime(", "ToUniversalTime(", "DateTime.Now", "DateTime.Today" })
            Assert.DoesNotContain(call, text);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
