using ClinicApp.Data;
using ClinicApp.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>A booked time is no longer offered, and cannot be booked twice even at the same instant.</summary>
public class BookingSlotTests
{
    private static readonly DateTime Day = ClinicTime.Today.AddDays(5);

    private static ClinicService NewService(string db) => new(TestDbFactory.CreateInMemoryDb(db),
        new ConfigurationBuilder().AddInMemoryCollection([new("WhatsApp:Mode", "Mock")]).Build(), NullLogger<ClinicService>.Instance);

    private static BookingRequest Request(DateTime start, string phone = "+919876543210") =>
        new() { FullName = "Test Person", PhoneNumber = phone, ServiceType = "Yoga", PreferredDate = start };

    [Fact]
    public void Schedule_SkipsTheBreakAndStopsBeforeClosing()
    {
        var starts = new BookingSchedule().StartsOn(Day).Select(start => start.Hour);
        Assert.Equal([9, 10, 11, 13, 14, 15, 16, 17], starts);
        Assert.Empty(new BookingSchedule { ClosedDays = [Day.DayOfWeek] }.StartsOn(Day));
        var halfDay = new BookingSchedule { Closes = new(10, 45), SlotMinutes = 30 }.StartsOn(Day);
        Assert.Equal(3, halfDay.Count());
    }

    [Fact]
    public async Task BookedTime_IsNotAvailable_UntilItIsCancelled()
    {
        var service = NewService(Guid.NewGuid().ToString());
        var free = (await service.GetBookingSlotsAsync(Day))[1];
        Assert.True(free.Available);
        Assert.Equal("10:00 AM", free.Label);

        var id = await service.SubmitBookingRequestAsync(Request(free.StartUtc));
        var after = await service.GetBookingSlotsAsync(Day);
        Assert.False(after[1].Available);
        Assert.True(after[0].Available && after[2].Available);
        await Assert.ThrowsAsync<ArgumentException>(() => service.SubmitBookingRequestAsync(Request(free.StartUtc, "+919876543211")));
        await Assert.ThrowsAsync<ArgumentException>(() => service.BookAppointmentAsync(new Appointment { UserId = "client", AppointmentDate = free.StartUtc }));

        await service.UpdateBookingRequestStatusAsync(id, "Cancelled");
        Assert.True((await service.GetBookingSlotsAsync(Day))[1].Available);
    }

    [Fact]
    public async Task TwentyPeopleAtOnce_OnlyOneGetsTheTime()
    {
        var db = Guid.NewGuid().ToString();
        var start = ClinicTime.ToUtc(Day.AddHours(10));
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(async () =>
        {
            try { await NewService(db).SubmitBookingRequestAsync(Request(start, $"+9198765000{i:00}")); return true; }
            catch (ArgumentException) { return false; }
        })));
        Assert.Single(results, booked => booked);
    }

    [Fact]
    public async Task Settings_AreSavedAndPeoplePerSlotIsRespected()
    {
        var service = NewService(Guid.NewGuid().ToString());
        await Assert.ThrowsAsync<ArgumentException>(() => service.SaveBookingScheduleAsync(new BookingSchedule { Closes = new(8, 0) }));
        await service.SaveBookingScheduleAsync(new BookingSchedule { PeoplePerSlot = 2 });
        var start = ClinicTime.ToUtc(Day.AddHours(10));

        await service.SubmitBookingRequestAsync(Request(start));
        Assert.True((await service.GetBookingSlotsAsync(Day))[1].Available);
        await service.SubmitBookingRequestAsync(Request(start, "+919876543211"));
        Assert.False((await service.GetBookingSlotsAsync(Day))[1].Available);
    }

    [Fact]
    public async Task OnePhoneNumber_CannotHoldMoreThanThreeTimes()
    {
        var service = NewService(Guid.NewGuid().ToString());
        for (var hour = 13; hour < 16; hour++) await service.SubmitBookingRequestAsync(Request(ClinicTime.ToUtc(Day.AddHours(hour))));
        await Assert.ThrowsAsync<ArgumentException>(() => service.SubmitBookingRequestAsync(Request(ClinicTime.ToUtc(Day.AddHours(16)))));
    }
}
