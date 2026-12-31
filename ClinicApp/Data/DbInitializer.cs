using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Hosting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.EntityFrameworkCore.Extensions;

namespace ClinicApp.Data;

public static class DbInitializer
{
    public static async Task SeedDataAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var environment = scope.ServiceProvider.GetRequiredService<IHostEnvironment>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();

        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DataSafety");

        if (db.Database.IsRelational())
        {
            if ((await db.Database.GetPendingMigrationsAsync()).Any())
                await db.Database.MigrateAsync();
        }
        else if (db.Database.ProviderName?.Contains("Mongo", StringComparison.OrdinalIgnoreCase) == true)
        {
            var mongoDatabase = scope.ServiceProvider.GetRequiredService<IMongoDatabase>();
            await InitializeMongoDatabaseAsync(db, mongoDatabase, logger);
            await BackfillMongoMealSubmissionsAsync(db, logger);
        }
        else
            await db.Database.EnsureCreatedAsync();

        var env = scope.ServiceProvider.GetRequiredService<IWebHostEnvironment>();
        var storage = scope.ServiceProvider.GetService<ClinicApp.Services.AppStorage>();

        // Moving to PostgreSQL: copy any existing SQLite data across once, before anything is seeded.
        if (db is PgApplicationDbContext)
        {
            var candidates = new[]
            {
                Environment.GetEnvironmentVariable("IMPORT_SQLITE_PATH"),
                storage != null ? Path.Combine(storage.Root, "app.db") : null,
                Path.Combine(env.ContentRootPath, "Data", "app.db")
            };
            var imported = await SqliteImporter.ImportIfNeededAsync(db, candidates, logger);
            logger.LogInformation("SQLite import: {Reason}.", imported.Reason);
        }

        // Photos and documents that only exist as files are copied into the database (never deleted from disk).
        try
        {
            await LegacyFileBackfill.RunAsync(db, env, storage, logger);
            await scope.ServiceProvider.GetRequiredService<ClinicApp.Services.DietPlanDocumentService>().BackfillFromDiskAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not copy older files into the database. They remain on disk and will be tried again next start.");
        }

        // 1. Seed Roles
        string[] roles = { "Admin", "Client" };
        foreach (var role in roles)
        {
            if (!await roleManager.RoleExistsAsync(role))
            {
                var result = await roleManager.CreateAsync(new IdentityRole(role));
                if (!result.Succeeded)
                    throw new InvalidOperationException($"Could not create the {role} role: " + string.Join("; ", result.Errors.Select(error => error.Description)));
            }
        }

        // Production starts with roles only. An administrator is created only when explicitly configured.
        if (!environment.IsDevelopment())
        {
            var email = configuration["BootstrapAdmin:Email"];
            var password = configuration["BootstrapAdmin:Password"];
            if (!string.IsNullOrWhiteSpace(email) && !string.IsNullOrWhiteSpace(password)
                && await userManager.FindByEmailAsync(email) == null)
            {
                var admin = new ApplicationUser { UserName = email, Email = email, EmailConfirmed = true, FullName = "Clinic Administrator" };
                var created = await userManager.CreateAsync(admin, password);
                if (!created.Succeeded)
                    throw new InvalidOperationException("Could not create the configured bootstrap admin: " + string.Join("; ", created.Errors.Select(error => error.Description)));
                await userManager.AddToRoleAsync(admin, "Admin");
            }
            return;
        }

