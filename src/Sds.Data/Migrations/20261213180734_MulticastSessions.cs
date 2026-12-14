using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sds.Data.Migrations
{
    /// <inheritdoc />
    public partial class MulticastSessions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BlockSize",
                table: "MulticastTransmissions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "GroupAddress",
                table: "MulticastTransmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastError",
                table: "MulticastTransmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PayloadLength",
                table: "MulticastTransmissions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "PayloadPath",
                table: "MulticastTransmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PayloadSha256",
                table: "MulticastTransmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Port",
                table: "MulticastTransmissions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "RateKBps",
                table: "MulticastTransmissions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<long>(
                name: "SessionId",
                table: "MulticastTransmissions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SessionReadyUtc",
                table: "MulticastTransmissions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StreamCount",
                table: "MulticastTransmissions",
                type: "INTEGER",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<string>(
                name: "DisconnectReason",
                table: "MulticastClients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Stream",
                table: "MulticastClients",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "StreamSinceUtc",
                table: "MulticastClients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StreamStartPercent",
                table: "MulticastClients",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BlockSize",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "GroupAddress",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "LastError",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "PayloadLength",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "PayloadPath",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "PayloadSha256",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "Port",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "RateKBps",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "SessionId",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "SessionReadyUtc",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "StreamCount",
                table: "MulticastTransmissions");

            migrationBuilder.DropColumn(
                name: "DisconnectReason",
                table: "MulticastClients");

            migrationBuilder.DropColumn(
                name: "Stream",
                table: "MulticastClients");

            migrationBuilder.DropColumn(
                name: "StreamSinceUtc",
                table: "MulticastClients");

            migrationBuilder.DropColumn(
                name: "StreamStartPercent",
                table: "MulticastClients");
        }
    }
}
