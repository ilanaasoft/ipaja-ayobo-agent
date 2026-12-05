using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServerBot.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFormConfirmationFlow : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "confirmation_message_id",
                table: "serverbot_messages",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "confirmed_at_utc",
                table: "serverbot_messages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "confirmed_by_name",
                table: "serverbot_messages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "confirmed_by_user_id",
                table: "serverbot_messages",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "idx_serverbot_messages_confirmation_msg",
                table: "serverbot_messages",
                columns: new[] { "chat_id", "confirmation_message_id" },
                filter: "confirmation_message_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_serverbot_messages_confirmation_msg",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "confirmation_message_id",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "confirmed_at_utc",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "confirmed_by_name",
                table: "serverbot_messages");

            migrationBuilder.DropColumn(
                name: "confirmed_by_user_id",
                table: "serverbot_messages");
        }
    }
}
