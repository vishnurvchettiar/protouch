using Polly;
using Polly.CircuitBreaker;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Net;
using ClinicApp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Net.Http;
using System.Net.Http.Json;

namespace ClinicApp.Services;

public record CsvRecipient(string Name, string Phone);
public record CsvPreviewRow(string RecipientName, string RecipientPhone, string PersonalisedMessage, string? Warning = null);

/// <summary>Outcome of a bulk WhatsApp campaign.</summary>
public record CampaignResult(int Sent, int Simulated, int Failed, int Skipped, string Mode);

/// <summary>Outcome of asking for a one-time code. TestCode is only set in simulated mode.</summary>
public record OtpSendResult(bool Sent, string? Error, int RetryAfterSeconds, string? TestCode);

/// <summary>Outcome of checking a one-time code.</summary>
public record OtpVerifyResult(bool Ok, string? Error, int AttemptsLeft);

public class ClinicService
{
    private static readonly HttpClient MessagingHttp = CreateMessagingHttpClient();
    private readonly ApplicationDbContext _db;
    private readonly IConfiguration _config;
    private readonly IFileStorage? _fileStorage;
    private readonly ILogger<ClinicService> _logger;
    private readonly AdminNotificationService? _adminNotifications;

    // If MSG91 keeps failing, stop calling it for a minute instead of making every page wait for its timeout.
    // Messages are never retried automatically: a retry after a timeout could send the same message twice.
    private static readonly ResiliencePipeline<HttpResponseMessage> Msg91Breaker = new ResiliencePipelineBuilder<HttpResponseMessage>()
        .AddCircuitBreaker(new CircuitBreakerStrategyOptions<HttpResponseMessage>
        {
            FailureRatio = 0.8,
            MinimumThroughput = 4,
            SamplingDuration = TimeSpan.FromMinutes(2),
            BreakDuration = TimeSpan.FromMinutes(1),
            ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
                .Handle<HttpRequestException>().Handle<TaskCanceledException>()
                .HandleResult(response => (int)response.StatusCode >= 500)
        }).Build();

    private static async Task<HttpResponseMessage> SendToMsg91Async(HttpRequestMessage request)
    {
        try { return await Msg91Breaker.ExecuteAsync(async token => await MessagingHttp.SendAsync(request, token)); }
        catch (BrokenCircuitException ex)
        {
            throw new InvalidOperationException("MSG91 is not responding right now. Please try again in a minute.", ex);
        }
    }

