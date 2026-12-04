using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClinicApp.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMealSubmissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MealSubmissions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    PhotoUrl = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Notes = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    SubmittedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MealSubmissions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MealSubmissions_UserId_SubmittedAtUtc",
                table: "MealSubmissions",
                columns: new[] { "UserId", "SubmittedAtUtc" });

            migrationBuilder.Sql("INSERT INTO MealSubmissions (UserId, PhotoUrl, Notes, SubmittedAtUtc) SELECT UserId, MealPhotoUrl, COALESCE(DietNotes, ''), LoggedAt FROM DailyLogs WHERE MealPhotoUrl IS NOT NULL AND MealPhotoUrl <> '';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MealSubmissions");
        }
    }
}
