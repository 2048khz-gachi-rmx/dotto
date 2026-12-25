using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Dotto.Infrastructure.Database.Migrations
{
    /// <inheritdoc />
    public partial class AddAiSessionMessages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AiSessionMessages",
                columns: table => new
                {
                    MessageId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    TranscriptOwnerId = table.Column<decimal>(type: "numeric(20,0)", nullable: false),
                    TranscriptSessionId = table.Column<string>(type: "character varying(6)", maxLength: 6, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AiSessionMessages", x => x.MessageId);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AiSessionMessages");
        }
    }
}