    private static HttpClient CreateMessagingHttpClient()
    {
        var handler = new HttpClientHandler();
        var proxyUrl = Environment.GetEnvironmentVariable("FIXIE_URL");
        if (string.IsNullOrWhiteSpace(proxyUrl))
            proxyUrl = Environment.GetEnvironmentVariable("QUOTAGUARDSTATIC_URL");

        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out var proxyUri) ||
                (proxyUri.Scheme != Uri.UriSchemeHttp && proxyUri.Scheme != Uri.UriSchemeHttps) ||
                string.IsNullOrWhiteSpace(proxyUri.UserInfo))
                throw new InvalidOperationException("FIXIE_URL must be the authenticated HTTP proxy URL from Fixie.");

            var credentials = proxyUri.UserInfo.Split(':', 2);
            if (credentials.Length != 2)
                throw new InvalidOperationException("FIXIE_URL must include the proxy username and password.");

            handler.Proxy = new WebProxy(proxyUri.GetLeftPart(UriPartial.Authority))
            {
                Credentials = new NetworkCredential(
                    Uri.UnescapeDataString(credentials[0]),
                    Uri.UnescapeDataString(credentials[1]))
            };
            handler.UseProxy = true;
        }

        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    }

    // ==========================================
    // Task 2.1: IST timezone helper (cross-platform)
    // ==========================================
    private static readonly TimeZoneInfo IST = GetIst();
    private static TimeZoneInfo GetIst()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
        catch { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
    }

    private readonly PublicFormLimiter? _formLimiter;
    private readonly BookingChanges? _bookingChanges;

    public ClinicService(ApplicationDbContext db, IConfiguration config, ILogger<ClinicService> logger, IFileStorage? fileStorage = null, AdminNotificationService? adminNotifications = null, PublicFormLimiter? formLimiter = null, BookingChanges? bookingChanges = null)
    {
        _bookingChanges = bookingChanges;
        _formLimiter = formLimiter;
        _db = db;
        _config = config;
        _logger = logger;
        _fileStorage = fileStorage;
        _adminNotifications = adminNotifications;
    }

    // New: read runtime setting from DB; fallback to configuration
    public string GetWhatsAppMode()
    {
        string configured;
        try
        {
            var s = _db.Settings.FirstOrDefault(st => st.Key == "WhatsApp:Mode");
            configured = s != null && !string.IsNullOrEmpty(s.Value) ? s.Value : _config.GetValue<string>("WhatsApp:Mode") ?? "Mock";
        }
        catch { configured = _config.GetValue<string>("WhatsApp:Mode") ?? "Mock"; /* ignore if migrations not applied yet */ }
        return string.Equals(configured, "MSG91", StringComparison.OrdinalIgnoreCase) ? "MSG91" : "Mock";
    }

    /// <summary>True when verification codes are really sent (MSG91 SMS) instead of simulated.</summary>
    public bool IsOtpDeliveryLive() => GetWhatsAppMode() == "MSG91";

    public async Task SetSettingAsync(string key, string value)
    {
        var setting = await _db.Settings.FirstOrDefaultAsync(s => s.Key == key);
        if (setting == null)
        {
            setting = new Setting { Key = key, Value = value };
            _db.Settings.Add(setting);
        }
        else
        {
            setting.Value = value;
            _db.Settings.Update(setting);
        }
        await _db.SaveChangesAsync();
    }

    public async Task<string?> GetSettingAsync(string key)
    {
        var s = await _db.Settings.FirstOrDefaultAsync(st => st.Key == key);
        return !string.IsNullOrWhiteSpace(s?.Value) ? s.Value : _config[key];
    }

    private string GetMsg91Setting(string name)
    {
        var key = $"MSG91:{name}";
        var saved = _db.Settings.FirstOrDefault(s => s.Key == key)?.Value;
        return (!string.IsNullOrWhiteSpace(saved) ? saved : _config[key] ?? string.Empty).Trim();
    }

    /// <summary>Reports whether the MSG91 key exists without returning the secret to the UI.</summary>
    public bool HasMsg91AuthKey() => !string.IsNullOrWhiteSpace(GetMsg91Setting("AuthKey"));

    private (string AuthKey, string OtpTemplateId, string WhatsAppNumber, string WhatsAppTemplate, string WhatsAppLanguage) GetMsg91Config()
    {
        return (GetMsg91Setting("AuthKey"), GetMsg91Setting("OtpTemplateId"), GetMsg91Setting("WhatsAppIntegratedNumber"),
            GetMsg91Setting("WhatsAppTemplateName"), GetMsg91Setting("WhatsAppTemplateLanguage") is { Length: > 0 } language ? language : "en");
    }

    private static string Msg91InternationalPhone(string? raw)
    {
        var number = new string((raw ?? string.Empty).Where(c => c is >= '0' and <= '9').ToArray());
        if (number.StartsWith("00", StringComparison.Ordinal)) number = number[2..];
        // ProTouch client numbers are Indian local numbers; MSG91's integrated WhatsApp
        // sender can be international, so preserve its country code in E.164 digits.
        if (number.Length == 10) number = "91" + number;
        if (number.Length is < 8 or > 15 || number[0] == '0')
            throw new ArgumentException("Enter a valid mobile number with country code.", nameof(raw));
        return number;
    }

    private async Task SendMsg91OtpAsync(string mobile, string otp)
    {
        var config = GetMsg91Config();
        if (string.IsNullOrWhiteSpace(config.AuthKey) || string.IsNullOrWhiteSpace(config.OtpTemplateId))
            throw new InvalidOperationException("Add the MSG91 Auth Key and approved SMS OTP Template ID in Settings first.");
        var url = $"https://control.msg91.com/api/v5/otp?template_id={Uri.EscapeDataString(config.OtpTemplateId)}&mobile={Uri.EscapeDataString(mobile)}&otp={Uri.EscapeDataString(otp)}&otp_length={OtpDigits}&otp_expiry=5";
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("authkey", config.AuthKey);
        request.Content = JsonContent.Create(new { });
        using var response = await SendToMsg91Async(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode || !IsMsg91Success(body))
            throw new InvalidOperationException($"MSG91 could not send the OTP (HTTP {(int)response.StatusCode}). Check the auth key, SMS template and account balance.");
    }

    private async Task SendMsg91WhatsAppBulkAsync(IEnumerable<(string Phone, string Message, string Id)> messages)
    {
        var config = GetMsg91Config();
        if (string.IsNullOrWhiteSpace(config.AuthKey) || string.IsNullOrWhiteSpace(config.WhatsAppNumber) || string.IsNullOrWhiteSpace(config.WhatsAppTemplate))
            throw new InvalidOperationException("Configure the MSG91 Auth Key, integrated WhatsApp number and approved WhatsApp template in Settings first.");
        var recipients = messages.Select(item => WhatsAppDeliveryReports.BuildRecipient(
            Msg91InternationalPhone(item.Phone), NormalizeWhatsAppTemplateValue(item.Message), item.Id)).ToArray();
        if (recipients.Length == 0) return;
        var payload = new
        {
            integrated_number = Msg91InternationalPhone(config.WhatsAppNumber),
            content_type = "template",
            payload = new
            {
                messaging_product = "whatsapp",
                type = "template",
                template = new
                {
                    name = config.WhatsAppTemplate,
                    language = new { code = config.WhatsAppLanguage, policy = "deterministic" },
                    to_and_components = recipients
                }
            }
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://control.msg91.com/api/v5/whatsapp/whatsapp-outbound-message/bulk/");
        request.Headers.TryAddWithoutValidation("authkey", config.AuthKey);
        request.Headers.Accept.ParseAdd("application/json");
        request.Content = JsonContent.Create(payload);
        using var response = await SendToMsg91Async(request);
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode || !IsMsg91Success(body))
        {
            var detail = string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body.Trim();
            if (detail?.Length > 800) detail = detail[..800] + "…";
            throw new InvalidOperationException($"MSG91 WhatsApp send failed (HTTP {(int)response.StatusCode}): {detail}");
        }
    }

    // MSG91 rejects line breaks in a WhatsApp template's text parameter. Campaign
    // previews keep their formatting; flatten only the value sent to the provider.
    private static string NormalizeWhatsAppTemplateValue(string value) =>
        Regex.Replace(value ?? string.Empty, @"\s+", " ").Trim();

    private static bool IsMsg91Success(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("hasError", out var hasError) && hasError.ValueKind == JsonValueKind.True) return false;
            if (root.TryGetProperty("status", out var status)) return string.Equals(status.GetString(), "success", StringComparison.OrdinalIgnoreCase);
            if (root.TryGetProperty("type", out var type)) return string.Equals(type.GetString(), "success", StringComparison.OrdinalIgnoreCase);
            return false;
        }
        catch (JsonException) { return false; }
    }

    // ==========================================
    // Client Profiles Operations
    // ==========================================
    public async Task<List<ClientProfile>> GetAllClientsAsync()
    {
        var profiles = await _db.ClientProfiles
            .ToListAsync();
        var users = await LoadUsersAsync(profiles.Select(profile => profile.UserId));
        foreach (var profile in profiles)
            profile.User = users.GetValueOrDefault(profile.UserId);
        profiles = profiles.OrderBy(profile => profile.User?.FullName ?? string.Empty).ToList();

        var userIds = profiles.Select(p => p.UserId).ToList();
        var photoKeys = userIds.Select(id => $"ClientPhoto:{id}").ToList();
        var photoSettings = (await _db.Settings
            .Where(s => photoKeys.Contains(s.Key))
            .ToListAsync())
            .ToDictionary(setting => setting.Key, setting => setting.Value);

        foreach (var profile in profiles)
        {
            var key = $"ClientPhoto:{profile.UserId}";
            profile.ProfilePhotoUrl = photoSettings.TryGetValue(key, out var url) ? url : string.Empty;
        }
        return profiles;
    }

    public async Task<ClientProfile?> GetClientProfileByUserIdAsync(string userId)
    {
        var profile = await _db.ClientProfiles
            .FirstOrDefaultAsync(cp => cp.UserId == userId);
        if (profile != null)
        {
            profile.User = await _db.Users.FindAsync(userId);
            profile.ProfilePhotoUrl = await GetClientPhotoAsync(userId) ?? string.Empty;
        }
        return profile;
    }

    public async Task UpdateClientProfileAsync(ClientProfile profile)
    {
        var existing = await _db.ClientProfiles.FindAsync(profile.Id);
        if (existing != null)
        {
            existing.Height = profile.Height;
            existing.StartWeight = profile.StartWeight;
            existing.TargetWeight = profile.TargetWeight;
            existing.WaistInches = profile.WaistInches;
            existing.ChestInches = profile.ChestInches;
            existing.HipsInches = profile.HipsInches;
            existing.ArmsInches = profile.ArmsInches;
            existing.DoctorNotes = profile.DoctorNotes;
            existing.IsActive = profile.IsActive;
            await _db.SaveChangesAsync();
        }
    }

    // ==========================================
    // UpdateClientDietPlanAsync — Requirement 11.1, 11.2, 11.3
    // ==========================================
    /// <summary>
    /// Updates the DietPlan field on a client's profile.
    /// Throws InvalidOperationException if the profile does not exist.
    /// </summary>
    public async Task UpdateClientDietPlanAsync(string userId, string dietPlan)
    {
        var profile = await _db.ClientProfiles
            .FirstOrDefaultAsync(cp => cp.UserId == userId);

        if (profile == null)
            throw new InvalidOperationException(
                $"Client profile not found for userId: {userId}");

        profile.DietPlan = dietPlan;
        await _db.SaveChangesAsync();
    }

    public async Task EnsureClientProfileExistsAsync(string userId, double startWeight = 70.0, double targetWeight = 65.0, double height = 170.0)
    {
        var exists = await _db.ClientProfiles.AnyAsync(cp => cp.UserId == userId);
        if (!exists)
        {
            try
            {
                var profile = new ClientProfile
                {
                    UserId = userId,
                    StartWeight = startWeight,
                    TargetWeight = targetWeight,
                    Height = height,
                    JoiningDate = DateTime.UtcNow,
                    IsActive = true
                };
                _db.ClientProfiles.Add(profile);
                await _db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                // Profile was created by a concurrent request — safe to ignore
            }
        }
    }

    public async Task<string?> GetClientPhotoAsync(string userId)
    {
        return await GetSettingAsync($"ClientPhoto:{userId}");
    }

    public async Task SetClientPhotoAsync(string userId, string relativePath)
    {
        await SetSettingAsync($"ClientPhoto:{userId}", relativePath);
    }

    // ==========================================
    // Task 4.4: Phone normalisation (Requirement 18)
    // ==========================================

    /// <summary>
    /// Normalise an Indian phone number to E.164 10-digit format (no country code),
    /// then prepend 91 for whatsapp.me links. Returns empty string on failure.
    /// </summary>
    public static string NormalisePhone(string? phone)
    {
        // Only extract ASCII digits (0-9), not Unicode lookalike digit chars
        var digits = new string((phone ?? string.Empty).Where(c => c >= '0' && c <= '9').ToArray());

        // Strip leading 00
        if (digits.StartsWith("00"))
            digits = digits[2..];

        // Strip leading 91 if result would be > 10 digits
        if (digits.Length > 10 && digits.StartsWith("91"))
            digits = digits[2..];

        // Must be exactly 10 digits now
        if (digits.Length != 10)
            return string.Empty;

        return "91" + digits;
    }

    /// <summary>
    /// Builds a WhatsApp address for an Indian mobile number ("whatsapp:+91XXXXXXXXXX").
    /// Returns null when the number is not a valid 10-digit Indian mobile number.
    /// Addresses that already start with "whatsapp:" are passed through unchanged.
    /// </summary>
    public static string? ToWhatsAppAddress(string? raw)
    {
        var trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.StartsWith("whatsapp:", StringComparison.OrdinalIgnoreCase))
            return trimmed.Length > "whatsapp:".Length ? "whatsapp:" + trimmed["whatsapp:".Length..].Trim() : null;

        var normalised = NormalisePhone(trimmed);
        return string.IsNullOrEmpty(normalised) ? null : "whatsapp:+" + normalised;
    }

    public string BuildWhatsAppLink(string phone, string message)
    {
        var normalized = NormalisePhone(phone);
        if (string.IsNullOrEmpty(normalized))
        {
            _logger.LogError("BuildWhatsAppLink: could not normalise phone number '{Phone}'", phone);
            return string.Empty;
        }
        return $"https://wa.me/{normalized}?text={Uri.EscapeDataString(message ?? string.Empty)}";
    }

    public string BuildClinicWhatsAppLink(string message) =>
        BuildWhatsAppLink(_config["WhatsApp:ClinicNumber"] ?? string.Empty, message);

    public async Task<List<ApplicationUser>> GetUsersWithPhoneAsync()
    {
        return await _db.Users.Where(u => u.PhoneNumber != null && u.PhoneNumber != "")
            .OrderBy(u => u.FullName).ToListAsync();
    }

    // ==========================================
    // Daily Logs Operations
    // ==========================================
    public async Task<List<DailyLog>> GetClientDailyLogsAsync(string userId)
    {
        return await _db.DailyLogs
            .Where(dl => dl.UserId == userId)
            .OrderByDescending(dl => dl.LogDate)
            .ToListAsync();
    }

    public async Task AddDailyLogAsync(DailyLog log)
    {
        _db.DailyLogs.Add(log);
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Task 2.5: UpdateDailyLogAsync — upsert with macro validation (Req 7.4, 7.5, 8.3, 8.4)
    // ==========================================
    public async Task UpdateDailyLogAsync(DailyLog log)
    {
        // Validate UserId is not null or empty
        if (string.IsNullOrEmpty(log.UserId))
            throw new ArgumentException("UserId must not be null or empty.", nameof(log));

        // Validate Weight is positive
        if (log.Weight <= 0)
            throw new ArgumentException("Weight must be greater than zero.", nameof(log));

        // Validate LogDate is not in the future (beyond today)
        if (log.LogDate.Date > ClinicTime.Today)
            throw new ArgumentException("LogDate cannot be in the future.", nameof(log));

        // Validate individual macro values are non-negative and ≤ 100
        if (log.CarbsPercentage < 0 || log.ProteinPercentage < 0 || log.FatPercentage < 0 || log.VegPercentage < 0)
            throw new InvalidOperationException("Macro percentages cannot be negative.");

        if (log.CarbsPercentage > 100 || log.ProteinPercentage > 100 || log.FatPercentage > 100 || log.VegPercentage > 100)
            throw new InvalidOperationException("Macro percentages cannot exceed 100.");

        // Validate macro sum = 100
        var macroSum = log.CarbsPercentage + log.ProteinPercentage + log.FatPercentage + log.VegPercentage;
        if (macroSum != 100)
            throw new InvalidOperationException($"Macro percentages must sum to 100. Got {macroSum}.");

        // Try find by UserId + LogDate (upsert semantics)
        var existing = await _db.DailyLogs
            .FirstOrDefaultAsync(d => d.UserId == log.UserId && d.LogDate == log.LogDate);

        if (existing != null)
        {
            existing.Weight = log.Weight;
            existing.WaistInches = log.WaistInches;
            existing.ChestInches = log.ChestInches;
            existing.HipsInches = log.HipsInches;
            existing.ArmsInches = log.ArmsInches;
            existing.DietNotes = log.DietNotes;
            existing.MealPhotoUrl = log.MealPhotoUrl;
            existing.CarbsPercentage = log.CarbsPercentage;
            existing.ProteinPercentage = log.ProteinPercentage;
            existing.FatPercentage = log.FatPercentage;
            existing.VegPercentage = log.VegPercentage;
            existing.LoggedAt = DateTime.UtcNow;
            // Copy the Id back so caller can detect update vs insert
            log.Id = existing.Id;
        }
        else
        {
            // If log has an Id > 0 it might be an existing record by PK
            if (log.Id > 0)
            {
                var byId = await _db.DailyLogs.FindAsync(log.Id);
                if (byId != null)
                {
                    byId.Weight = log.Weight;
                    byId.WaistInches = log.WaistInches;
                    byId.ChestInches = log.ChestInches;
                    byId.HipsInches = log.HipsInches;
                    byId.ArmsInches = log.ArmsInches;
                    byId.DietNotes = log.DietNotes;
                    byId.MealPhotoUrl = log.MealPhotoUrl;
                    byId.CarbsPercentage = log.CarbsPercentage;
                    byId.ProteinPercentage = log.ProteinPercentage;
                    byId.FatPercentage = log.FatPercentage;
                    byId.VegPercentage = log.VegPercentage;
                    byId.LoggedAt = DateTime.UtcNow;
                }
                else
                {
                    _db.DailyLogs.Add(log);
                }
            }
            else
            {
                _db.DailyLogs.Add(log);
            }
        }

        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Task 2.3: GetAllMealLogsAsync (Req 5.2, 5.4, 5.5)
    // ==========================================
    public async Task<List<DailyLog>> GetAllMealLogsAsync(int page = 1, int pageSize = 20)
    {
        var filtered = await _db.DailyLogs
            .Where(dl => dl.MealPhotoUrl != null && dl.MealPhotoUrl != "")
            .OrderByDescending(dl => dl.LogDate)
            .ThenByDescending(dl => dl.Id)
            .Skip((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 100))
            .Take(Math.Clamp(pageSize, 1, 100))
            .ToListAsync();

        // Populate User navigation properties
        foreach (var log in filtered)
        {
            if (log.User == null && !string.IsNullOrEmpty(log.UserId))
            {
                log.User = await _db.Users.FindAsync(log.UserId);
            }
        }

        return filtered;
    }

    public async Task SubmitMealPhotoAsync(string userId, string photoUrl, string? notes)
    {
        var cleanNotes = notes?.Trim() ?? string.Empty;
        _db.MealSubmissions.Add(new MealSubmission
        {
            UserId = userId,
            PhotoUrl = photoUrl,
            Notes = cleanNotes.Length <= 1000 ? cleanNotes : cleanNotes[..1000],
            SubmittedAtUtc = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();
    }

    public async Task<List<MealSubmission>> GetClientMealSubmissionsAsync(string userId) =>
        await _db.MealSubmissions
            .Where(meal => meal.UserId == userId)
            .OrderByDescending(meal => meal.SubmittedAtUtc)
            .Take(30)
            .ToListAsync();

    public async Task<List<MealSubmission>> GetAllMealSubmissionsAsync(int page = 1, int pageSize = 20)
    {
        var meals = await _db.MealSubmissions
            .OrderByDescending(meal => meal.SubmittedAtUtc)
            .Skip(Math.Max(0, page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        var users = await LoadUsersAsync(meals.Select(meal => meal.UserId));
        foreach (var meal in meals) meal.User = users.GetValueOrDefault(meal.UserId);
        return meals;
    }

    public async Task DeleteMealSubmissionAsync(int id)
    {
        var meal = await _db.MealSubmissions.FindAsync(id);
        if (meal == null) throw new KeyNotFoundException($"Meal submission {id} was not found.");
        _db.MealSubmissions.Remove(meal);
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Task 2.4: DeleteDailyLogAsync (Req 5.3)
    // ==========================================
    public async Task DeleteDailyLogAsync(int logId)
    {
        var log = await _db.DailyLogs.FindAsync(logId);
        if (log == null)
        {
            _logger.LogError("DeleteDailyLogAsync: DailyLog with Id={LogId} not found.", logId);
            throw new KeyNotFoundException($"DailyLog with Id {logId} was not found.");
        }
        _db.DailyLogs.Remove(log);
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Attendance & Treatments Operations
    // ==========================================
    public async Task<List<AttendanceRecord>> GetClientAttendanceAsync(string userId)
    {
        return await _db.AttendanceRecords
            .Where(ar => ar.UserId == userId)
            .OrderByDescending(ar => ar.CheckInTime)
            .ToListAsync();
    }

    public async Task<List<AttendanceRecord>> GetAllAttendanceAsync()
    {
        var records = await _db.AttendanceRecords
            .OrderByDescending(ar => ar.CheckInTime)
            .ToListAsync();
        var users = await LoadUsersAsync(records.Select(record => record.UserId));
        foreach (var record in records) record.User = users.GetValueOrDefault(record.UserId);
        return records;
    }

    public async Task LogCheckInAsync(string userId, string treatment, string therapist, string notes, DateTime? nextAppointmentDate = null, DateTime? visitDate = null)
    {
        var record = new AttendanceRecord
        {
            UserId = userId,
            CheckInTime = visitDate?.ToUniversalTime() ?? DateTime.UtcNow,
            TreatmentReceived = treatment,
            Therapist = therapist,
            Notes = notes,
            NextAppointmentDate = nextAppointmentDate,
            Status = "Checked In"
        };
        _db.AttendanceRecords.Add(record);
        await _db.SaveChangesAsync();
    }

    public async Task LogCheckOutAsync(int recordId, string notes)
    {
        var record = await _db.AttendanceRecords.FindAsync(recordId);
        if (record != null)
        {
            record.CheckOutTime = DateTime.UtcNow;
            record.Status = "Completed";
            if (!string.IsNullOrEmpty(notes))
            {
                record.Notes += " | Checkout notes: " + notes;
            }
            await _db.SaveChangesAsync();
        }
    }

    // ==========================================
    // Task 2.1: DeleteAttendanceRecordAsync (Req 3.7, 3.8)
    // ==========================================
    public async Task DeleteAttendanceRecordAsync(int recordId)
    {
        var record = await _db.AttendanceRecords.FindAsync(recordId);
        if (record == null)
        {
            _logger.LogError("DeleteAttendanceRecordAsync: AttendanceRecord with Id={RecordId} not found.", recordId);
            return; // no-op if not found per spec
        }
        _db.AttendanceRecords.Remove(record);
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Task 2.2: UpdateAttendanceRecordAsync (Req 3.1–3.5)
    // ==========================================
    public async Task UpdateAttendanceRecordAsync(AttendanceRecord record)
    {
        // Validation
        if (string.IsNullOrWhiteSpace(record.Therapist))
            throw new ArgumentException("Therapist must not be empty.", nameof(record));

        if (!string.IsNullOrEmpty(record.Notes) && record.Notes.Length > 2000)
            throw new ArgumentException("Notes must be 2000 characters or fewer.", nameof(record));

        if (record.CheckOutTime.HasValue && record.CheckOutTime.Value < record.CheckInTime)
            throw new ArgumentException("Check-out time must not be before check-in time.", nameof(record));

        var existing = await _db.AttendanceRecords.FindAsync(record.Id);
        if (existing == null)
        {
            _logger.LogError("UpdateAttendanceRecordAsync: AttendanceRecord with Id={RecordId} not found.", record.Id);
            throw new KeyNotFoundException($"AttendanceRecord with Id {record.Id} was not found.");
        }

        existing.TreatmentReceived = record.TreatmentReceived;
        existing.Therapist = record.Therapist;
        existing.Notes = record.Notes;
        existing.NextAppointmentDate = record.NextAppointmentDate;
        existing.CheckOutTime = record.CheckOutTime;
        existing.Status = record.Status;
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Appointments Operations
    // ==========================================
    public async Task<List<Appointment>> GetClientAppointmentsAsync(string userId)
    {
        return await _db.Appointments
            .Where(ap => ap.UserId == userId)
            .OrderBy(ap => ap.AppointmentDate)
            .ToListAsync();
    }

    public async Task<List<Appointment>> GetAllAppointmentsAsync()
    {
        var appointments = await _db.Appointments
            .OrderByDescending(ap => ap.AppointmentDate)
            .ToListAsync();
        var users = await LoadUsersAsync(appointments.Select(appointment => appointment.UserId));
        foreach (var appointment in appointments) appointment.User = users.GetValueOrDefault(appointment.UserId);
        return appointments;
    }

    private const string ScheduleKey = "Booking:Schedule";

    // Checking a time and saving the booking must happen together, or two people could take the same slot.
    private static readonly SemaphoreSlim BookingLock = new(1, 1);

    public async Task<BookingSchedule> GetBookingScheduleAsync() =>
        BookingSchedule.FromJson(await GetSettingAsync(ScheduleKey));

    public async Task SaveBookingScheduleAsync(BookingSchedule schedule)
    {
        if (schedule.Problem() is { } problem) throw new ArgumentException(problem);
        await SetSettingAsync(ScheduleKey, schedule.ToJson());
        _bookingChanges?.Raise();
    }

    /// <summary>The times on a clinic date. A time is unavailable when it is full or starts in less than an hour.</summary>
    public async Task<List<BookingSlot>> GetBookingSlotsAsync(DateTime clinicDate)
    {
        var schedule = await GetBookingScheduleAsync();
        var starts = schedule.StartsOn(clinicDate).Select(ClinicTime.ToUtc).ToList();
        if (starts.Count == 0) return new();
        var taken = await GetTakenTimesAsync(starts[0].AddMinutes(-schedule.SlotMinutes), starts[^1].AddMinutes(schedule.SlotMinutes));
        var earliest = DateTime.UtcNow.AddHours(1);
        return starts.Select(start => new BookingSlot(start, ClinicTime.FromUtc(start).ToString("h:mm tt"),
            start >= earliest && !IsFull(schedule, taken, start))).ToList();
    }

    private async Task<List<DateTime>> GetTakenTimesAsync(DateTime afterUtc, DateTime beforeUtc)
    {
        var requests = await _db.BookingRequests
            .Where(b => b.PreferredDate > afterUtc && b.PreferredDate < beforeUtc && b.Status != "Cancelled")
            .Select(b => b.PreferredDate).ToListAsync();
        var appointments = await _db.Appointments
            .Where(a => a.AppointmentDate > afterUtc && a.AppointmentDate < beforeUtc && a.Status != "Cancelled")
            .Select(a => a.AppointmentDate).ToListAsync();
        return requests.Concat(appointments).ToList();
    }

    // Counts anything that overlaps the slot, so older bookings at odd times such as 10:30 are respected too.
    private static bool IsFull(BookingSchedule schedule, List<DateTime> taken, DateTime startUtc) =>
        taken.Count(time => Math.Abs((time - startUtc).TotalMinutes) < schedule.SlotMinutes) >= schedule.PeoplePerSlot;

    /// <summary>Saves a booking only if its time is still free.</summary>
    private async Task SaveIfTimeIsFreeAsync(DateTime startUtc, Action add)
    {
        await BookingLock.WaitAsync();
        try
        {
            var schedule = await GetBookingScheduleAsync();
            var taken = await GetTakenTimesAsync(startUtc.AddMinutes(-schedule.SlotMinutes), startUtc.AddMinutes(schedule.SlotMinutes));
            if (IsFull(schedule, taken, startUtc))
                throw new ArgumentException("Sorry, that time has just been booked. Please choose another time.");
            add();
            await _db.SaveChangesAsync();
        }
        finally { BookingLock.Release(); }
        _bookingChanges?.Raise();
    }

    public async Task BookAppointmentAsync(Appointment appointment)
    {
        await SaveIfTimeIsFreeAsync(appointment.AppointmentDate, () => _db.Appointments.Add(appointment));
        if (_adminNotifications != null)
        {
            var client = await _db.Users.FindAsync(appointment.UserId);
            var clientName = client?.FullName ?? client?.UserName ?? "A client";
            var appointmentTime = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(appointment.AppointmentDate, DateTimeKind.Utc), IST);
            await _adminNotifications.PublishAsync(new AdminNotification(
                "appointment", "New appointment request",
                $"{clientName} requested {appointment.TreatmentType} for {appointmentTime:ddd, d MMM · h:mm tt}.",
                DateTime.UtcNow));
        }
    }

    public async Task UpdateAppointmentStatusAsync(int id, string status)
    {
        var appt = await _db.Appointments.FindAsync(id);
        if (appt != null)
        {
            appt.Status = status;
            await _db.SaveChangesAsync();
            _bookingChanges?.Raise();
        }
    }

    // ==========================================
    // Task 2.2: BuildReminderMessage (Req 2.1–2.4)
    // ==========================================
    public static string BuildReminderMessage(string clientName, string treatmentType, DateTime appointmentDateUtc)
    {
        var ist = GetIst();
        var localTime = TimeZoneInfo.ConvertTimeFromUtc(appointmentDateUtc, ist);
        var name = string.IsNullOrWhiteSpace(clientName) ? "Valued Client" : clientName;
        var treatment = string.IsNullOrWhiteSpace(treatmentType) ? "your appointment" : treatmentType;
        return $"""
            Hello {name}, this is a reminder from ProTouch Physio - Slimming Clinic.

            Your appointment for {treatment} is scheduled for tomorrow at {localTime:dd MMM yyyy, hh:mm tt}.

            📍 Row H. No. 22, Kasliwal Bhagyoday, Beed By-pass, Ch. Sambhajinagar.
            📞 96735 30031

            Reply STOP to unsubscribe.
            """;
    }

    // ==========================================
    // Task 2.3: UpdateAppointmentReminderSentAsync (Req 1.4, 3.3)
    // ==========================================
    public async Task UpdateAppointmentReminderSentAsync(int appointmentId, bool sent)
    {
        var appt = await _db.Appointments.FindAsync(appointmentId);
        if (appt == null) return;
        appt.ReminderSent = sent;
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Task 2.4: GetUpcomingAppointmentsForReminderAsync (Req 1.2, 1.4)
    // ==========================================
    public async Task<List<Appointment>> GetUpcomingAppointmentsForReminderAsync()
    {
        var now = DateTime.UtcNow;
        var windowStart = now.AddHours(23);
        var windowEnd = now.AddHours(25);

        var appointments = await _db.Appointments
            .Where(a =>
                (a.Status == "Scheduled" || a.Status == "Confirmed") &&
                !a.ReminderSent &&
                a.AppointmentDate >= windowStart &&
                a.AppointmentDate <= windowEnd)
            .ToListAsync();
        var users = await LoadUsersAsync(appointments.Select(appointment => appointment.UserId));
        foreach (var appointment in appointments) appointment.User = users.GetValueOrDefault(appointment.UserId);
        return appointments;
    }

    // ==========================================
    // Req 6.1 / 6.2: Log appointment reminder to WhatsAppLogs
    // ==========================================
    public async Task LogAppointmentReminderAsync(string phone, string message, bool isManual)
    {
        var audience = isManual
            ? "Appointment Reminder (Manual)"
            : "Appointment Reminder (Auto)";

        _db.WhatsAppLogs.Add(new WhatsAppLog
        {
            TargetAudience = audience,
            MessageTemplate = message,
            RecipientCount = 1,
            SentAt = DateTime.UtcNow,
            Status = "Sent",
            LogDetail = System.Text.Json.JsonSerializer.Serialize(
                new[] { new { Phone = phone, Status = "Sent" } })
        });
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Task 3.1: SubmitBookingRequestAsync (Req 14.1–14.9)
    // ==========================================
    private static readonly Regex IndianPhonePattern = new(@"^[6-9]\d{9}$", RegexOptions.Compiled);

    public async Task<int> SubmitBookingRequestAsync(BookingRequest request)
    {
        // Switches for the public forms: set Features__Bookings or Features__Feedback to false to pause one.
        if (!_config.GetValue("Features:Bookings", true))
            throw new ArgumentException("Online booking is paused right now. Please call or WhatsApp the clinic.");

        // Validate FullName (2–100 chars)
        if (string.IsNullOrWhiteSpace(request.FullName) || request.FullName.Trim().Length < 2 || request.FullName.Trim().Length > 100)
            throw new ArgumentException("Full name must be between 2 and 100 characters.", nameof(request));

        var phoneDigits = BookingPhone.Format(request.PhoneNumber);
        if (phoneDigits == null)
            throw new ArgumentException("Enter a phone number with its country code.", nameof(request));
        request.PhoneNumber = phoneDigits;

        // Validate ServiceType non-empty
        if (string.IsNullOrWhiteSpace(request.ServiceType))
            throw new ArgumentException("Service type must be selected.", nameof(request));

        // Validate Notes length (max 1000 chars)
        if (request.Notes != null && request.Notes.Length > 1000)
            throw new ArgumentException("Notes must not exceed 1000 characters.", nameof(request));

        // Validate PreferredDate: 1 hour to 90 days in the future
        var now = DateTime.UtcNow;
        var minDate = now.AddHours(1);
        var maxDate = now.AddDays(90);
        if (request.PreferredDate < minDate || request.PreferredDate > maxDate)
            throw new ArgumentException("Preferred date must be between 1 hour and 90 days from now.", nameof(request));

        // This form is public: stop bots from filling the booking list.
        if (_formLimiter != null)
        {
            if (!_formLimiter.TryUse($"booking:{request.PhoneNumber}", 3))
                throw new ArgumentException("We already have your recent booking requests and will contact you. Please call us if it is urgent.");
            if (!_formLimiter.TryUse("booking", 60))
                throw new ArgumentException("We are receiving too many requests right now. Please call us or try again later.");
        }

        // Set defaults
        request.Status = "Pending";
        request.SubmittedAt = DateTime.UtcNow;

        // One person may not hold many future times, or a single visitor could fill the whole calendar.
        var alreadyHeld = await _db.BookingRequests.CountAsync(b =>
            b.PhoneNumber == request.PhoneNumber && b.PreferredDate > now && b.Status != "Cancelled");
        if (alreadyHeld >= 3)
            throw new ArgumentException("This number already has 3 upcoming bookings. Please call us to change one.");

        await SaveIfTimeIsFreeAsync(request.PreferredDate, () => _db.BookingRequests.Add(request));

        if (_adminNotifications != null)
        {
            var preferredIst = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(request.PreferredDate, DateTimeKind.Utc), IST);
            await _adminNotifications.PublishAsync(new AdminNotification(
                "booking", "New booking request",
                $"{request.FullName} requested {request.ServiceType} for {preferredIst:ddd, d MMM · h:mm tt}.",
                DateTime.UtcNow));
        }

        // Notify clinic via WhatsApp with retry logic (up to 3 attempts, 20s interval)
        var clinicNumber = _config["WhatsApp:ClinicNumber"] ?? string.Empty;
        // Each message can cost money, so the clinic gets at most 20 an hour. Every booking is still in the dashboard.
        if (!string.IsNullOrWhiteSpace(clinicNumber) && _formLimiter?.TryUse("booking-message", 20) != false)
        {
            var preferredIst = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(request.PreferredDate, DateTimeKind.Utc), IST);
            var notificationMsg = $"📅 New Booking Request!\nName: {request.FullName}\nPhone: {request.PhoneNumber}\nService: {request.ServiceType}\nPreferred Date: {preferredIst:dd MMM yyyy, hh:mm tt} IST\nNotes: {request.Notes}";
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await SendWhatsAppMessageAsync(clinicNumber, notificationMsg);
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "WhatsApp notification attempt {Attempt} failed for booking {BookingId}.", attempt, request.Id);
                    if (attempt < 3)
                        await Task.Delay(TimeSpan.FromSeconds(20));
                }
            }
        }

        return request.Id;
    }

    // ==========================================
    // Task 3.2: GetAllBookingRequestsAsync (Req 16.1)
    // ==========================================
    public async Task<List<BookingRequest>> GetAllBookingRequestsAsync()
    {
        return await _db.BookingRequests
            .OrderByDescending(br => br.SubmittedAt)
            .ToListAsync();
    }

    // ==========================================
    // Task 3.3: UpdateBookingRequestStatusAsync (Req 16.2, 16.3)
    // ==========================================
    public async Task UpdateBookingRequestStatusAsync(int id, string newStatus)
    {
        var booking = await _db.BookingRequests.FindAsync(id);
        if (booking == null)
            throw new KeyNotFoundException($"BookingRequest with Id {id} was not found.");

        // Enforce valid transitions
        var validTransitions = new Dictionary<string, HashSet<string>>
        {
            ["Pending"] = new HashSet<string> { "Confirmed", "Cancelled" },
            ["Confirmed"] = new HashSet<string> { "Cancelled" },
            ["Cancelled"] = new HashSet<string>()
        };

        if (!validTransitions.TryGetValue(booking.Status, out var allowedNext) || !allowedNext.Contains(newStatus))
            throw new InvalidOperationException($"Transition from '{booking.Status}' to '{newStatus}' is not allowed.");

        booking.Status = newStatus;
        await _db.SaveChangesAsync();
        _bookingChanges?.Raise();
    }

    // ==========================================
    // Billing & Payment Notifications Operations
    // ==========================================
    public async Task<List<PaymentNotification>> GetClientPaymentsAsync(string userId)
    {
        return await _db.PaymentNotifications
            .Where(pn => pn.UserId == userId)
            .OrderByDescending(pn => pn.BillingDate)
            .ToListAsync();
    }

    public async Task<List<PaymentNotification>> GetAllPaymentsAsync()
    {
        var payments = await _db.PaymentNotifications
            .OrderByDescending(pn => pn.BillingDate)
            .ToListAsync();
        var users = await LoadUsersAsync(payments.Select(payment => payment.UserId));
        foreach (var payment in payments) payment.User = users.GetValueOrDefault(payment.UserId);
        return payments;
    }

    public async Task<decimal> GetPendingInvoiceTotalAsync()
    {
        return await _db.PaymentNotifications
            .Where(payment => !payment.IsPaid)
            .SumAsync(payment => (decimal?)payment.Amount) ?? 0m;
    }

    public Task<List<string>> GetClientsWithPendingInvoicesAsync()
    {
        return _db.PaymentNotifications
            .Where(payment => !payment.IsPaid)
            .Select(payment => payment.UserId)
            .Distinct()
            .ToListAsync();
    }

    public async Task CreateInvoiceAsync(string userId, decimal amount, string description)
    {
        var invoice = new PaymentNotification
        {
            UserId = userId,
            Amount = amount,
            Description = description,
            BillingDate = DateTime.UtcNow,
            IsPaid = false,
            IsTriggered = false
        };
        _db.PaymentNotifications.Add(invoice);
        await _db.SaveChangesAsync();
        if (_adminNotifications != null)
            await _adminNotifications.PublishAsync(new AdminNotification(
                "payment", "Fee updated", "A new invoice was added.", DateTime.UtcNow));
    }

    public async Task TriggerPaymentAlertAsync(int invoiceId)
    {
        var invoice = await _db.PaymentNotifications
            .FirstOrDefaultAsync(i => i.Id == invoiceId);

        if (invoice != null)
        {
            invoice.User = await _db.Users.FindAsync(invoice.UserId);
            invoice.IsTriggered = true;
            invoice.TriggeredAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            string phone = invoice.User?.PhoneNumber ?? "9999999999";
            string clientName = invoice.User?.FullName ?? "Client";
            string msg = $"Hello {clientName}, this is an automated reminder from Slimming & Physio Clinic. Your payment of {invoice.Amount:C} is due for: {invoice.Description}. Please settle as soon as possible.";

            var log = new WhatsAppLog
            {
                TargetAudience = $"Single Client Payment Alert ({clientName})",
                MessageTemplate = msg,
                RecipientCount = 1,
                SentAt = DateTime.UtcNow,
                Status = "Sent",
                LogDetail = JsonSerializer.Serialize(new[] { new { Name = clientName, Phone = phone, Status = "Delivered" } })
            };
            _db.WhatsAppLogs.Add(log);
            await _db.SaveChangesAsync();
        }
    }

    public async Task MarkInvoiceAsPaidAsync(int invoiceId)
    {
        var invoice = await _db.PaymentNotifications.FindAsync(invoiceId);
        if (invoice != null && !invoice.IsPaid)
        {
            invoice.IsPaid = true;
            await _db.SaveChangesAsync();
            if (_adminNotifications != null)
                await _adminNotifications.PublishAsync(new AdminNotification(
                    "payment", "Fee updated", "An invoice was marked as settled.", DateTime.UtcNow));
        }
    }

    // ==========================================
    // Bulk WhatsApp Logs & Operations
    // ==========================================
    public async Task DeleteClientDataAsync(string userId)
    {
        _db.MealSubmissions.RemoveRange(_db.MealSubmissions.Where(m => m.UserId == userId));
        var logs = _db.DailyLogs.Where(d => d.UserId == userId);
        _db.DailyLogs.RemoveRange(logs);

        var visits = _db.AttendanceRecords.Where(a => a.UserId == userId);
        _db.AttendanceRecords.RemoveRange(visits);

        var appts = _db.Appointments.Where(a => a.UserId == userId);
        _db.Appointments.RemoveRange(appts);

        var payments = _db.PaymentNotifications.Where(p => p.UserId == userId);
        _db.PaymentNotifications.RemoveRange(payments);

        var profiles = _db.ClientProfiles.Where(c => c.UserId == userId);
        _db.ClientProfiles.RemoveRange(profiles);

        var documents = _db.DietPlanDocuments.Where(document => document.ClientUserId == userId);
        _db.DietPlanDocuments.RemoveRange(documents);

        // MongoDB does not enforce relational cascade deletes, so remove the
        // Identity child documents explicitly when a client account is deleted.
        _db.UserClaims.RemoveRange(_db.UserClaims.Where(claim => claim.UserId == userId));
        _db.UserLogins.RemoveRange(_db.UserLogins.Where(login => login.UserId == userId));
        _db.UserTokens.RemoveRange(_db.UserTokens.Where(token => token.UserId == userId));
        _db.UserRoles.RemoveRange(_db.UserRoles.Where(role => role.UserId == userId));

        var photoKey = $"ClientPhoto:{userId}";
        var photoSetting = await _db.Settings.FirstOrDefaultAsync(s => s.Key == photoKey);
        if (photoSetting != null) _db.Settings.Remove(photoSetting);

        var uploadedFiles = await _db.StoredFiles.Where(file => file.Path.Contains(userId)).ToListAsync();
        _db.StoredFiles.RemoveRange(uploadedFiles);

        await _db.SaveChangesAsync();
        if (_fileStorage != null)
            await _fileStorage.DeleteOwnerAsync(userId);
    }

    public async Task<List<WhatsAppLog>> GetWhatsAppLogsAsync()
    {
        return await _db.WhatsAppLogs
            .OrderByDescending(wl => wl.SentAt)
            .ToListAsync();
    }

    public async Task<List<WhatsAppLog>> GetRecentWhatsAppLogsAsync(int take = 8)
    {
        return await _db.WhatsAppLogs
            .OrderByDescending(log => log.SentAt)
            .Take(Math.Clamp(take, 1, 50))
            .ToListAsync();
    }

    // Reports for one message can arrive at the same moment; handle them one at a time so none is lost.
    private static readonly SemaphoreSlim DeliveryReportLock = new(1, 1);

    /// <summary>Stores delivery reports from the MSG91 webhook.</summary>
    public async Task SaveDeliveryReportsAsync(IEnumerable<WhatsAppDeliveryReport> reports)
    {
        await DeliveryReportLock.WaitAsync();
        try
        {
            foreach (var report in reports)
            {
                var delivery = await _db.WhatsAppDeliveries.FindAsync(report.MessageId);
                if (!WhatsAppDeliveryReports.IsNewer(delivery?.Status, report.Status)) continue;
                if (delivery == null) _db.WhatsAppDeliveries.Add(delivery = new WhatsAppDelivery { Id = report.MessageId });
                delivery.Status = report.Status;
                delivery.Reason = report.Reason;
                delivery.UpdatedAtUtc = DateTime.UtcNow;
            }
            await _db.SaveChangesAsync();
        }
        finally { DeliveryReportLock.Release(); }
    }

    /// <summary>Delivery reports received so far for the messages in these campaign logs, by message id.</summary>
    public async Task<Dictionary<string, WhatsAppDelivery>> GetDeliveriesAsync(IEnumerable<WhatsAppLog> logs)
    {
        var found = new Dictionary<string, WhatsAppDelivery>();
        foreach (var ids in logs.SelectMany(log => WhatsAppDeliveryReports.GetMessageIds(log.LogDetail)).Distinct().Chunk(500))
            foreach (var delivery in await _db.WhatsAppDeliveries.AsNoTracking().Where(d => ids.Contains(d.Id)).ToListAsync())
                found[delivery.Id] = delivery;
        return found;
    }

    private const string WebhookSecretKey = "MSG91:WebhookSecret";

    /// <summary>The secret part of the webhook address, created the first time it is needed.</summary>
    public async Task<string> GetOrCreateWebhookSecretAsync()
    {
        var secret = await GetSettingAsync(WebhookSecretKey);
        if (!string.IsNullOrWhiteSpace(secret)) return secret;
        secret = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        await SetSettingAsync(WebhookSecretKey, secret);
        return secret;
    }

    public async Task<bool> IsWebhookSecretAsync(string candidate)
    {
        var secret = await GetSettingAsync(WebhookSecretKey);
        return !string.IsNullOrWhiteSpace(secret) && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(secret), System.Text.Encoding.UTF8.GetBytes(candidate));
    }

    public Task<int> GetWhatsAppLogCountAsync() => _db.WhatsAppLogs.CountAsync();

    public async Task LogManualWhatsAppCampaignAsync(string audienceType, string templateText, List<ApplicationUser> recipients)
    {
        var details = recipients.Select(u => new
        {
            Name = u.FullName,
            Phone = u.PhoneNumber,
            Status = "Prepared for WhatsApp"
        }).ToList();

        _db.WhatsAppLogs.Add(new WhatsAppLog
        {
            TargetAudience = audienceType,
            MessageTemplate = templateText,
            RecipientCount = recipients.Count,
            SentAt = DateTime.UtcNow,
            Status = "Prepared",
            LogDetail = JsonSerializer.Serialize(details)
        });
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Helper: build opt-out footer
    // ==========================================
    private async Task<string> GetOptOutFooterAsync()
    {
        var footer = await GetSettingAsync("WhatsApp:OptOutFooter");
        return string.IsNullOrWhiteSpace(footer) ? "Reply STOP to unsubscribe." : footer;
    }

    private static string AppendOptOutFooter(string body, string footer, out bool truncated)
    {
        truncated = false;
        const int maxLength = 4096;
        var suffix = "\n\n" + footer;
        if (body.Length + suffix.Length > maxLength)
        {
            var allowedBodyLength = maxLength - suffix.Length;
            body = body[..Math.Max(0, allowedBodyLength)];
            truncated = true;
        }
        return body + suffix;
    }

    // ==========================================
    // Task 4.1: WhatsApp campaigns with opt-out footer (Req 9.1–9.4)
    // ==========================================

    // Task 4.2: CSV preview (Req 10.1–10.6)
    public async Task<List<CsvPreviewRow>> PreviewCsvCampaignAsync(string template, IEnumerable<CsvRecipient> recipients)
    {
        var footer = await GetOptOutFooterAsync();
        var rows = new List<CsvPreviewRow>();
        var seenPhones = new HashSet<string>();
        foreach (var recipient in recipients)
        {
            var name = string.IsNullOrWhiteSpace(recipient.Name) ? "{{Name}}" : recipient.Name;
            var personalised = template
                .Replace("{{Name}}", name)
                .Replace("{Name}", name);
            AppendOptOutFooter(personalised, footer, out _);
            var finalMessage = personalised + "\n\n" + footer;
            string? warning = null;
            var normalised = NormalisePhone(recipient.Phone);
            if (string.IsNullOrEmpty(normalised))
                warning = "Invalid phone number. This recipient will be skipped.";
            else if (!seenPhones.Add(normalised))
                warning = "Duplicate number. Only the first one is sent.";
            rows.Add(new CsvPreviewRow(recipient.Name, recipient.Phone, finalMessage, warning));
        }
        // No DB writes — pure preview
        return rows;
    }

    // Task 4.3: CSV campaign with delay + progress (Req 11.1–11.4)
    public async Task<CampaignResult> SendCsvWhatsAppCampaignAsync(
        string campaignName,
        string template,
        IEnumerable<CsvRecipient> recipients,
        IProgress<(int sent, int failed, int total)>? progress = null)
    {
        var footer = await GetOptOutFooterAsync();
        var mode = GetWhatsAppMode();

        // Read delay setting
        var delayMs = 1000;
        var delaySetting = await GetSettingAsync("WhatsApp:BulkDelayMs");
        if (int.TryParse(delaySetting, out var parsedDelay) && parsedDelay >= 100 && parsedDelay <= 60000)
            delayMs = parsedDelay;

        // Skip blank numbers and repeats so nobody is messaged twice.
        var seen = new HashSet<string>();
        var recipientList = new List<CsvRecipient>();
        var skipped = 0;
        var dispatchDetails = new List<object>();
        foreach (var r in recipients.Where(r => !string.IsNullOrWhiteSpace(r.Phone)))
        {
            var key = NormalisePhone(r.Phone);
            if (!string.IsNullOrEmpty(key) && !seen.Add(key))
            {
                skipped++;
                dispatchDetails.Add(new { Name = r.Name, Phone = r.Phone, Status = "Skipped", Error = "Duplicate number" });
                continue;
            }
            recipientList.Add(r);
        }

        var total = recipientList.Count;
        var sent = 0;
        var failed = 0;
        var simulated = 0;

        if (mode == "MSG91")
        {
            var validBatch = new List<(CsvRecipient Recipient, string Message, string Id)>();
            foreach (var recipient in recipientList)
            {
                if (CanonicalPhone(recipient.Phone) == null)
                {
                    failed++;
                    dispatchDetails.Add(new { Name = recipient.Name, Phone = recipient.Phone, Status = "Failed", Error = "Not a valid mobile number." });
                    continue;
                }
                var message = template.Replace("{{Name}}", string.IsNullOrWhiteSpace(recipient.Name) ? "there" : recipient.Name)
                    .Replace("{Name}", string.IsNullOrWhiteSpace(recipient.Name) ? "there" : recipient.Name);
                validBatch.Add((recipient, AppendOptOutFooter(message, footer, out _), WhatsAppDeliveryReports.NewMessageId()));
            }

            foreach (var batch in validBatch.Chunk(100))
            {
                try
                {
                    await SendMsg91WhatsAppBulkAsync(batch.Select(item => (item.Recipient.Phone, item.Message, item.Id)));
                    sent += batch.Length;
                    dispatchDetails.AddRange(batch.Select(item => (object)new { Name = item.Recipient.Name, Phone = item.Recipient.Phone, Status = "Queued with MSG91", item.Id }));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "MSG91 WhatsApp bulk request failed for {Count} recipients", batch.Length);
                    failed += batch.Length;
                    dispatchDetails.AddRange(batch.Select(item => (object)new { Name = item.Recipient.Name, Phone = item.Recipient.Phone, Status = "Failed", Error = ex.Message }));
                }
                progress?.Report((sent, failed, total));
                if (delayMs > 0 && batch.Length == 100) await Task.Delay(delayMs);
            }
        }
        else
        {
            foreach (var recipient in recipientList)
            {
                var message = template.Replace("{{Name}}", string.IsNullOrWhiteSpace(recipient.Name) ? "there" : recipient.Name)
                    .Replace("{Name}", string.IsNullOrWhiteSpace(recipient.Name) ? "there" : recipient.Name);
                var messageWithFooter = AppendOptOutFooter(message, footer, out _);
                try
                {
                    await SendWhatsAppMessageAsync(recipient.Phone, messageWithFooter);
                    simulated++;
                    dispatchDetails.Add(new { Name = recipient.Name, Phone = recipient.Phone, Status = "Simulated" });
                }
                catch (Exception ex)
                {
                    failed++;
                    dispatchDetails.Add(new { Name = recipient.Name, Phone = recipient.Phone, Status = "Failed", Error = ex.Message });
                }
                progress?.Report((simulated, failed, total));
            }
        }

        var status = failed > 0 && sent + simulated == 0 ? $"Failed ({failed} failed)"
                   : failed > 0 ? $"Partial ({failed} failed)"
                   : mode == "MSG91" ? "Bulk campaign queued with MSG91"
                   : "Bulk campaign simulated";
        _db.WhatsAppLogs.Add(new WhatsAppLog
        {
            TargetAudience = campaignName,
            MessageTemplate = template,
            RecipientCount = sent + simulated,
            SentAt = DateTime.UtcNow,
            Status = status,
            LogDetail = JsonSerializer.Serialize(dispatchDetails)
        });
        await _db.SaveChangesAsync();

        return new CampaignResult(sent, simulated, failed, skipped, mode);
    }

    // ==========================================
    // One-time codes for sign up and password reset
    // ==========================================
    private const int OtpDigits = 6;
    private static readonly TimeSpan OtpLifetime = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan OtpResendCooldown = TimeSpan.FromSeconds(30);
    private const int OtpMaxPerHour = 5;
    private const int OtpMaxWrongTries = 5;
    private static readonly TimeSpan OtpLockout = TimeSpan.FromMinutes(15);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (int Wrong, DateTime Since)> OtpWrongTries = new();

    /// <summary>The one form of a phone number used to compare and key numbers: "91" plus 10 digits, or null if invalid.</summary>
    public static string? CanonicalPhone(string? raw)
    {
        var n = NormalisePhone(raw);
        return string.IsNullOrEmpty(n) ? null : n;
    }

    /// <summary>"+91 •••• ••210" style mask for showing where a code was sent.</summary>
    public static string MaskPhone(string? raw)
    {
        var c = CanonicalPhone(raw);
        return c == null ? "your mobile number" : $"+91 ••••• ••{c[^3..]}";
    }

    private static string NewOtpCode() =>
        System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, (int)Math.Pow(10, OtpDigits)).ToString($"D{OtpDigits}");

    private static string HashOtp(string phone, string code)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{phone}:{code}"));
        return Convert.ToHexString(bytes);
    }

    /// <summary>True when another account already uses this mobile number, however it was typed.</summary>
    public async Task<bool> IsPhoneRegisteredAsync(string? phone, string? exceptUserId = null)
        => await FindUserByPhoneAsync(phone, exceptUserId) != null;

    /// <summary>Finds the account that uses this mobile number, comparing numbers in their canonical form.</summary>
    public async Task<ApplicationUser?> FindUserByPhoneAsync(string? phone, string? exceptUserId = null)
    {
        var canon = CanonicalPhone(phone);
        if (canon == null) return null;
        var users = await _db.Users.AsNoTracking()
            .Where(u => u.PhoneNumber != null && u.PhoneNumber != "")
            .ToListAsync();
        return users.FirstOrDefault(u => u.Id != exceptUserId && CanonicalPhone(u.PhoneNumber) == canon);
    }

    public async Task<ClientInvitation> CreateClientInvitationAsync(
        string fullName, string email, string phone, double startWeight, double targetWeight, double height, string? doctorNotes)
    {
        var canonicalPhone = CanonicalPhone(phone) ?? throw new ArgumentException("Enter a valid 10-digit mobile number.", nameof(phone));
        var canonicalEmail = email.Trim();
        var now = DateTime.UtcNow;

        // Expired pending records cannot be used and should not accumulate.
        var expiredInvitations = await _db.ClientInvitations
            .Where(invitation => invitation.Status == "Pending" && invitation.ExpiresAtUtc <= now)
            .ToListAsync();
        if (expiredInvitations.Count > 0)
            _db.ClientInvitations.RemoveRange(expiredInvitations);

        var pendingEmail = await _db.ClientInvitations.FirstOrDefaultAsync(invitation =>
            invitation.Email == canonicalEmail && invitation.Status == "Pending" && invitation.ExpiresAtUtc > now);
        if (pendingEmail != null && pendingEmail.PhoneNumber != canonicalPhone)
            throw new InvalidOperationException("An active invitation already uses this email address.");

        // Replace every pending link for this recipient with a new ID. The old
        // URL therefore stays invalid even when an invite is regenerated early.
        var previousInvitations = await _db.ClientInvitations
            .Where(invitation => invitation.Status == "Pending" &&
                (invitation.PhoneNumber == canonicalPhone || invitation.Email == canonicalEmail))
            .ToListAsync();
        if (previousInvitations.Count > 0)
            _db.ClientInvitations.RemoveRange(previousInvitations);

        var invitation = new ClientInvitation
        {
            FullName = fullName.Trim(),
            Email = canonicalEmail,
            PhoneNumber = canonicalPhone,
            StartWeight = startWeight,
            TargetWeight = targetWeight,
            Height = height,
            DoctorNotes = (doctorNotes ?? string.Empty).Trim(),
            Status = "Pending",
            ActivationCode = NewOtpCode(),
            InvitedAtUtc = now,
            ExpiresAtUtc = now.AddHours(1)
        };
        _db.ClientInvitations.Add(invitation);
        await _db.SaveChangesAsync();
        return invitation;
    }

    public async Task<List<ClientInvitation>> GetPendingClientInvitationsAsync(int take = 50)
    {
        var now = DateTime.UtcNow;
        var expiredInvitations = await _db.ClientInvitations
            .Where(invitation => invitation.Status == "Pending" && invitation.ExpiresAtUtc <= now)
            .ToListAsync();
        if (expiredInvitations.Count > 0)
        {
            _db.ClientInvitations.RemoveRange(expiredInvitations);
            await _db.SaveChangesAsync();
        }

        return await _db.ClientInvitations
            .Where(invitation => invitation.Status == "Pending" && invitation.ExpiresAtUtc > now)
            .OrderByDescending(invitation => invitation.InvitedAtUtc)
            .Take(Math.Clamp(take, 1, 100))
            .ToListAsync();
    }

    public async Task<bool> DeleteClientInvitationAsync(Guid invitationId)
    {
        var invitation = await _db.ClientInvitations.FindAsync(invitationId);
        if (invitation == null) return false;
        _db.ClientInvitations.Remove(invitation);
        await _db.SaveChangesAsync();
        return true;
    }

    public async Task<ClientInvitation?> GetActiveClientInvitationAsync(Guid id) =>
        await _db.ClientInvitations.FirstOrDefaultAsync(invitation =>
            invitation.Id == id && invitation.Status == "Pending" && invitation.ExpiresAtUtc > DateTime.UtcNow);

    /// <summary>
    /// Checks the activation code the clinic gave the client. Returns null when it is right, otherwise the message to show.
    /// Five wrong tries lock the invitation for 15 minutes.
    /// </summary>
    public string? CheckActivationCode(ClientInvitation invitation, string? code)
    {
        if (string.IsNullOrEmpty(invitation.ActivationCode))
            return "This invitation has no activation code. Ask the clinic to send you a fresh link.";

        var key = $"invitation:{invitation.Id}";
        var now = DateTime.UtcNow;
        if (OtpWrongTries.TryGetValue(key, out var tries) && now - tries.Since > OtpLockout)
        {
            OtpWrongTries.TryRemove(key, out _);
            tries = default;
        }
        if (tries.Wrong >= OtpMaxWrongTries)
            return "Too many wrong codes. Try again in 15 minutes or ask the clinic for a fresh link.";

        if (string.Equals(invitation.ActivationCode, (code ?? "").Trim(), StringComparison.Ordinal))
        {
            OtpWrongTries.TryRemove(key, out _);
            return null;
        }
        OtpWrongTries.AddOrUpdate(key, (1, now), (_, t) => (t.Wrong + 1, now));
        return "That activation code is not correct. Check the code the clinic gave you.";
    }

    public async Task<bool> AcceptClientInvitationAsync(Guid id)
    {
        var invitation = await GetActiveClientInvitationAsync(id);
        if (invitation == null) return false;
        invitation.Status = "Accepted";
        invitation.AcceptedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return true;
    }

    /// <summary>
    /// Sends a 6 digit code to the number by SMS. Limits: one code every 30 seconds and five an hour per number.
    /// Codes are stored hashed, last 5 minutes and work once.
    /// </summary>
    public async Task<OtpSendResult> SendOtpAsync(string? phone)
    {
        var canon = CanonicalPhone(phone);
        if (canon == null) return new OtpSendResult(false, "Enter a valid 10-digit mobile number.", 0, null);

        // OTPs may only go to a known account phone or an active invite's phone. This keeps this
        // service from becoming a way to send codes to arbitrary numbers supplied by a caller.
        var hasAccount = await IsPhoneRegisteredAsync(canon);
        var hasActiveInvitation = await _db.ClientInvitations.AnyAsync(invitation =>
            invitation.PhoneNumber == canon && invitation.Status == "Pending" && invitation.ExpiresAtUtc > DateTime.UtcNow);
        if (!hasAccount && !hasActiveInvitation)
            return new OtpSendResult(false, "This number is not linked to an active client invitation or account.", 0, null);

        var now = DateTime.UtcNow;
        var recent = await _db.PhoneOtps.Where(o => o.PhoneNumber == canon && o.CreatedAt >= now.AddHours(-1))
            .OrderByDescending(o => o.CreatedAt).ToListAsync();
        if (recent.Count > 0)
        {
            var wait = (int)Math.Ceiling((recent[0].CreatedAt + OtpResendCooldown - now).TotalSeconds);
            if (wait > 0) return new OtpSendResult(false, $"Please wait {wait} seconds before asking for another code.", wait, null);
        }
        if (recent.Count >= OtpMaxPerHour)
            return new OtpSendResult(false, "Too many codes were requested for this number. Try again in an hour.", 3600, null);

        var code = NewOtpCode();
        foreach (var old in recent.Where(o => !o.IsUsed)) old.IsUsed = true; // only the newest code works
        _db.PhoneOtps.Add(new PhoneOtp
        {
            PhoneNumber = canon,
            Code = HashOtp(canon, code),
            ExpiresAt = now + OtpLifetime,
            CreatedAt = now
        });
        OtpWrongTries.TryRemove(canon, out _);
        await _db.SaveChangesAsync();

        var mode = GetWhatsAppMode();
        string status;
        if (mode == "MSG91")
        {
            try
            {
                await SendMsg91OtpAsync(canon, code);
                status = "Accepted";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "MSG91 could not send a verification code to {Phone}", MaskPhone(canon));
                _db.WhatsAppLogs.Add(new WhatsAppLog
                {
                    TargetAudience = "Verification code",
                    MessageTemplate = $"Verification code to {MaskPhone(canon)} failed",
                    RecipientCount = 1,
                    SentAt = now,
                    Status = "Failed",
                    LogDetail = JsonSerializer.Serialize(new[] { new { Phone = MaskPhone(canon), Status = "Failed", Reason = ex.Message } })
                });
                await _db.SaveChangesAsync();
                return new OtpSendResult(false, ex.Message, 0, null);
            }
        }
        else
        {
            status = "Simulated";
            _logger.LogWarning("Messaging is in test mode. The verification code for {Phone} was not sent.", MaskPhone(canon));
        }

        // The log records that a code was sent, never the code itself.
        _db.WhatsAppLogs.Add(new WhatsAppLog
        {
            TargetAudience = mode == "MSG91" ? "SMS verification code" : "Verification code (simulated)",
            MessageTemplate = $"Verification code sent to {MaskPhone(canon)}",
            RecipientCount = 1,
            SentAt = now,
            Status = status,
            LogDetail = JsonSerializer.Serialize(new[] { new { Phone = MaskPhone(canon), Status = status } })
        });
        await _db.SaveChangesAsync();

        return new OtpSendResult(true, null, (int)OtpResendCooldown.TotalSeconds, mode == "MSG91" ? null : code);
    }

    /// <summary>Checks a code. Five wrong tries lock the number for 15 minutes.</summary>
    public async Task<OtpVerifyResult> VerifyOtpAsync(string? phone, string? code)
    {
        var canon = CanonicalPhone(phone);
        code = (code ?? "").Trim();
        if (canon == null || code.Length != OtpDigits || !code.All(char.IsAsciiDigit))
            return new OtpVerifyResult(false, $"Enter the {OtpDigits}-digit code.", OtpMaxWrongTries);

        var now = DateTime.UtcNow;
        if (OtpWrongTries.TryGetValue(canon, out var tries))
        {
            if (now - tries.Since > OtpLockout) OtpWrongTries.TryRemove(canon, out _);
            else if (tries.Wrong >= OtpMaxWrongTries)
                return new OtpVerifyResult(false, "Too many wrong codes. Try again in 15 minutes, or ask for a new code then.", 0);
        }

        var otp = await _db.PhoneOtps
            .Where(o => o.PhoneNumber == canon && !o.IsUsed && o.ExpiresAt >= now)
            .OrderByDescending(o => o.CreatedAt)
            .FirstOrDefaultAsync();

        if (otp == null)
            return new OtpVerifyResult(false, "That code has expired. Ask for a new one.", OtpMaxWrongTries);

        if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(otp.Code), System.Text.Encoding.UTF8.GetBytes(HashOtp(canon, code))))
        {
            var wrong = OtpWrongTries.AddOrUpdate(canon, _ => (1, now), (_, t) => (t.Wrong + 1, t.Since)).Wrong;
            var left = Math.Max(0, OtpMaxWrongTries - wrong);
            return new OtpVerifyResult(false, left > 0 ? $"That code is not right. {left} {(left == 1 ? "try" : "tries")} left." : "Too many wrong codes. Try again in 15 minutes.", left);
        }

        otp.IsUsed = true;
        OtpWrongTries.TryRemove(canon, out _);
        await _db.SaveChangesAsync();
        return new OtpVerifyResult(true, null, OtpMaxWrongTries);
    }

    // ==========================================
    // WhatsApp sending wrapper (bulk) — Task 4.1 footer added
    // ==========================================
    public async Task SendWhatsAppMessageAsync(string toPhone, string messageText)
    {
        var mode = GetWhatsAppMode();
        if (mode == "MSG91")
        {
            var messageId = WhatsAppDeliveryReports.NewMessageId();
            await SendMsg91WhatsAppBulkAsync(new[] { (toPhone, messageText, messageId) });
            _db.WhatsAppLogs.Add(new WhatsAppLog
            {
                TargetAudience = $"Single: {toPhone}", MessageTemplate = messageText, RecipientCount = 1,
                SentAt = DateTime.UtcNow, Status = "Queued with MSG91",
                LogDetail = JsonSerializer.Serialize(new[] { new { Phone = MaskPhone(NormalisePhone(toPhone)), Status = "Queued", Id = messageId } })
            });
            await _db.SaveChangesAsync();
            return;
        }

        // Mock path
        var logMock = new WhatsAppLog
        {
            TargetAudience = $"Single (Simulated): {toPhone}",
            MessageTemplate = messageText,
            RecipientCount = 1,
            SentAt = DateTime.UtcNow,
            Status = "Simulated",
            LogDetail = JsonSerializer.Serialize(new[] { new { Phone = toPhone, Status = "Simulated" } })
        };
        _db.WhatsAppLogs.Add(logMock);
        await _db.SaveChangesAsync();
    }

    // Task 4.3: Bulk campaign with delay + progress (Req 11.1–11.4)
    public async Task SendBulkWhatsAppCampaignAsync(
        string audienceType,
        string templateText,
        List<ApplicationUser> recipients,
        bool personalize = true,
        IProgress<(int sent, int failed, int total)>? progress = null)
    {
        if (recipients == null || recipients.Count == 0) return;

        var footer = await GetOptOutFooterAsync();

        var delayMs = 1000;
        var delaySetting = await GetSettingAsync("WhatsApp:BulkDelayMs");
        if (int.TryParse(delaySetting, out var parsedDelay) && parsedDelay >= 100 && parsedDelay <= 60000)
            delayMs = parsedDelay;

        var total = recipients.Count;
        var sent = 0;
        var failed = 0;
        var dispatchDetails = new List<object>();

        foreach (var user in recipients)
        {
            var personalizedMsg = templateText;
            if (personalize)
            {
                personalizedMsg = templateText
                    .Replace("{Name}", user.FullName ?? "Client")
                    .Replace("{{Name}}", user.FullName ?? "Client")
                    .Replace("{Phone}", user.PhoneNumber ?? "N/A");
            }
            var messageWithFooter = AppendOptOutFooter(personalizedMsg, footer, out _);

            try
            {
                await SendWhatsAppMessageAsync(user.PhoneNumber ?? "", messageWithFooter);
                sent++;
                dispatchDetails.Add(new { Name = user.FullName, Phone = user.PhoneNumber, Message = messageWithFooter, SentAt = DateTime.UtcNow, Status = "Sent" });
            }
            catch (Exception ex)
            {
                failed++;
                _logger.LogError(ex, "Failed to send bulk WhatsApp to {Phone}", user.PhoneNumber);
                dispatchDetails.Add(new { Name = user.FullName, Phone = user.PhoneNumber, Status = "Failed", Reason = ex.Message });
            }

            progress?.Report((sent, failed, total));

            if (delayMs > 0)
                await Task.Delay(delayMs);
        }

        var log = new WhatsAppLog
        {
            TargetAudience = audienceType,
            MessageTemplate = templateText,
            RecipientCount = recipients.Count,
            SentAt = DateTime.UtcNow,
            Status = failed > 0 ? $"Partial ({failed} failed)" : "Sent",
            LogDetail = JsonSerializer.Serialize(dispatchDetails)
        };
        _db.WhatsAppLogs.Add(log);
        await _db.SaveChangesAsync();
    }

    // ==========================================
    // Feedback methods (homepage-enhancement spec)
    // ==========================================

    /// <summary>
    /// Validates rating [1–5], trims comment, sets SubmittedAt to UTC, persists, returns entity.
    /// </summary>
    public async Task<SiteFeedback> SaveFeedbackAsync(int rating, string? comment)
    {
        if (rating < 1 || rating > 5)
            throw new ArgumentOutOfRangeException(nameof(rating), "Rating must be between 1 and 5.");

        var trimmed = comment?.Trim();
        if (trimmed?.Length > 500)
            throw new ArgumentException("Comment must not exceed 500 characters.", nameof(comment));

        if (!_config.GetValue("Features:Feedback", true))
            throw new InvalidOperationException("Feedback is paused right now.");
        if (_formLimiter?.TryUse("feedback", 30) == false)
            throw new InvalidOperationException("Too much feedback was sent in the last hour.");

        var entity = new SiteFeedback
        {
            Rating = rating,
            Comment = string.IsNullOrWhiteSpace(trimmed) ? null : trimmed,
            SubmittedAt = DateTime.UtcNow
        };
        _db.SiteFeedbacks.Add(entity);
        await _db.SaveChangesAsync();
        return entity;
    }

    /// <summary>
    /// Returns a page of feedback records ordered by SubmittedAt descending.
    /// </summary>
    public async Task<List<SiteFeedback>> GetFeedbackAsync(int page = 1, int pageSize = 20)
    {
        return await _db.SiteFeedbacks
            .OrderByDescending(f => f.SubmittedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
    }

    /// <summary>
    /// Removes a feedback record by PK; throws KeyNotFoundException if not found.
    /// </summary>
    public async Task DeleteFeedbackAsync(int id)
    {
        var entity = await _db.SiteFeedbacks.FindAsync(id);
        if (entity == null)
            throw new KeyNotFoundException($"SiteFeedback with Id {id} was not found.");
        _db.SiteFeedbacks.Remove(entity);
        await _db.SaveChangesAsync();
    }

    private async Task<Dictionary<string, ApplicationUser>> LoadUsersAsync(IEnumerable<string> userIds)
    {
        var ids = userIds.Distinct().ToList();
        if (ids.Count == 0) return new Dictionary<string, ApplicationUser>();
        var users = await _db.Users.Where(user => ids.Contains(user.Id)).ToListAsync();
        return users.ToDictionary(user => user.Id);
    }
}
