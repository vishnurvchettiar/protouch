using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using ClinicApp.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;

namespace ClinicApp.Data;

/// <summary>One-time, additive SQLite-to-Atlas migration. The source DB is never modified.</summary>
public static class MongoDataMigrator
{
    public static async Task MigrateAsync(IServiceProvider services, string sqlitePath, string contentRoot)
    {
        if (!File.Exists(sqlitePath))
            throw new FileNotFoundException("SQLite source file was not found. The source database was not changed.", sqlitePath);

        await using var scope = services.CreateAsyncScope();
        var destination = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var mongo = scope.ServiceProvider.GetRequiredService<IMongoDatabase>();

        var fullSourcePath = Path.GetFullPath(sqlitePath);
        var safeCopyPath = Path.Combine(Path.GetTempPath(), $"protouch-migration-{Guid.NewGuid():N}.db");
        try
        {
            await CreateConsistentSqliteCopyAsync(fullSourcePath, safeCopyPath);
            var sourceOptions = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseSqlite($"Data Source={safeCopyPath}")
                .Options;
            await using var source = new ApplicationDbContext(sourceOptions);

            // Apply the application's existing SQLite migrations to the temporary copy
            // so older local databases can be read using the current model.
            await source.Database.MigrateAsync();
            await destination.Database.EnsureCreatedAsync();

            var userIdMap = await BuildUserIdMapAsync(source, destination);
            var roleIdMap = await BuildRoleIdMapAsync(source, destination);
            var rowCount = 0;
            var importedDailyLogIds = new HashSet<int>();
            var importedSettingIds = new HashSet<int>();
            var importedDocumentIds = new HashSet<Guid>();
            foreach (var entityType in source.Model.GetEntityTypes().OrderBy(entity => MigrationOrder(entity.ClrType)))
            {
                var method = typeof(MongoDataMigrator).GetMethod(nameof(CopyEntityTypeAsync), BindingFlags.NonPublic | BindingFlags.Static)!
                    .MakeGenericMethod(entityType.ClrType);
                var task = (Task<CopyResult>)method.Invoke(null, [source, destination, mongo, userIdMap, roleIdMap])!;
                var copied = await task;
                rowCount += copied.Count;
                if (entityType.ClrType == typeof(DailyLog)) importedDailyLogIds.UnionWith(copied.IntIds);
                if (entityType.ClrType == typeof(Setting)) importedSettingIds.UnionWith(copied.IntIds);
                if (entityType.ClrType == typeof(DietPlanDocument)) importedDocumentIds.UnionWith(copied.GuidIds);
            }

            var filesCopied = await MigrateReferencedFilesAsync(source, destination, contentRoot,
                importedDailyLogIds, importedSettingIds, importedDocumentIds);
            await destination.SaveChangesAsync();
            Console.WriteLine($"MongoDB migration completed. Copied {rowCount} database records and {filesCopied} referenced uploads.");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(safeCopyPath)) File.Delete(safeCopyPath);
            if (File.Exists(safeCopyPath + "-wal")) File.Delete(safeCopyPath + "-wal");
            if (File.Exists(safeCopyPath + "-shm")) File.Delete(safeCopyPath + "-shm");
        }
    }

    private static int MigrationOrder(Type type) =>
        type == typeof(Microsoft.AspNetCore.Identity.IdentityRole) ? 0 :
        type == typeof(ApplicationUser) ? 1 : 2;

    private sealed record CopyResult(int Count, HashSet<int> IntIds, HashSet<Guid> GuidIds);

    private static async Task<Dictionary<string, string>> BuildRoleIdMapAsync(ApplicationDbContext source, ApplicationDbContext destination)
    {
        var sourceRoles = await source.Roles.AsNoTracking().ToListAsync();
        var targetRoles = await destination.Roles.AsNoTracking().ToListAsync();
        var byName = targetRoles.Where(role => !string.IsNullOrWhiteSpace(role.NormalizedName))
            .ToDictionary(role => role.NormalizedName!, StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var role in sourceRoles)
        {
            if (byName.TryGetValue(role.NormalizedName ?? role.Name ?? string.Empty, out var existing))
                map[role.Id] = existing.Id;
            else
                map[role.Id] = role.Id;
        }
        return map;
    }

    private static async Task<Dictionary<string, string>> BuildUserIdMapAsync(ApplicationDbContext source, ApplicationDbContext destination)
    {
        var sourceUsers = await source.Users.AsNoTracking().ToListAsync();
        var targetUsers = await destination.Users.AsNoTracking().ToListAsync();
        var byName = targetUsers.Where(user => !string.IsNullOrWhiteSpace(user.NormalizedUserName))
            .ToDictionary(user => user.NormalizedUserName!, StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var user in sourceUsers)
        {
            if (byName.TryGetValue(user.NormalizedUserName ?? user.UserName ?? string.Empty, out var existing))
                map[user.Id] = existing.Id;
            else
                map[user.Id] = user.Id;
        }
        return map;
    }

    private static async Task<CopyResult> CopyEntityTypeAsync<TEntity>(ApplicationDbContext source, ApplicationDbContext destination,
        IMongoDatabase mongo, IReadOnlyDictionary<string, string> userIdMap, IReadOnlyDictionary<string, string> roleIdMap)
        where TEntity : class
    {
        var records = await source.Set<TEntity>().AsNoTracking().ToListAsync();
        if (records.Count == 0) return new CopyResult(0, [], []);

        var entityType = source.Model.FindEntityType(typeof(TEntity))!;
        var keyProperties = entityType.FindPrimaryKey()?.Properties ?? [];
        var existingRecords = await destination.Set<TEntity>().AsNoTracking().ToListAsync();
        var existingKeys = existingRecords.Select(record => KeyOf(record, keyProperties)).ToHashSet(StringComparer.Ordinal);
        var uniqueIndexKeys = entityType.GetIndexes().Where(index => index.IsUnique)
            .ToDictionary(index => index, index => existingRecords.Select(record => KeyOf(record, index.Properties))
                .ToHashSet(StringComparer.Ordinal));
        var added = new List<TEntity>();
        var importedIds = new HashSet<int>();
        var importedGuidIds = new HashSet<Guid>();
        foreach (var record in records)
        {
            RemapForeignKeys(record, entityType, userIdMap, roleIdMap);
            var primaryKey = KeyOf(record, keyProperties);
            if (existingKeys.Contains(primaryKey)) continue;
            if (uniqueIndexKeys.Any(index => index.Value.Contains(KeyOf(record, index.Key.Properties)))) continue;

            added.Add(record);
            existingKeys.Add(primaryKey);
            foreach (var index in uniqueIndexKeys)
                index.Value.Add(KeyOf(record, index.Key.Properties));
            var id = entityType.FindProperty("Id");
            if (id?.ClrType == typeof(int)) importedIds.Add((int)(id.PropertyInfo?.GetValue(record) ?? 0));
            else if (id?.ClrType == typeof(Guid)) importedGuidIds.Add((Guid)(id.PropertyInfo?.GetValue(record) ?? Guid.Empty));
        }

        if (added.Count == 0) return new CopyResult(0, importedIds, importedGuidIds);
        destination.Set<TEntity>().AddRange(added);
        await destination.SaveChangesAsync();

        var idProperty = entityType.FindProperty("Id");
        if (idProperty?.ClrType == typeof(int))
        {
            var highestId = existingRecords.Concat(added)
                .Max(record => (int)(idProperty.PropertyInfo?.GetValue(record) ?? 0));
            var sequenceName = typeof(TEntity).FullName ?? typeof(TEntity).Name;
            await mongo.GetCollection<BsonDocument>("__protouch_sequences").UpdateOneAsync(
                Builders<BsonDocument>.Filter.Eq("_id", sequenceName),
                Builders<BsonDocument>.Update.Max("value", highestId),
                new UpdateOptions { IsUpsert = true });
        }
        return new CopyResult(added.Count, importedIds, importedGuidIds);
    }

    private static string KeyOf(object entity, IReadOnlyList<IPropertyBase> properties) =>
        string.Join("\u001f", properties.Select(property => Convert.ToString(property.PropertyInfo?.GetValue(entity), System.Globalization.CultureInfo.InvariantCulture) ?? "<null>"));

    private static void RemapForeignKeys<TEntity>(TEntity entity, IEntityType entityType,
        IReadOnlyDictionary<string, string> userIdMap, IReadOnlyDictionary<string, string> roleIdMap)
        where TEntity : class
    {
        foreach (var property in entityType.GetProperties())
        {
            if (property.ClrType != typeof(string) || property.PropertyInfo == null) continue;
            var name = property.Name;
            var value = property.PropertyInfo.GetValue(entity) as string;
            if (value == null) continue;
            if (name == "RoleId" && roleIdMap.TryGetValue(value, out var roleId))
                property.PropertyInfo.SetValue(entity, roleId);
            else if (name.EndsWith("UserId", StringComparison.Ordinal) && userIdMap.TryGetValue(value, out var userId))
                property.PropertyInfo.SetValue(entity, userId);
        }
    }

    private static async Task CreateConsistentSqliteCopyAsync(string sourcePath, string copyPath)
    {
        await using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString());
        await using var copy = new SqliteConnection($"Data Source={copyPath}");
        await source.OpenAsync();
        await copy.OpenAsync();
        source.BackupDatabase(copy);
    }

    private static async Task<int> MigrateReferencedFilesAsync(
        ApplicationDbContext source,
        ApplicationDbContext destination,
        string contentRoot,
        IReadOnlySet<int> importedDailyLogIds,
        IReadOnlySet<int> importedSettingIds,
        IReadOnlySet<Guid> importedDocumentIds)
    {
        var copied = 0;
        var logs = await source.DailyLogs.AsNoTracking().ToListAsync();
        foreach (var log in logs.Where(item => importedDailyLogIds.Contains(item.Id) && !string.IsNullOrWhiteSpace(item.MealPhotoUrl)))
        {
            var newUrl = await CopyImageAsync(log.MealPhotoUrl, log.UserId, contentRoot, destination);
            if (newUrl != null)
            {
                var target = await destination.DailyLogs.FindAsync(log.Id);
                if (target != null) target.MealPhotoUrl = newUrl;
                copied++;
            }
        }

        var settings = await source.Settings.AsNoTracking().Where(setting => setting.Key.StartsWith("ClientPhoto:")).ToListAsync();
        foreach (var setting in settings.Where(item => importedSettingIds.Contains(item.Id)))
        {
            var owner = setting.Key["ClientPhoto:".Length..];
            var newUrl = await CopyImageAsync(setting.Value, owner, contentRoot, destination);
            if (newUrl != null)
            {
                var target = await destination.Settings.FindAsync(setting.Id);
                if (target != null) target.Value = newUrl;
                copied++;
            }
        }

        var documents = await source.DietPlanDocuments.AsNoTracking().ToListAsync();
        foreach (var document in documents.Where(item => importedDocumentIds.Contains(item.Id)))
        {
            var ownerKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(document.ClientUserId)));
            var path = Path.Combine(contentRoot, "App_Data", "diet-plan-documents", ownerKey, Path.GetFileName(document.StoredFileName));
            if (!File.Exists(path))
            {
                Console.Error.WriteLine($"Upload not found, so it could not be copied: diet plan document for client {document.ClientUserId}.");
                continue;
            }

            var target = await destination.DietPlanDocuments.FindAsync(document.Id);
            if (target != null) target.Content = await File.ReadAllBytesAsync(path);
            copied++;
        }

        return copied;
    }

    private static async Task<string?> CopyImageAsync(string value, string ownerId, string contentRoot, ApplicationDbContext destination)
    {
        Stream? stream = null;
        string contentType;
        string fileName;
        if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var comma = value.IndexOf(',');
            if (comma < 0) return null;
            var header = value[..comma];
            try { stream = new MemoryStream(Convert.FromBase64String(value[(comma + 1)..])); }
            catch (FormatException) { return null; }
            contentType = header["data:".Length..].Split(';')[0];
            fileName = "legacy-upload" + ExtensionFor(contentType);
        }
        else
        {
            if (!value.StartsWith("/uploads/", StringComparison.OrdinalIgnoreCase)) return null;
            var relative = Uri.UnescapeDataString(value.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
            var root = Path.GetFullPath(Path.Combine(contentRoot, "wwwroot")) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(contentRoot, relative));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
            {
                Console.Error.WriteLine($"Upload not found, so it could not be copied: {value}");
                return null;
            }
            stream = File.OpenRead(path);
            contentType = Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "application/octet-stream"
            };
            fileName = Path.GetFileName(path);
        }

        await using (stream)
        {
            if (contentType is not ("image/jpeg" or "image/png" or "image/webp")) return null;
            var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes);
            fileName = $"{Guid.NewGuid():N}{Path.GetExtension(fileName)}";
            var publicPath = $"uploads/{Uri.EscapeDataString(ownerId)}/{fileName}";
            destination.StoredFiles.Add(new StoredFile
            {
                Path = publicPath,
                ContentType = contentType,
                Data = bytes.ToArray(),
                CreatedAtUtc = DateTime.UtcNow
            });
            return $"/{publicPath}";
        }
    }

    private static string ExtensionFor(string contentType) => contentType.ToLowerInvariant() switch
    {
        "image/jpeg" => ".jpg",
        "image/png" => ".png",
        "image/webp" => ".webp",
        _ => string.Empty
    };
}
