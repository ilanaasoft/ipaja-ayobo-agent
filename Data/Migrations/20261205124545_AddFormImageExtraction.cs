using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServerBot.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFormImageExtraction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "caption",
                table: "serverbot_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "form_data",
                table: "serverbot_messages",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "form_extraction_error",
                table: "serverbot_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "image_base64",
                table: "serverbot_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "image_file_name",
                table: "serverbot_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "image_mime_type",
                table: "serverbot_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "image_size_bytes",
                table: "serverbot_messages",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "message_type",
                table: "serverbot_messages",
                type: "text",
                nullable: false,
                defaultValue: "text");

            migrationBuilder.AddColumn<string>(
                name: "telegram_file_id",
                table: "serverbot_messages",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "caption",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "form_data",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "form_extraction_error",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "image_base64",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "image_file_name",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "image_mime_type",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "image_size_bytes",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "message_type",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "telegram_file_id",
                table: "serverbot_messages");
        }
    }
}
