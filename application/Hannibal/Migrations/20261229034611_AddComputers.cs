using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hannibal.Migrations
{
    /// <inheritdoc />
    public partial class AddComputers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ComputerId",
                table: "Storages",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Computers",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "text", nullable: false),
                    Id = table.Column<string>(type: "text", nullable: false),
                    Name = table.Column<string>(type: "text", nullable: false),
                    LastSeen = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Computers", x => new { x.UserId, x.Id });
                });

            migrationBuilder.CreateIndex(
                name: "IX_Storages_UserId_ComputerId",
                table: "Storages",
                columns: new[] { "UserId", "ComputerId" });

            migrationBuilder.AddForeignKey(
                name: "FK_Storages_Computers_UserId_ComputerId",
                table: "Storages",
                columns: new[] { "UserId", "ComputerId" },
                principalTable: "Computers",
                principalColumns: new[] { "UserId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Storages_Computers_UserId_ComputerId",
                table: "Storages");

            migrationBuilder.DropTable(
                name: "Computers");

            migrationBuilder.DropIndex(
                name: "IX_Storages_UserId_ComputerId",
                table: "Storages");

            migrationBuilder.DropColumn(
                name: "ComputerId",
                table: "Storages");
        }
    }
}
