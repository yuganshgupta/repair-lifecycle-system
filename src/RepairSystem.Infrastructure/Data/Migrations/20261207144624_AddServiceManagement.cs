using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RepairSystem.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddServiceManagement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "RepairDisputes",
                columns: table => new
                {
                    ComplaintId = table.Column<int>(type: "int", nullable: false),
                    Category = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    RaisedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Resolution = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    ResolvedByUserId = table.Column<int>(type: "int", nullable: true),
                    ResolvedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "rowversion", rowVersion: true, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepairDisputes", x => x.ComplaintId);
                    table.CheckConstraint("CK_RepairDisputes_Category", "[Category] IN ('Diagnostic', 'Pricing')");
                    table.CheckConstraint("CK_RepairDisputes_Resolution", "([ResolvedAtUtc] IS NULL AND [ResolvedByUserId] IS NULL AND [Resolution] IS NULL) OR ([ResolvedAtUtc] IS NOT NULL AND [ResolvedByUserId] IS NOT NULL AND [Resolution] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_RepairDisputes_Complaints_ComplaintId",
                        column: x => x.ComplaintId,
                        principalTable: "Complaints",
                        principalColumn: "ComplaintId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RepairDisputes_Users_ResolvedByUserId",
                        column: x => x.ResolvedByUserId,
                        principalTable: "Users",
                        principalColumn: "UserId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ServiceRateSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "int", nullable: false),
                    InspectionFee = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    LaborRate = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: true),
                    Revision = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServiceRateSettings", x => x.Id);
                    table.CheckConstraint("CK_ServiceRateSettings_Positive", "[InspectionFee] > 0 AND ([LaborRate] IS NULL OR [LaborRate] > 0)");
                    table.CheckConstraint("CK_ServiceRateSettings_Singleton", "[Id] = 1");
                });

            migrationBuilder.InsertData(
                table: "ServiceRateSettings",
                columns: new[] { "Id", "InspectionFee", "LaborRate", "Revision" },
                values: new object[] { 1, 300m, null, 1L });

            migrationBuilder.CreateIndex(
                name: "IX_RepairDisputes_ResolvedByUserId",
                table: "RepairDisputes",
                column: "ResolvedByUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "RepairDisputes");

            migrationBuilder.DropTable(
                name: "ServiceRateSettings");
        }
    }
}
