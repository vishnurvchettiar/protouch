using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;

using ClinicApp.Data;

namespace ClinicApp.Services;

/// <summary>
/// Hardened file upload helper. Validates extension, MIME type, and size.
/// Requirements: 6.4, 6.5, 6.6, 19.1, 19.2, 19.3
/// </summary>
public class FileUploadService
{
    private static readonly (string Extension, string MimeType)[] AllowList =
    [
        (".jpg",  "image/jpeg"),
        (".jpeg", "image/jpeg"),
        (".png",  "image/png"),
        (".webp", "image/webp"),
    ];

    private const long MaxFileSizeBytes = 8 * 1024 * 1024; // 8 MB

    private readonly IWebHostEnvironment _env;
    private readonly ILogger<FileUploadService> _logger;

    private readonly AppStorage? _storage;
    private readonly ApplicationDbContext? _db;

    public FileUploadService(IWebHostEnvironment env, ILogger<FileUploadService> logger, AppStorage? storage = null, ApplicationDbContext? db = null)
    {
        _env = env;
        _storage = storage;
        _logger = logger;
        _db = db;
    }

    /// <summary>
    /// Saves an uploaded image file after validating extension, content-type, and size.
    /// </summary>
    /// <param name="file">The browser file from InputFile component.</param>
    /// <param name="folder">Subfolder under wwwroot/uploads/.</param>
    /// <param name="prefix">File name prefix (e.g. userId).</param>
    /// <returns>(path, null) on success; (null, errorMessage) on rejection.</returns>
    public async Task<(string? Path, string? ErrorMessage)> SaveImageAsync(
        IBrowserFile file,
        string folder,
        string prefix)
    {
        var extension = Path.GetExtension(file.Name).ToLowerInvariant();
        var contentType = file.ContentType?.ToLowerInvariant() ?? string.Empty;

        // Validate extension AND declared content-type against allow list
        var allowed = false;
        foreach (var (allowedExt, allowedMime) in AllowList)
        {
            if (extension == allowedExt && contentType == allowedMime)
            {
                allowed = true;
                break;
            }
        }

        if (!allowed)
        {
            _logger.LogWarning("FileUploadService: rejected file '{Name}' with ext='{Ext}' mime='{Mime}'",
                file.Name, extension, contentType);
            if (extension is ".heic" or ".heif" || contentType is "image/heic" or "image/heif" or "image/heic-sequence" or "image/heif-sequence")
                return (null, "This iPhone photo is in HEIC format. In iPhone Settings, choose Camera → Formats → Most Compatible, then select the photo again.");
            return (null, "Only JPG, JPEG, PNG and WebP images are allowed.");
        }

        // Validate file size before writing any bytes
        if (file.Size > MaxFileSizeBytes)
        {
            _logger.LogWarning("FileUploadService: rejected file '{Name}' with size {Size} bytes (limit {Limit})",
                file.Name, file.Size, MaxFileSizeBytes);
            return (null, "File must be 8 MB or smaller.");
        }

        var fileName = $"{prefix}_{Guid.NewGuid():N}{extension}";
        var publicPath = $"uploads/{folder}/{fileName}";

        await using var source = file.OpenReadStream(MaxFileSizeBytes);
        await using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer);
        var bytes = buffer.ToArray();

        if (_db != null)
        {
            // The photo is stored in the database so it survives redeploys.
            _db.StoredFiles.Add(new StoredFile { Path = publicPath, ContentType = contentType, Data = bytes, CreatedAtUtc = DateTime.UtcNow });
            await _db.SaveChangesAsync();
        }
        else
        {
            var directory = Path.Combine(_storage?.UploadsRoot ?? Path.Combine(_env.WebRootPath, "uploads"), folder);
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(Path.Combine(directory, fileName), bytes);
        }

        return ($"/uploads/{folder}/{fileName}", null);
    }

    /// <summary>
    /// Validates a file by name and size without writing to disk. Used in tests and previews.
    /// </summary>
    public static (bool IsValid, string? ErrorMessage) ValidateFile(string fileName, string contentType, long sizeBytes)
    {
        var extension = Path.GetExtension(fileName).ToLowerInvariant();
        var mime = contentType?.ToLowerInvariant() ?? string.Empty;

        var allowed = false;
        foreach (var (allowedExt, allowedMime) in AllowList)
        {
            if (extension == allowedExt && mime == allowedMime)
            {
                allowed = true;
                break;
            }
        }

        if (!allowed)
            return (false, $"Extension '{extension}' with content-type '{mime}' is not allowed.");

        if (sizeBytes > MaxFileSizeBytes)
            return (false, $"File size {sizeBytes} bytes exceeds 8 MB limit.");

        if (sizeBytes <= 0)
            return (false, "File must not be empty (0 bytes).");

        return (true, null);
    }
}
