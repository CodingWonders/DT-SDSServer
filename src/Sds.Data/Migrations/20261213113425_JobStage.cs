using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sds.Data.Migrations
{
    /// <inheritdoc />
    public partial class JobStage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ProgressUtc",
                table: "Jobs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Stage",
                table: "Jobs",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProgressUtc",
                table: "Jobs");

            migrationBuilder.DropColumn(
                name: "Stage",
                table: "Jobs");
        }
    }
}
