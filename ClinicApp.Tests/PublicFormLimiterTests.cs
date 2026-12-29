using ClinicApp.Data;
using ClinicApp.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>Public forms cannot be used to flood the clinic.</summary>
public class PublicFormLimiterTests
{
    [Fact]
    public void Limit_AppliesPerKeyAndEndsAfterAnHour()
    {
        var limiter = new PublicFormLimiter();
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        Assert.True(limiter.TryUse("a", 2, now));
        Assert.True(limiter.TryUse("a", 2, now.AddMinutes(30)));
        Assert.False(limiter.TryUse("a", 2, now.AddMinutes(59)));
        Assert.True(limiter.TryUse("b", 2, now.AddMinutes(59)));
        Assert.True(limiter.TryUse("a", 2, now.AddMinutes(60)));
        Assert.False(limiter.TryUse("a", 2, now.AddMinutes(61)));
    }

    [Fact]
    public async Task Bookings_AreLimitedPerPhoneAndClinicMessagesAreCapped()
    {
        var db = TestDbFactory.CreateInMemoryDb();
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("WhatsApp:Mode", "Mock"), new("WhatsApp:ClinicNumber", "9999999999")]).Build();
        var service = new ClinicService(db, config, NullLogger<ClinicService>.Instance, formLimiter: new PublicFormLimiter());
        var nextTime = DateTime.UtcNow.AddDays(1); // every booking gets its own slot
        Task<int> Book(string phone) => service.SubmitBookingRequestAsync(new BookingRequest
        { FullName = "Test Person", PhoneNumber = phone, ServiceType = "Yoga", PreferredDate = nextTime = nextTime.AddHours(1) });

        for (var i = 0; i < 3; i++) await Book("+919876543210");
        await Assert.ThrowsAsync<ArgumentException>(() => Book("+91 98765 43210"));

        for (var i = 0; i < 57; i++) await Book($"+9198765000{i:00}");
        await Assert.ThrowsAsync<ArgumentException>(() => Book("+919876599999"));

        Assert.Equal(60, db.BookingRequests.Count());
        Assert.Equal(20, db.WhatsAppLogs.Count());
    }
}
