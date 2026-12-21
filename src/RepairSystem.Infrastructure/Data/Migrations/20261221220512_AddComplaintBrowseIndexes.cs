using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RepairSystem.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddComplaintBrowseIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Complaints_CreatedAt_ComplaintId",
                table: "Complaints",
                columns: new[] { "CreatedAt", "ComplaintId" },
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "IX_Complaints_CustomerId_CreatedAt_ComplaintId",
                table: "Complaints",
                columns: new[] { "CustomerId", "CreatedAt", "ComplaintId" },
                descending: new[] { false, true, true });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Complaints_CreatedAt_ComplaintId",
                table: "Complaints");

            migrationBuilder.DropIndex(
                name: "IX_Complaints_CustomerId_CreatedAt_ComplaintId",
                table: "Complaints");
        }
    }
}
