# Game catalog storage and updates

## Storage

SQLite lives at `App_Data/5000Hours.db` by default. Override `Catalog:DatabasePath` for a persistent production volume. Item images are downloaded as 256-pixel thumbnails under `App_Data/images`; the database stores each item's source image URL and a relative storage key, not the image bytes.

- `WikiSourcePages` uses the MediaWiki page ID as its stable key and tracks the imported revision, latest pending revision, and content hash.
- `CatalogItems` stores an item's name, item category, Tarkov game-item ID, image references, and requirements. The game-item ID links Wiki pages to the price feed without fuzzy name matching.
- `StatCategories` defines canonical statistic keys, display names, value kinds, units, aliases, and comparison mode. Adding an unfamiliar stat means adding a category row, not changing the database schema.
- `ItemStats` stores each item/stat value separately. Numeric values use canonical units. Comparisons use the same `StatCategoryKey` and normalized `ContextKey`; `ContextJson` keeps the qualifiers (for example, trader and loyalty level for a price). `OriginalValue` preserves the wiki's source text.
- `QuestRecords` stores quest requirements, objectives, and rewards as JSON arrays so new kinds can be represented without schema migrations.
- `WikiSyncStates` stores the daily change-feed checkpoint.

Examples of stat keys are `weight`, `recoil`, `damage`, `penetration`, `bullet_velocity`, `healing`, `vendor_price`, and `trader_buy_price`. Trader offers retain their source currency, direction, trader, and (for purchases) loyalty level in their unit and context, so only comparable offers are grouped together.

Requirements, objectives, and rewards are arrays of typed objects. For example, a requirement can be `{ "kind": "trader-level", "target": "Skier", "value": 4, "sourceText": "Skier LL4" }`, and an item reward can be `{ "kind": "item", "itemPageId": 1234, "quantity": 1 }`. Each object keeps a stable `kind` key and structured values; unknown fields and source wording can be retained as JSON for later mapping. Quest rewards that point to an item should reference that item's MediaWiki page ID.

## Initial Tarkov Wiki import

From the `5000Hours` project folder, run:

```powershell
dotnet run -- --import-tarkov-wiki
```

This command discovers item categories (including nested subcategories), weapons, ammunition, weapon mods, gear, medical supplies, food, armor, and quests through the Tarkov Wiki MediaWiki API. It imports page IDs, revisions, source URLs, infobox statistics and requirements, quest descriptions/objectives/rewards, and item images. It exits when the import completes; run `dotnet run` separately to start the website. Importing again refreshes the discovered pages and is safe to repeat.

The importer retains each page's revision ID, source URL, and original statistic text. Values that cannot be parsed as a single number remain text rather than being guessed. Numeric values are normalized for recognized units such as item weight. Images retain their source URL and are stored separately from SQLite. Verify the wiki's current content and image license before redistributing imported data or assets.

If the catalog is empty, the game page explains how to run the import. The question generator creates numeric stat-value questions and highest/lowest comparisons, sampling close distractors and only comparing matching item categories, stat keys, units, and contexts. Exam XP, checkmodifier, durability burn, and cooling stats remain in storage but are excluded from questions. Weapon-mod questions are limited to muzzle devices, foregrips, and sights/scopes; other weapon mods are omitted from stat and price questions. Answer order is deterministic per game and round, so everyone connected during a round sees the same choices and correct answer. Item images are served from local storage, and comparison results show the measured stat for every item.

## Source and update flow

The source is the Tarkov Wiki's MediaWiki API. The initial import creates one `WikiSourcePages` row for each successfully parsed item or quest page, recording its page ID, revision ID, timestamp, and canonical URL.

Trader offers come from Tarkov.dev's public JSON data: [`regular/items`](https://json.tarkov.dev/regular/items) provides `sellToTrader` offers (what a trader pays the player) and `buyFromTrader` offers (what the player pays a trader), while [`regular/traders_en`](https://json.tarkov.dev/regular/traders_en) maps trader IDs to English names. Prices are matched using the Wiki infobox `node` ID and Tarkov.dev item ID. The source currency is retained (for example, Peacekeeper prices are shown in USD); converted RUB values are used only when the source currency amount is unavailable. Purchase offers retain their minimum trader level. Ref buyback offers are omitted from quiz questions. Each successful sync replaces the stored trader-offer rows as one database transaction; an unavailable or malformed feed does not erase the previous prices. The initial Wiki import and daily update both refresh prices. To refresh prices without re-importing the Wiki, run:

```powershell
dotnet run -- --sync-tarkov-prices
```

Run the Wiki import once after updating to populate game-item IDs before using the price-only command.

`DailyWikiSyncService` runs at 03:00 UTC while the web server is running. It queries the global Recent Changes API from the last successful scan (with a small overlap), follows API continuation tokens, and compares changed page IDs with tracked source pages. Changed pages are fetched and re-parsed; a category scan also discovers and imports new pages. The question generator refreshes its catalog after imports while preserving any question already generated for the active round.

The scan and import require the website process to be running at the scheduled time. A change to a wiki template can affect rendered pages without changing the page's own revision; template dependency tracking is not currently implemented.

The database and image directory are ignored by Git. Production hosting must mount persistent storage at the configured paths. This first schema is versioned with EF Core migrations.
