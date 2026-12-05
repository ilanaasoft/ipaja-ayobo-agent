using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ServerBot.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "serverbot_messages",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    telegram_update_id = table.Column<int>(type: "integer", nullable: false),
                    telegram_message_id = table.Column<int>(type: "integer", nullable: false),
                    chat_id = table.Column<long>(type: "bigint", nullable: false),
                    chat_title = table.Column<string>(type: "text", nullable: true),
                    sender_id = table.Column<long>(type: "bigint", nullable: true),
                    sender_username = table.Column<string>(type: "text", nullable: true),
                    sender_name = table.Column<string>(type: "text", nullable: true),
                    text = table.Column<string>(type: "text", nullable: false),
                    received_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false, defaultValue: "Pending"),
                    attempt_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    last_attempt_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    acknowledged_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ack_response = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("serverbot_messages_pkey", x => x.id);
                });

            migrationBuilder.Sql("""
                CREATE TABLE IF NOT EXISTS serverbot_settings (
                    key text NOT NULL,
                    value text NOT NULL,
                    updated_at timestamp with time zone NOT NULL DEFAULT NOW(),
                    CONSTRAINT serverbot_settings_pkey PRIMARY KEY (key)
                );
                """);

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

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "serverbot_messages");

            migrationBuilder.DropTable(
                name: "serverbot_settings");
        }
    }
}
