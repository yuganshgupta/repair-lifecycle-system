using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RepairSystem.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddPhotoIntegrityMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ImageHeight",
                table: "Attachments",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ImageOrientation",
                table: "Attachments",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ImageWidth",
                table: "Attachments",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "Sha256Checksum",
                table: "Attachments",
                type: "binary(32)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ImageHeight",
                table: "Attachments");

            migrationBuilder.DropColumn(
                name: "ImageOrientation",
                table: "Attachments");

            migrationBuilder.DropColumn(
                name: "ImageWidth",
                table: "Attachments");

            migrationBuilder.DropColumn(
                name: "Sha256Checksum",
                table: "Attachments");
        }
    }
}
