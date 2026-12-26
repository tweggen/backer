using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Hannibal.Migrations
{
    /// <inheritdoc />
    public partial class AddRuleChain : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "IncompleteSince",
                table: "Rules",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "SourceChangedAt",
                table: "Rules",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AcceptsIncompleteSource",
                table: "Jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // What is known of the time before: rules whose last job has failed (3), unless it did nothing (0).
            migrationBuilder.Sql(
                """
                UPDATE "Rules" SET "IncompleteSince" = job."LastReported"
                FROM "RuleStates" state JOIN "Jobs" job ON job."Id" = state."RecentJobId"
                WHERE state."RuleId" = "Rules"."Id" AND job."State" = 3 AND job."Operation" <> 0;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IncompleteSince",
                table: "Rules");

            migrationBuilder.DropColumn(
                name: "SourceChangedAt",
                table: "Rules");

            migrationBuilder.DropColumn(
                name: "AcceptsIncompleteSource",
                table: "Jobs");
        }
    }
}
