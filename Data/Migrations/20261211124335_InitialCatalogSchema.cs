using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace _5000Hours.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCatalogSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "StatCategories",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ValueKind = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    CanonicalUnit = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    ComparisonMode = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    AliasesJson = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StatCategories", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "WikiSourcePages",
                columns: table => new
                {
                    PageId = table.Column<long>(type: "INTEGER", nullable: false),
                    NamespaceId = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    CanonicalUrl = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    EntityKind = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    ImportedRevisionId = table.Column<long>(type: "INTEGER", nullable: false),
                    ImportedRevisionAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    PendingRevisionId = table.Column<long>(type: "INTEGER", nullable: true),
                    PendingRevisionAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: true),
                    ImportedDataHash = table.Column<string>(type: "TEXT", nullable: true),
                    LastImportedAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WikiSourcePages", x => x.PageId);
                });

            migrationBuilder.CreateTable(
                name: "WikiSyncStates",
                columns: table => new
                {
                    Key = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    LastSuccessfulRunAtUtc = table.Column<DateTimeOffset>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WikiSyncStates", x => x.Key);
                });

            migrationBuilder.CreateTable(
                name: "CatalogItems",
                columns: table => new
                {
                    PageId = table.Column<long>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    CategoryKey = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    ImageSourceUrl = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: true),
                    ImageStorageKey = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    RequirementsJson = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogItems", x => x.PageId);
                    table.ForeignKey(
                        name: "FK_CatalogItems_WikiSourcePages_PageId",
                        column: x => x.PageId,
                        principalTable: "WikiSourcePages",
                        principalColumn: "PageId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "QuestRecords",
                columns: table => new
                {
                    PageId = table.Column<long>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    RequirementsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ObjectivesJson = table.Column<string>(type: "TEXT", nullable: false),
                    RewardsJson = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_QuestRecords", x => x.PageId);
                    table.ForeignKey(
                        name: "FK_QuestRecords_WikiSourcePages_PageId",
                        column: x => x.PageId,
                        principalTable: "WikiSourcePages",
                        principalColumn: "PageId",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ItemStats",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ItemPageId = table.Column<long>(type: "INTEGER", nullable: false),
                    StatCategoryKey = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    NumericValue = table.Column<double>(type: "REAL", nullable: true),
                    TextValue = table.Column<string>(type: "TEXT", nullable: true),
                    Unit = table.Column<string>(type: "TEXT", maxLength: 80, nullable: true),
                    ContextJson = table.Column<string>(type: "TEXT", nullable: false),
                    OriginalValue = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ItemStats", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ItemStats_CatalogItems_ItemPageId",
                        column: x => x.ItemPageId,
                        principalTable: "CatalogItems",
                        principalColumn: "PageId",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ItemStats_StatCategories_StatCategoryKey",
                        column: x => x.StatCategoryKey,
                        principalTable: "StatCategories",
                        principalColumn: "Key",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ItemStats_ItemPageId_StatCategoryKey",
                table: "ItemStats",
                columns: new[] { "ItemPageId", "StatCategoryKey" });

            migrationBuilder.CreateIndex(
                name: "IX_ItemStats_StatCategoryKey",
                table: "ItemStats",
                column: "StatCategoryKey");

            migrationBuilder.CreateIndex(
                name: "IX_WikiSourcePages_NamespaceId_Title",
                table: "WikiSourcePages",
                columns: new[] { "NamespaceId", "Title" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ItemStats");

            migrationBuilder.DropTable(
                name: "QuestRecords");

            migrationBuilder.DropTable(
                name: "WikiSyncStates");

            migrationBuilder.DropTable(
                name: "CatalogItems");

            migrationBuilder.DropTable(
                name: "StatCategories");

            migrationBuilder.DropTable(
                name: "WikiSourcePages");
        }
    }
}
