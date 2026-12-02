using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NodeGuard.Migrations
{
    /// <inheritdoc />
    public partial class AddReservedChannelOpenPeerFees : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "BaseFeeMsat",
                table: "ReservedChannelOpenPeers",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "FeeRatePpm",
                table: "ReservedChannelOpenPeers",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BaseFeeMsat",
                table: "ReservedChannelOpenPeers");

            migrationBuilder.DropColumn(
                name: "FeeRatePpm",
                table: "ReservedChannelOpenPeers");
        }
    }
}
