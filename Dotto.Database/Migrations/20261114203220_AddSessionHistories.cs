using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dotto.Infrastructure.Database.Migrations
{
    /// <inheritdoc />
    public partial class AddSessionHistories : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SessionHistories",
                columns: table => new
                {
                    AuthorId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    SessionId = table.Column<string>(type: "character varying(6)", maxLength: 6, nullable: false),
                    Data = table.Column<string>(type: "jsonb", nullable: false),
                    CreatedOn = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SessionHistories", x => new { x.AuthorId, x.SessionId });
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SessionHistories");
        }
    }
}
