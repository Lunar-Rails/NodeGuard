using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NodeGuard.Migrations
{
    /// <inheritdoc />
    public partial class KeepChannelOpenRecommendationHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ChannelOpenRecommendations_NodeId_PeerPubKey",
                table: "ChannelOpenRecommendations");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOpenRecommendations_NodeId_PeerPubKey",
                table: "ChannelOpenRecommendations",
                columns: new[] { "NodeId", "PeerPubKey" });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOpenRecommendations_Open",
                table: "ChannelOpenRecommendations",
                columns: new[] { "NodeId", "PeerPubKey" },
                unique: true,
                filter: "\"Status\" = 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ChannelOpenRecommendations_NodeId_PeerPubKey",
                table: "ChannelOpenRecommendations");

            migrationBuilder.DropIndex(
                name: "IX_ChannelOpenRecommendations_Open",
                table: "ChannelOpenRecommendations");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelOpenRecommendations_NodeId_PeerPubKey",
                table: "ChannelOpenRecommendations",
                columns: new[] { "NodeId", "PeerPubKey" },
                unique: true);
        }
    }
}
