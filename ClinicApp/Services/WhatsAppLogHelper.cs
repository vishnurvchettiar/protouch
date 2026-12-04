using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace ClinicApp.Services;

/// <summary>
/// Extracted static helper for WhatsApp log badge rendering.
/// Kept public and static for testability.
/// </summary>
public static class WhatsAppLogHelper
{
    private static readonly HashSet<string> ValidCssClasses =
        ["badge-active", "badge-info", "badge-danger", "badge-pending"];

    /// <summary>
    /// Parses a JSON array string from WhatsApp log's LogDetail field and returns
    /// a list of (Label, Css) tuples for badge rendering.
    /// Never throws — returns empty list on any error (including invalid JSON).
    /// </summary>
    public static List<(string Label, string Css)> GetLogDetailBadges(string? logDetail)
    {
        if (string.IsNullOrWhiteSpace(logDetail))
            return new();

        try
        {
            var items = JsonSerializer.Deserialize<List<JsonElement>>(logDetail);
            if (items == null) return new();

            return items.Select(d =>
            {
                string status;
                if (d.TryGetProperty("Status", out var s))
                    status = s.GetString() ?? "Unknown";
                else
                    status = "Unknown";

                var css = status switch
                {
                    "Sent"      => "badge-active",
                    "Simulated" => "badge-info",
                    "Failed"    => "badge-danger",
                    _           => "badge-pending"
                };
                return (status, css);
            }).ToList();
        }
        catch
        {
            return new();
        }
    }

    /// <summary>Returns per-recipient failure reasons from a campaign log, if present.</summary>
    public static List<(string Recipient, string Error)> GetLogDetailErrors(string? logDetail)
    {
        if (string.IsNullOrWhiteSpace(logDetail)) return new();
        try
        {
            var items = JsonSerializer.Deserialize<List<JsonElement>>(logDetail);
            if (items == null) return new();
            return items.Where(item =>
                    item.TryGetProperty("Status", out var status) &&
                    string.Equals(status.GetString(), "Failed", StringComparison.OrdinalIgnoreCase))
                .Select(item =>
                {
                    var recipient = item.TryGetProperty("Name", out var name) ? name.GetString() : null;
                    var error = item.TryGetProperty("Error", out var value) ? value.GetString()
                        : item.TryGetProperty("Reason", out value) ? value.GetString() : null;
                    return (string.IsNullOrWhiteSpace(recipient) ? "Recipient" : recipient!,
                        string.IsNullOrWhiteSpace(error) ? "No provider reason was recorded." : error!);
                }).ToList();
        }
        catch { return new(); }
    }

    /// <summary>
    /// Formats a diet plan WhatsApp message for a specific client.
    /// </summary>
    public static string FormatDietPlanMessage(string clientName, string planText) =>
        $"Dear {clientName}, here is your personalised diet plan from Dr. Manjari:\n\n{planText}";
}
