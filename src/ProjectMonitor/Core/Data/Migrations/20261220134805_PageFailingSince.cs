using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ProjectMonitor.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class PageFailingSince : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "failing_since",
                schema: "page_monitoring",
                table: "pages",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "failing_since",
                schema: "page_monitoring",
                table: "pages");
        }
    }
}
