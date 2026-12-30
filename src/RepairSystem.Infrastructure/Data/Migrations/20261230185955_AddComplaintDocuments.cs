using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RepairSystem.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddComplaintDocuments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ComplaintDocuments",
                columns: table => new
                {
                    ComplaintDocumentId = table.Column<int>(type: "int", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ComplaintId = table.Column<int>(type: "int", nullable: false),
                    UploadedByUserId = table.Column<int>(type: "int", nullable: false),
                    DocumentType = table.Column<int>(type: "int", nullable: false),
                    OriginalFileName = table.Column<string>(type: "nvarchar(255)", maxLength: 255, nullable: false),
                    ContentType = table.Column<string>(type: "nvarchar(50)", maxLength: 50, nullable: false),
                    FileSizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    FileData = table.Column<byte[]>(type: "varbinary(max)", nullable: false),
                    Sha256Checksum = table.Column<byte[]>(type: "binary(32)", nullable: false),
                    UploadedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplaintDocuments", x => x.ComplaintDocumentId);
                    table.CheckConstraint("CK_ComplaintDocuments_ContentType", "[ContentType] = 'application/pdf'");
                    table.CheckConstraint("CK_ComplaintDocuments_DocumentType", "[DocumentType] IN (0)");
                    table.CheckConstraint("CK_ComplaintDocuments_FileDataLength", "DATALENGTH([FileData]) = [FileSizeBytes]");
                    table.CheckConstraint("CK_ComplaintDocuments_FileSize", "[FileSizeBytes] > 0 AND [FileSizeBytes] <= 5000000");
                    table.ForeignKey(
                        name: "FK_ComplaintDocuments_Complaints_ComplaintId",
                        column: x => x.ComplaintId,
                        principalTable: "Complaints",
                        principalColumn: "ComplaintId",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ComplaintDocuments_Users_UploadedByUserId",
                        column: x => x.UploadedByUserId,
                        principalTable: "Users",
                        principalColumn: "UserId",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ComplaintDocuments_ComplaintId_DocumentType_UploadedAtUtc",
                table: "ComplaintDocuments",
                columns: new[] { "ComplaintId", "DocumentType", "UploadedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ComplaintDocuments_UploadedByUserId",
                table: "ComplaintDocuments",
                column: "UploadedByUserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ComplaintDocuments");
        }
    }
}
