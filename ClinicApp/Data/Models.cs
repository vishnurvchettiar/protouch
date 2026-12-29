using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.AspNetCore.Identity;

namespace ClinicApp.Data;

public class ClientProfile
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser? User { get; set; }

    public double Height { get; set; } // in cm
    public double StartWeight { get; set; } // in kg
    public double TargetWeight { get; set; } // in kg
    public double WaistInches { get; set; }
    public double ChestInches { get; set; }
    public double HipsInches { get; set; }
    public double ArmsInches { get; set; }
    public string DoctorNotes { get; set; } = string.Empty;
    // NEW: Admin-composed diet plan. Distinct from DoctorNotes (clinical observations) and DailyLog.DietNotes (client food diary).
    public string DietPlan { get; set; } = string.Empty;
    // Stored as a relative path in runtime settings to avoid a database migration for media files.
    [NotMapped]
    public string ProfilePhotoUrl { get; set; } = string.Empty;
    public bool IsActive { get; set; } = true;
    public DateTime JoiningDate { get; set; } = DateTime.UtcNow;
}

public class DietPlanDocument
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    public string ClientUserId { get; set; } = string.Empty;

    [Required]
    [MaxLength(100)]
    public string StoredFileName { get; set; } = string.Empty;

    [Required]
    [MaxLength(180)]
    public string OriginalFileName { get; set; } = string.Empty;

    public DateTime UploadedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>The document itself, kept in the database so it survives redeploys. Null only for older rows whose file is still on disk.</summary>
    public byte[]? Content { get; set; }
}

/// <summary>An uploaded photo (meal or profile picture) kept in the database, served at its Path.</summary>
public class StoredFile
{
    [Key]
    public int Id { get; set; }

    /// <summary>Public path without the leading slash, for example "uploads/meals/abc.jpg".</summary>
    [Required]
    [MaxLength(300)]
    public string Path { get; set; } = string.Empty;

    [Required]
    [MaxLength(100)]
    public string ContentType { get; set; } = "application/octet-stream";

    [Required]
    public byte[] Data { get; set; } = Array.Empty<byte>();

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public class DailyLog
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser? User { get; set; }

    public DateTime LogDate { get; set; } = ClinicApp.Services.ClinicTime.Today;
    public double Weight { get; set; } // in kg
    public double WaistInches { get; set; }
    public double ChestInches { get; set; }
    public double HipsInches { get; set; }
    public double ArmsInches { get; set; }
    public string DietNotes { get; set; } = string.Empty;
    public string MealPhotoUrl { get; set; } = string.Empty; // Store base64 or path

    // Macro-nutrient ratios in percentages (Carbs + Protein + Fat + Veg = 100)
    public int CarbsPercentage { get; set; }
    public int ProteinPercentage { get; set; }
    public int FatPercentage { get; set; }
    public int VegPercentage { get; set; }

    public DateTime LoggedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>A client account invitation that is activated through its time-limited invitation link.</summary>
public class ClientInvitation
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(100)]
    public string FullName { get; set; } = string.Empty;

    [Required, EmailAddress, MaxLength(256)]
    public string Email { get; set; } = string.Empty;

    [Required, MaxLength(20)]
    public string PhoneNumber { get; set; } = string.Empty;

    public double StartWeight { get; set; }
    public double TargetWeight { get; set; }
    public double Height { get; set; }

    [MaxLength(1000)]
    public string DoctorNotes { get; set; } = string.Empty;

    [Required, MaxLength(20)]
    public string Status { get; set; } = "Pending";

    /// <summary>6-digit code shown to the admin, who passes it to the client. Null on invitations made before codes existed.</summary>
    [MaxLength(6)]
    public string? ActivationCode { get; set; }

    public DateTime InvitedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddHours(1);
    public DateTime? AcceptedAtUtc { get; set; }
}

