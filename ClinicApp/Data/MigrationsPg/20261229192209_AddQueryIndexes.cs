using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ClinicApp.Data.MigrationsPg
{
    /// <inheritdoc />
    public partial class AddQueryIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_WhatsAppLogs_SentAt",
                table: "WhatsAppLogs",
                column: "SentAt");

            migrationBuilder.CreateIndex(
                name: "IX_SiteFeedbacks_SubmittedAt",
                table: "SiteFeedbacks",
                column: "SubmittedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Settings_Key",
                table: "Settings",
                column: "Key");

            migrationBuilder.CreateIndex(
                name: "IX_PhoneOtps_PhoneNumber_CreatedAt",
                table: "PhoneOtps",
                columns: new[] { "PhoneNumber", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_BookingRequests_SubmittedAt",
                table: "BookingRequests",
                column: "SubmittedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AttendanceRecords_CheckInTime",
                table: "AttendanceRecords",
                column: "CheckInTime");

            migrationBuilder.CreateIndex(
                name: "IX_Appointments_AppointmentDate",
                table: "Appointments",
                column: "AppointmentDate");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WhatsAppLogs_SentAt",
                table: "WhatsAppLogs");

            migrationBuilder.DropIndex(
                name: "IX_SiteFeedbacks_SubmittedAt",
                table: "SiteFeedbacks");

            migrationBuilder.DropIndex(
                name: "IX_Settings_Key",
                table: "Settings");

            migrationBuilder.DropIndex(
                name: "IX_PhoneOtps_PhoneNumber_CreatedAt",
                table: "PhoneOtps");

            migrationBuilder.DropIndex(
                name: "IX_BookingRequests_SubmittedAt",
                table: "BookingRequests");

            migrationBuilder.DropIndex(
                name: "IX_AttendanceRecords_CheckInTime",
                table: "AttendanceRecords");

            migrationBuilder.DropIndex(
                name: "IX_Appointments_AppointmentDate",
                table: "Appointments");
        }
    }
}
