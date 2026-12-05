using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServerBot.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReadStatusAndReadAtUtc : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_serverbot_messages_pending",
                table: "serverbot_messages");

            migrationBuilder.DropIndex(
                name: "idx_serverbot_messages_sent",
                table: "serverbot_messages");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "read_at_utc",
                table: "serverbot_messages",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql(
                """
                UPDATE serverbot_messages SET status = 'Unread' WHERE status = 'Pending';
                UPDATE serverbot_messages SET status = 'Read', read_at_utc = COALESCE(acknowledged_at_utc, NOW()) WHERE status = 'Sent';
                """);

            migrationBuilder.CreateIndex(
                name: "idx_serverbot_messages_read",
                table: "serverbot_messages",
                column: "read_at_utc",
                descending: new bool[0],
                filter: "status = 'Read'");

            migrationBuilder.CreateIndex(
                name: "idx_serverbot_messages_unread",
                table: "serverbot_messages",
                column: "received_at_utc",
                filter: "status = 'Unread'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "idx_serverbot_messages_read",
                table: "serverbot_messages");

            migrationBuilder.DropIndex(
                name: "idx_serverbot_messages_unread",
                table: "serverbot_messages");

            migrationBuilder.Sql(
                """
                UPDATE serverbot_messages SET status = 'Pending' WHERE status = 'Unread';
                UPDATE serverbot_messages SET status = 'Sent', acknowledged_at_utc = COALESCE(acknowledged_at_utc, read_at_utc) WHERE status = 'Read';
                """);

            migrationBuilder.DropColumn(
                name: "read_at_utc",
                table: "serverbot_messages");

            migrationBuilder.CreateIndex(
                name: "idx_serverbot_messages_pending",
                table: "serverbot_messages",
                column: "received_at_utc",
                filter: "status = 'Pending'");

            migrationBuilder.CreateIndex(
                name: "idx_serverbot_messages_sent",
                table: "serverbot_messages",
                column: "acknowledged_at_utc",
                descending: new bool[0],
                filter: "status = 'Sent'");
        }
    }
}
