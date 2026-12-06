using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace CrabSenseKiosk.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Sensors",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    SensorType = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    Location = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    InstallationDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    LastMaintenanceDate = table.Column<DateTime>(type: "datetime2", nullable: true),
                    NextMaintenanceDate = table.Column<DateTime>(type: "datetime2", nullable: true),
                    Description = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Sensors", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WaterQualityReadings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    Timestamp = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Temperature = table.Column<double>(type: "float(5)", precision: 5, scale: 2, nullable: false),
                    pH = table.Column<double>(type: "float(4)", precision: 4, scale: 2, nullable: false),
                    DissolvedOxygen = table.Column<double>(type: "float(5)", precision: 5, scale: 2, nullable: false),
                    Salinity = table.Column<double>(type: "float(5)", precision: 5, scale: 2, nullable: false),
                    Turbidity = table.Column<double>(type: "float(6)", precision: 6, scale: 2, nullable: true),
                    Ammonia = table.Column<double>(type: "float(5)", precision: 5, scale: 2, nullable: true),
                    SensorId = table.Column<int>(type: "int", nullable: true),
                    Notes = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    IsAnomaly = table.Column<bool>(type: "bit", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WaterQualityReadings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_WaterQualityReadings_Sensors_SensorId",
                        column: x => x.SensorId,
                        principalTable: "Sensors",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.InsertData(
                table: "Sensors",
                columns: new[] { "Id", "Description", "InstallationDate", "IsActive", "LastMaintenanceDate", "Location", "Name", "NextMaintenanceDate", "SensorType" },
                values: new object[,]
                {
                    { 1, "Main temperature sensor for Pool A", new DateTime(2026, 5, 24, 9, 20, 4, 913, DateTimeKind.Utc).AddTicks(102), true, null, "Pool A - North", "Sensor 1 - Pool A", null, "Temperature" },
                    { 2, "pH monitoring sensor", new DateTime(2026, 5, 24, 9, 20, 4, 913, DateTimeKind.Utc).AddTicks(112), true, null, "Pool A - Center", "Sensor 2 - Pool A", null, "pH" },
                    { 3, "DO monitoring sensor", new DateTime(2026, 8, 24, 9, 20, 4, 913, DateTimeKind.Utc).AddTicks(114), true, null, "Pool B - South", "Sensor 3 - Pool B", null, "Dissolved Oxygen" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_WaterQualityReadings_SensorId",
                table: "WaterQualityReadings",
                column: "SensorId");

            migrationBuilder.CreateIndex(
                name: "IX_WaterQualityReadings_Timestamp",
                table: "WaterQualityReadings",
                column: "Timestamp");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "WaterQualityReadings");

            migrationBuilder.DropTable(
                name: "Sensors");
        }
    }
}
