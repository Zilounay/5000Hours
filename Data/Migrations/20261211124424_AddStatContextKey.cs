using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace _5000Hours.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStatContextKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ItemStats_ItemPageId_StatCategoryKey",
                table: "ItemStats");

            migrationBuilder.AddColumn<string>(
                name: "ContextKey",
                table: "ItemStats",
                type: "TEXT",
                maxLength: 500,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_ItemStats_ItemPageId_StatCategoryKey_ContextKey",
                table: "ItemStats",
                columns: new[] { "ItemPageId", "StatCategoryKey", "ContextKey" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ItemStats_ItemPageId_StatCategoryKey_ContextKey",
                table: "ItemStats");

            migrationBuilder.DropColumn(
                name: "ContextKey",
                table: "ItemStats");

            migrationBuilder.CreateIndex(
                name: "IX_ItemStats_ItemPageId_StatCategoryKey",
                table: "ItemStats",
                columns: new[] { "ItemPageId", "StatCategoryKey" });
        }
    }
}
