using System.Text.Json;
using ClinicApp.Data;
using ClinicApp.Services;
using Xunit;

namespace ClinicApp.Tests;

/// <summary>MSG91 delivery reports: reading them, storing them and showing them per person.</summary>
public class WhatsAppDeliveryReportTests
{
    private static string Report(string id, string status, string reason = "") =>
        JsonSerializer.Serialize(new { crqid = id, eventName = status, reason, customerNumber = "919876543210", direction = "1" });

    [Fact]
    public void Recipient_SendsTheIdAsCapitalCrqid()
    {
        // Same serializer settings as JsonContent.Create, which would lower-case an ordinary property.
        var json = JsonSerializer.Serialize(WhatsAppDeliveryReports.BuildRecipient("919876543210", "Hi", "pt_1"),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("""{"to":["919876543210"],"components":{"body_1":{"type":"text","value":"Hi"}},"CRQID":"pt_1"}""", json);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1, null, \"x\"]")]
    [InlineData("""{"crqid":"","eventName":"delivered"}""")]
    [InlineData("""{"crqid":"someone_elses","eventName":"delivered"}""")]
    [InlineData("""{"crqid":"pt_1","eventName":"clicked"}""")]
    [InlineData("""{"crqid":5,"eventName":"read"}""")]
    public void Parse_SkipsWhatItDoesNotKnow(string body) => Assert.Empty(WhatsAppDeliveryReports.Parse(body));

    [Fact]
    public void Parse_ReadsOneReportOrAList()
    {
        Assert.Equal(new WhatsAppDeliveryReport("pt_1", "Failed", "131049: Not delivered"),
            Assert.Single(WhatsAppDeliveryReports.Parse(Report("pt_1", "failed", "131049: Not delivered"))));
        Assert.Equal(2, WhatsAppDeliveryReports.Parse($"[{Report("pt_1", "sent")},{Report("pt_2", "Read")}]").Count);
    }

    [Fact]
    public async Task LateAndRepeatedReports_NeverMoveAMessageBackwards()
    {
        var db = TestDbFactory.CreateInMemoryDb();
        var service = TestDbFactory.CreateClinicService(db);
        foreach (var status in new[] { "delivered", "sent", "read", "delivered", "failed" })
            await service.SaveDeliveryReportsAsync(WhatsAppDeliveryReports.Parse(Report("pt_1", status)));

        Assert.Equal("Read", Assert.Single(db.WhatsAppDeliveries).Status);
    }

    [Fact]
    public async Task Campaign_ShowsTheLatestStatusOfEachPerson()
    {
        var db = TestDbFactory.CreateInMemoryDb();
        var service = TestDbFactory.CreateClinicService(db);
        var log = new WhatsAppLog
        {
            LogDetail = """[{"Name":"A","Status":"Queued with MSG91","Id":"pt_a"},{"Name":"B","Status":"Queued with MSG91","Id":"pt_b"},{"Name":"C","Status":"Queued with MSG91"}]"""
        };
        await service.SaveDeliveryReportsAsync(WhatsAppDeliveryReports.Parse($"[{Report("pt_a", "delivered")},{Report("pt_b", "failed", "blocked")}]"));

        var people = WhatsAppDeliveryReports.GetRecipients(log.LogDetail, await service.GetDeliveriesAsync([log]));

        Assert.Equal(["Delivered", "Failed", "Queued"], people.Select(p => p.Status));
        Assert.Equal("blocked", people[1].Reason);
    }

    [Fact]
    public async Task WebhookSecret_StaysTheSameAndIsRequired()
    {
        var service = TestDbFactory.CreateClinicService(TestDbFactory.CreateInMemoryDb());
        Assert.False(await service.IsWebhookSecretAsync(""));
        var secret = await service.GetOrCreateWebhookSecretAsync();

        Assert.Equal(secret, await service.GetOrCreateWebhookSecretAsync());
        Assert.True(await service.IsWebhookSecretAsync(secret));
        Assert.False(await service.IsWebhookSecretAsync(secret + "x"));
    }
}