/// <summary>A meal photo a client explicitly sent for the clinic to review.</summary>
public class MealSubmission
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [Required]
    [MaxLength(300)]
    public string PhotoUrl { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string Notes { get; set; } = string.Empty;

    public DateTime SubmittedAtUtc { get; set; } = DateTime.UtcNow;

    [NotMapped]
    public ApplicationUser? User { get; set; }
}

public class AttendanceRecord
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser? User { get; set; }

    public DateTime CheckInTime { get; set; } = DateTime.UtcNow;
    public DateTime? CheckOutTime { get; set; }
    public string TreatmentReceived { get; set; } = string.Empty; // e.g., Slimming Therapy, Physio Session
    public string Therapist { get; set; } = string.Empty;
    public string Notes { get; set; } = string.Empty;
    public DateTime? NextAppointmentDate { get; set; }
    public string Status { get; set; } = "Checked In"; // Checked In, Completed, Absent
}

public class Appointment
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser? User { get; set; }

    public DateTime AppointmentDate { get; set; } = DateTime.UtcNow.AddDays(1);
    public string TreatmentType { get; set; } = string.Empty; // Slimming, Physio, Checkup
    public string Status { get; set; } = "Scheduled"; // Scheduled, Completed, Cancelled
    public string Notes { get; set; } = string.Empty;
    public bool ReminderSent { get; set; } = false;
}

public class PaymentNotification
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string UserId { get; set; } = string.Empty;

    [ForeignKey(nameof(UserId))]
    public ApplicationUser? User { get; set; }

    public decimal Amount { get; set; }
    public DateTime BillingDate { get; set; } = DateTime.UtcNow;
    public string Description { get; set; } = string.Empty;
    public bool IsPaid { get; set; } = false;
    public bool IsTriggered { get; set; } = false; // Admin sent WhatsApp/In-app reminder
    public DateTime? TriggeredAt { get; set; }
}

public class WhatsAppLog
{
    [Key]
    public int Id { get; set; }

    public string TargetAudience { get; set; } = string.Empty; // e.g. "All Clients", "Active Slimming"
    public string MessageTemplate { get; set; } = string.Empty;
    public int RecipientCount { get; set; }
    public DateTime SentAt { get; set; } = DateTime.UtcNow;
    public string Status { get; set; } = "Sent"; // Sent, Failed
    public string LogDetail { get; set; } = string.Empty; // JSON or text list of recipients
}

/// <summary>The latest MSG91 delivery report for one WhatsApp message. Id is the CRQID sent with the message.</summary>
public class WhatsAppDelivery
{
    [Key, MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    [Required, MaxLength(20)]
    public string Status { get; set; } = string.Empty; // Sent, Failed, Delivered, Read

    [MaxLength(500)]
    public string? Reason { get; set; }

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

// Phone OTP model for verification flows
public class PhoneOtp
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string PhoneNumber { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;

    public DateTime ExpiresAt { get; set; } = DateTime.UtcNow.AddMinutes(5);

    public bool IsUsed { get; set; } = false;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

// Simple runtime setting storage for admin toggles
public class Setting
{
    [Key]
    public int Id { get; set; }

    [Required]
    public string Key { get; set; } = string.Empty;

    public string Value { get; set; } = string.Empty;
}

public class BookingRequest
{
    [Key]
    public int Id { get; set; }

    [Required]
    [MaxLength(100)]
    public string FullName { get; set; } = string.Empty;

    [Required]
    [MaxLength(20)]
    public string PhoneNumber { get; set; } = string.Empty;

    [Required]
    [MaxLength(150)]
    public string ServiceType { get; set; } = string.Empty;

    public DateTime PreferredDate { get; set; }

    [MaxLength(1000)]
    public string Notes { get; set; } = string.Empty;

    public DateTime SubmittedAt { get; set; } = DateTime.UtcNow;

    [Required]
    [MaxLength(50)]
    public string Status { get; set; } = "Pending";
}
