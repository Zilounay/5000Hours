using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace _5000Hours.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGameItemId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GameItemId",
                table: "CatalogItems",
                type: "TEXT",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_GameItemId",
                table: "CatalogItems",
                column: "GameItemId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CatalogItems_GameItemId",
                table: "CatalogItems");

            migrationBuilder.DropColumn(
                name: "GameItemId",
                table: "CatalogItems");
        }
    }
}
