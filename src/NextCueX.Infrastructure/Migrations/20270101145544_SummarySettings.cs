using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NextCueX.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class SummarySettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SkipReason",
                table: "Deliveries",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SummarySettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    Daily = table.Column<string>(type: "TEXT", nullable: false),
                    Weekly = table.Column<string>(type: "TEXT", nullable: false),
                    Evening = table.Column<string>(type: "TEXT", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SummarySettings", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SummarySettings");

            migrationBuilder.DropColumn(
                name: "SkipReason",
                table: "Deliveries");
        }
    }
}
