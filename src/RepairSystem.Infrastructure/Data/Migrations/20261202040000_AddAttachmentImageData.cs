using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RepairSystem.Infrastructure.Data.Migrations;

public partial class AddAttachmentImageData : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<byte[]>(
            name: "ImageData", table: "Attachments",
            type: "varbinary(max)", nullable: true);
        migrationBuilder.AddCheckConstraint(
            name: "CK_Attachments_ImageDataLength", table: "Attachments",
            sql: "[ImageData] IS NULL OR DATALENGTH([ImageData]) = [FileSizeBytes]");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Rolling back after new uploads would otherwise destroy image data.
        migrationBuilder.Sql("IF EXISTS (SELECT 1 FROM [Attachments] WHERE [ImageData] IS NOT NULL) THROW 51000, 'Cannot remove stored image data. Export and verify images before rollback.', 1;");
        migrationBuilder.DropCheckConstraint(
            name: "CK_Attachments_ImageDataLength", table: "Attachments");
        migrationBuilder.DropColumn(name: "ImageData", table: "Attachments");
    }
}
