using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectMonitor.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class NotificationChannels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "incidents_repeat_alert_minutes",
                schema: "core",
                table: "projects",
                type: "integer",
                nullable: false,
                defaultValue: 60);

            migrationBuilder.AddColumn<string>(
                name: "kind",
                schema: "core",
                table: "outbox",
                type: "text",
                nullable: false,
                defaultValue: "info");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_alert_at",
                schema: "core",
                table: "incidents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "muted_by",
                schema: "core",
                table: "incidents",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "muted_until",
                schema: "core",
                table: "incidents",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "reminder_count",
                schema: "core",
                table: "incidents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            // Open incidents from before this release start their reminder clock at their opening time.
            migrationBuilder.Sql("UPDATE core.incidents SET last_alert_at = opened_at WHERE status <> 2;");

            migrationBuilder.CreateTable(
                name: "channel_settings",
                schema: "core",
                columns: table => new
                {
                    channel = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    protected_secrets = table.Column<string>(type: "text", nullable: true),
                    public_info = table.Column<string>(type: "text", nullable: true),
                    cursor = table.Column<long>(type: "bigint", nullable: true),
                    last_connected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_channel_settings", x => x.channel);
                });

            migrationBuilder.CreateTable(
                name: "chat_links",
                schema: "core",
                columns: table => new
                {
                    channel = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    external_user_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_links", x => new { x.channel, x.external_user_id });
                    table.ForeignKey(
                        name: "FK_chat_links_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "chat_messages",
                schema: "core",
                columns: table => new
                {
                    incident_id = table.Column<Guid>(type: "uuid", nullable: false),
                    channel = table.Column<string>(type: "text", nullable: false),
                    destination = table.Column<string>(type: "text", nullable: false),
                    external_message_id = table.Column<string>(type: "text", nullable: false),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_chat_messages", x => new { x.incident_id, x.channel, x.destination });
                    table.ForeignKey(
                        name: "FK_chat_messages_incidents_incident_id",
                        column: x => x.incident_id,
                        principalSchema: "core",
                        principalTable: "incidents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "notification_routes",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    project_id = table.Column<Guid>(type: "uuid", nullable: true),
                    channel = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    destination = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    urgent = table.Column<bool>(type: "boolean", nullable: false),
                    digest = table.Column<bool>(type: "boolean", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_notification_routes", x => x.id);
                    table.ForeignKey(
                        name: "FK_notification_routes_projects_project_id",
                        column: x => x.project_id,
                        principalSchema: "core",
                        principalTable: "projects",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "push_subscriptions",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    endpoint = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    p256dh = table.Column<string>(type: "text", nullable: false),
                    auth = table.Column<string>(type: "text", nullable: false),
                    device_label = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_success_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_push_subscriptions", x => x.id);
                    table.ForeignKey(
                        name: "FK_push_subscriptions_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "identity",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_chat_links_user_id",
                schema: "core",
                table: "chat_links",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_notification_routes_project_id_channel_destination",
                schema: "core",
                table: "notification_routes",
                columns: new[] { "project_id", "channel", "destination" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "IX_push_subscriptions_endpoint",
                schema: "core",
                table: "push_subscriptions",
                column: "endpoint",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_push_subscriptions_user_id",
                schema: "core",
                table: "push_subscriptions",
                column: "user_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "channel_settings",
                schema: "core");

            migrationBuilder.DropTable(
                name: "chat_links",
                schema: "core");

            migrationBuilder.DropTable(
                name: "chat_messages",
                schema: "core");

            migrationBuilder.DropTable(
                name: "notification_routes",
                schema: "core");

            migrationBuilder.DropTable(
                name: "push_subscriptions",
                schema: "core");

            migrationBuilder.DropColumn(
                name: "incidents_repeat_alert_minutes",
                schema: "core",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "kind",
                schema: "core",
                table: "outbox");

            migrationBuilder.DropColumn(
                name: "last_alert_at",
                schema: "core",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "muted_by",
                schema: "core",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "muted_until",
                schema: "core",
                table: "incidents");

            migrationBuilder.DropColumn(
                name: "reminder_count",
                schema: "core",
                table: "incidents");
        }
    }
}
