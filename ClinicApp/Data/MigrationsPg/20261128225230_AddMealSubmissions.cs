using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace ClinicApp.Data.MigrationsPg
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
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    PhotoUrl = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    Notes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    SubmittedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MealSubmissions", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MealSubmissions_UserId_SubmittedAtUtc",
                table: "MealSubmissions",
                columns: new[] { "UserId", "SubmittedAtUtc" });

            migrationBuilder.Sql("INSERT INTO \"MealSubmissions\" (\"UserId\", \"PhotoUrl\", \"Notes\", \"SubmittedAtUtc\") SELECT \"UserId\", \"MealPhotoUrl\", COALESCE(\"DietNotes\", ''), \"LoggedAt\" FROM \"DailyLogs\" WHERE \"MealPhotoUrl\" IS NOT NULL AND \"MealPhotoUrl\" <> '';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MealSubmissions");
        }
    }
}
