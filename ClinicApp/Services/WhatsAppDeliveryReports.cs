using System.Text.Json;
using ClinicApp.Data;

namespace ClinicApp.Services;

/// <summary>One delivery report from MSG91's "On Outbound Report Received" webhook.</summary>
public record WhatsAppDeliveryReport(string MessageId, string Status, string? Reason);

/// <summary>One person in a campaign, with the latest thing we know about their message.</summary>
public record WhatsAppRecipientStatus(string Name, string Status, string Css, string? Reason);

/// <summary>Reads MSG91 delivery reports and merges them with what was recorded when a campaign was sent.</summary>
public static class WhatsAppDeliveryReports
{
    // Marks messages sent by this app, so reports for anything else on the same MSG91 account are ignored.
    private const string IdPrefix = "pt_";

    public static string NewMessageId() => IdPrefix + Guid.NewGuid().ToString("N");

    /// <summary>One "to_and_components" entry. A dictionary, because the CRQID key is case-sensitive and must stay in capitals.</summary>
    public static Dictionary<string, object> BuildRecipient(string phone, string text, string messageId) => new()
    {
        ["to"] = new[] { phone },
        ["components"] = new { body_1 = new { type = "text", value = text } },
        ["CRQID"] = messageId
    };

    /// <summary>Reads a webhook body (one report or a list). Anything unrecognised is skipped, never thrown.</summary>
    public static List<WhatsAppDeliveryReport> Parse(string body)
    {
        var reports = new List<WhatsAppDeliveryReport>();
        try
        {
            using var document = JsonDocument.Parse(body);
            var items = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToList() : [document.RootElement];
            foreach (var item in items)
            {
                var id = Text(item, "crqid");
                var status = Text(item, "eventName")?.ToLowerInvariant() switch
                {
                    "sent" => "Sent",
                    "failed" => "Failed",
                    "delivered" => "Delivered",
                    "read" => "Read",
                    _ => null
                };
                if (id == null || status == null || id.Length > 64 || !id.StartsWith(IdPrefix, StringComparison.Ordinal)) continue;
                var reason = status == "Failed" ? Text(item, "reason") : null;
                reports.Add(new WhatsAppDeliveryReport(id, status, reason?.Length > 500 ? reason[..500] : reason));
            }
        }
        catch (JsonException) { }
        return reports;
    }

    /// <summary>Reports can repeat or arrive out of order, so a message only ever moves forward.</summary>
    public static bool IsNewer(string? current, string next) => Rank(next) > Rank(current);

    private static int Rank(string? status) => status switch
    {
        "Sent" => 1,
        "Failed" => 2,
        "Delivered" => 3,
        "Read" => 4,
        _ => 0
    };

    /// <summary>Everyone in a campaign log with their latest status. Never throws.</summary>
    public static List<WhatsAppRecipientStatus> GetRecipients(string? logDetail, IReadOnlyDictionary<string, WhatsAppDelivery> deliveries)
    {
        if (string.IsNullOrWhiteSpace(logDetail)) return new();
        try
        {
            using var document = JsonDocument.Parse(logDetail);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return new();
            return document.RootElement.EnumerateArray().Select(item =>
            {
                var status = Text(item, "Status") ?? "Unknown";
                if (status == "Queued with MSG91") status = "Queued";
                var reason = Text(item, "Error") ?? Text(item, "Reason");
                if (Text(item, "Id") is { } id && deliveries.TryGetValue(id, out var delivery))
                    (status, reason) = (delivery.Status, delivery.Reason);
                if (status == "Failed") reason ??= "No reason was given.";
                var css = status switch
                {
                    "Delivered" or "Read" => "badge-active",
                    "Sent" or "Simulated" => "badge-info",
                    "Failed" => "badge-danger",
                    _ => "badge-pending"
                };
                return new WhatsAppRecipientStatus(Text(item, "Name") ?? Text(item, "Phone") ?? "Recipient", status, css, reason);
            }).ToList();
        }
        catch (JsonException) { return new(); }
    }

    /// <summary>The report ids stored in a campaign log.</summary>
    public static IEnumerable<string> GetMessageIds(string? logDetail)
    {
        if (string.IsNullOrWhiteSpace(logDetail)) return [];
        try
        {
            using var document = JsonDocument.Parse(logDetail);
            return document.RootElement.ValueKind != JsonValueKind.Array ? []
                : document.RootElement.EnumerateArray().Select(item => Text(item, "Id")).OfType<string>().ToList();
        }
        catch (JsonException) { return []; }
    }

    private static string? Text(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString()!.Trim() : null;
}
