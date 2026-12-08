using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServerBot.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddChannelSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_serverbot_messages_confirmation_msg",
                table: "serverbot_messages");

            migrationBuilder.AddColumn<string>(
                name: "channel",
                table: "serverbot_messages",
                type: "text",
                nullable: false,
                defaultValue: "ipaja");

            migrationBuilder.CreateIndex(
                name: "idx_serverbot_messages_channel_status_received",
                table: "serverbot_messages",
                columns: new[] { "channel", "status", "received_at_utc" });

            migrationBuilder.CreateIndex(
                name: "idx_serverbot_messages_confirmation_msg",
                table: "serverbot_messages",
                columns: new[] { "channel", "chat_id", "confirmation_message_id" },
                filter: "confirmation_message_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_serverbot_messages_channel_status_received",
                table: "serverbot_messages");

            migrationBuilder.DropIndex(
                name: "idx_serverbot_messages_confirmation_msg",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "channel",
                table: "serverbot_messages");

            migrationBuilder.CreateIndex(
                name: "idx_serverbot_messages_confirmation_msg",
                table: "serverbot_messages",
                columns: new[] { "chat_id", "confirmation_message_id" },
                filter: "confirmation_message_id IS NOT NULL");
        }
    }
}