        // 2. Seed Admin User
        var adminEmail = "admin@clinic.com";
        var adminUser = await userManager.FindByEmailAsync(adminEmail);
        if (adminUser == null)
        {
            adminUser = new ApplicationUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                EmailConfirmed = true,
                FullName = "Dr. Anita Sharma (Clinic Director)",
                PhoneNumber = "+919876543210"
            };
            var result = await userManager.CreateAsync(adminUser, "AdminPass123!");
            if (result.Succeeded)
            {
                await userManager.AddToRoleAsync(adminUser, "Admin");
            }
        }

        // 3. Seed Client Users
        var clientsData = new List<(string Email, string Name, string Phone, double StartW, double TargetW, double Height)>
        {
            ("sarah@gmail.com", "Sarah Jenkins", "+919812345678", 78.5, 65.0, 164.0),
            ("david@gmail.com", "David Miller", "+919823456789", 96.2, 85.0, 180.0),
            ("emma@gmail.com", "Emma Watson", "+919834567890", 63.8, 55.0, 168.0)
        };

        foreach (var c in clientsData)
        {
            var user = await userManager.FindByEmailAsync(c.Email);
            if (user == null)
            {
                user = new ApplicationUser
                {
                    UserName = c.Email,
                    Email = c.Email,
                    EmailConfirmed = true,
                    FullName = c.Name,
                    PhoneNumber = c.Phone
                };
                var createResult = await userManager.CreateAsync(user, "ClientPass123!");
                if (createResult.Succeeded)
                {
                    await userManager.AddToRoleAsync(user, "Client");
                }
            }

            // Ensure ClientProfile exists
            var profile = await db.ClientProfiles.FirstOrDefaultAsync(cp => cp.UserId == user.Id);
            if (profile == null)
            {
                profile = new ClientProfile
                {
                    UserId = user.Id,
                    StartWeight = c.StartW,
                    TargetWeight = c.TargetW,
                    Height = c.Height,
                    DoctorNotes = $"Prefers low carb diet. Target loss target established. Monitored for treatment: {(c.StartW > 80 ? "Physio and Slimming" : "Slimming Focus")}.",
                    IsActive = true,
                    JoiningDate = DateTime.UtcNow.AddDays(-30)
                };
                db.ClientProfiles.Add(profile);
                await db.SaveChangesAsync();
            }

            // Seed Weight & Food Logs for last 5 days
            var logsExist = await db.DailyLogs.AnyAsync(l => l.UserId == user.Id);
            if (!logsExist)
            {
                var rand = new Random();
                for (int i = 5; i >= 1; i--)
                {
                    var logDate = DateTime.Today.AddDays(-i);
                    // Gradual weight decrease simulation
                    double weightOffset = (5 - i) * 0.3 + (rand.NextDouble() * 0.1);
                    double weightVal = c.StartW - weightOffset;

                    var carb = rand.Next(25, 35);
                    var prot = rand.Next(25, 35);
                    var fat = rand.Next(10, 20);
                    var veg = 100 - carb - prot - fat;
                    if (veg < 0) { carb = 30; prot = 30; fat = 20; veg = 20; }

                    db.DailyLogs.Add(new DailyLog
                    {
                        UserId = user.Id,
                        LogDate = logDate,
                        Weight = Math.Round(weightVal, 1),
                        DietNotes = i switch
                        {
                            5 => "High protein breakfast, vegetable salad for lunch. Missed evening walk.",
                            4 => "Followed diet plan strictly. Felt highly energetic during therapy.",
                            3 => "Cheat snack in afternoon, compensated with light vegetable soup dinner.",
                            2 => "Took slimming detox tea. Protein shake and grilled chicken.",
                            _ => "Standard diet chart followed. Drank 3L water today."
                        },
                        CarbsPercentage = carb,
                        ProteinPercentage = prot,
                        FatPercentage = fat,
                        VegPercentage = veg,
                        MealPhotoUrl = "", // Empty indicates default placeholder
                        LoggedAt = logDate.AddHours(20)
                    });
                }
                await db.SaveChangesAsync();
            }

            // Seed Attendance Record
            var attendanceExist = await db.AttendanceRecords.AnyAsync(ar => ar.UserId == user.Id);
            if (!attendanceExist)
            {
                // Completed past visit
                db.AttendanceRecords.Add(new AttendanceRecord
                {
                    UserId = user.Id,
                    CheckInTime = DateTime.UtcNow.AddDays(-3).AddHours(-2),
                    CheckOutTime = DateTime.UtcNow.AddDays(-3).AddHours(-1),
                    TreatmentReceived = c.StartW > 80 ? "Physiotherapy Knee Therapy" : "G5 Slimming Massage",
                    Therapist = "Dr. Sameer (Physiotherapist)",
                    Notes = "Client reported slight soreness, but overall muscle stiffness is reduced.",
                    Status = "Completed"
                });

                // Active check-in for one client (David)
                if (c.Name.Contains("David"))
                {
                    db.AttendanceRecords.Add(new AttendanceRecord
                    {
                        UserId = user.Id,
                        CheckInTime = DateTime.UtcNow.AddMinutes(-30),
                        TreatmentReceived = "Laser Fat Reduction Therapy",
                        Therapist = "Dr. Anita Sharma",
                        Notes = "Treatment session started. Laser parameters set to default standard.",
                        Status = "Checked In"
                    });
                }
                await db.SaveChangesAsync();
            }

            // Seed Appointments
            var apptsExist = await db.Appointments.AnyAsync(ap => ap.UserId == user.Id);
            if (!apptsExist)
            {
                // Past completed appt
                db.Appointments.Add(new Appointment
                {
                    UserId = user.Id,
                    AppointmentDate = DateTime.UtcNow.AddDays(-3),
                    TreatmentType = c.StartW > 80 ? "Physio" : "Slimming",
                    Status = "Completed",
                    Notes = "Done, attendance logged."
                });

                // Upcoming appointment
                db.Appointments.Add(new Appointment
                {
                    UserId = user.Id,
                    AppointmentDate = DateTime.Today.AddDays(1).AddHours(10 + (c.Name.Length % 4)),
                    TreatmentType = c.StartW > 80 ? "Physio" : "Slimming",
                    Status = "Scheduled",
                    Notes = "Follow-up consultation and treatment session."
                });
                await db.SaveChangesAsync();
            }

            // Seed Invoices/Payment notifications
            var paymentsExist = await db.PaymentNotifications.AnyAsync(pn => pn.UserId == user.Id);
            if (!paymentsExist)
            {
                // Completed payment
                db.PaymentNotifications.Add(new PaymentNotification
                {
                    UserId = user.Id,
                    Amount = 1500,
                    BillingDate = DateTime.UtcNow.AddDays(-15),
                    Description = "Slimming & Therapy 10-Session Package Enrolment",
                    IsPaid = true
                });

                // Unpaid invoice
                db.PaymentNotifications.Add(new PaymentNotification
                {
                    UserId = user.Id,
                    Amount = 250,
                    BillingDate = DateTime.UtcNow.AddDays(-2),
                    Description = "Single Physio Session & Detox Kit Supplement",
                    IsPaid = false,
                    IsTriggered = false
                });
                await db.SaveChangesAsync();
            }
        }
    }

    private static async Task InitializeMongoDatabaseAsync(
        ApplicationDbContext db,
        IMongoDatabase mongoDatabase,
        ILogger logger)
    {
        await mongoDatabase.RunCommandAsync<BsonDocument>(new BsonDocument("ping", 1));

        var collectionNames = db.Model.GetCollectionNames()
            .Append("AppMetadata")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var existingCollections = (await mongoDatabase.ListCollectionNames().ToListAsync())
            .ToHashSet(StringComparer.Ordinal);

        foreach (var collectionName in collectionNames)
        {
            if (existingCollections.Contains(collectionName))
                continue;

            try
            {
                await mongoDatabase.CreateCollectionAsync(collectionName);
            }
            catch (MongoCommandException exception) when (exception.Code == 48)
            {
                // Another app instance may have created the collection after our initial list.
            }
        }

        foreach (var entityType in db.Model.GetEntityTypes())
        {
            var collectionName = entityType.GetCollectionName();
            if (string.IsNullOrWhiteSpace(collectionName))
                continue;

            foreach (var index in entityType.GetIndexes())
            {
                var keys = new BsonDocument();
                // Every index here is on plain fields; the cast fails loudly if that ever changes.
                foreach (var property in index.Properties.Cast<IProperty>())
                    keys[property.GetElementName()] = 1;

                if (keys.ElementCount == 0)
                    continue;

                var indexOptions = new CreateIndexOptions
                {
                    Name = index.GetDatabaseName(),
                    Unique = index.IsUnique
                };
                await mongoDatabase.GetCollection<BsonDocument>(collectionName).Indexes
                    .CreateOneAsync(new CreateIndexModel<BsonDocument>(
                        new BsonDocumentIndexKeysDefinition<BsonDocument>(keys), indexOptions));
            }
        }

        var metadata = mongoDatabase.GetCollection<BsonDocument>("AppMetadata");
        await metadata.UpdateOneAsync(
            Builders<BsonDocument>.Filter.Eq("_id", "storage-initialized"),
            Builders<BsonDocument>.Update
                .SetOnInsert("createdAtUtc", DateTime.UtcNow)
                .Set("lastStartedAtUtc", DateTime.UtcNow)
                .Set("provider", "MongoDB Atlas"),
            new UpdateOptions { IsUpsert = true });

        logger.LogInformation(
            "MongoDB Atlas database {DatabaseName} is reachable; prepared {CollectionCount} collections.",
            mongoDatabase.DatabaseNamespace.DatabaseName,
            collectionNames.Length);
    }

    private static async Task BackfillMongoMealSubmissionsAsync(ApplicationDbContext db, ILogger logger)
    {
        const string migrationKey = "Internal:Migration:MealSubmissionsV1";
        if (await db.Settings.AnyAsync(setting => setting.Key == migrationKey)) return;

        var legacyMeals = await db.DailyLogs
            .Where(log => log.MealPhotoUrl != null && log.MealPhotoUrl != string.Empty)
            .ToListAsync();
        db.MealSubmissions.AddRange(legacyMeals.Select(log => new MealSubmission
        {
            UserId = log.UserId,
            PhotoUrl = log.MealPhotoUrl,
            Notes = log.DietNotes ?? string.Empty,
            SubmittedAtUtc = log.LoggedAt
        }));
        db.Settings.Add(new Setting { Key = migrationKey, Value = DateTime.UtcNow.ToString("O") });
        await db.SaveChangesAsync();
        logger.LogInformation("Copied {Count} legacy meal photos into Meal Review records.", legacyMeals.Count);
    }
}
