using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NextCueX.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ClientCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BearerCreatedAtUtc",
                table: "Clients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Device",
                table: "Clients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExpiresAtUtc",
                table: "Clients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Purpose",
                table: "Clients",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RotatedAtUtc",
                table: "Clients",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BearerCreatedAtUtc",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "Device",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "ExpiresAtUtc",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "Purpose",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "RotatedAtUtc",
                table: "Clients");
        }
    }
}
