using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BTCPayServer.Plugins.Payjoin.Migrations
{
    /// <inheritdoc />
    public partial class SenderCancellation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            ArgumentNullException.ThrowIfNull(migrationBuilder);
            migrationBuilder.AddColumn<string>(
                name: "CancellationRequestId",
                schema: "BTCPayServer.Plugins.Payjoin",
                table: "SenderSessions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancellationTransactionHex",
                schema: "BTCPayServer.Plugins.Payjoin",
                table: "SenderSessions",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            ArgumentNullException.ThrowIfNull(migrationBuilder);
            migrationBuilder.DropColumn(
                name: "CancellationRequestId",
                schema: "BTCPayServer.Plugins.Payjoin",
                table: "SenderSessions");

            migrationBuilder.DropColumn(
                name: "CancellationTransactionHex",
                schema: "BTCPayServer.Plugins.Payjoin",
                table: "SenderSessions");
        }
    }
}
