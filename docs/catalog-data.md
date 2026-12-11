# Game catalog storage and updates

The catalog is prepared for future import work. No Tarkov item or quest pages are fetched or parsed by this setup.

## Storage

SQLite lives at `App_Data/5000Hours.db` by default. Override `Catalog:DatabasePath` for a persistent production volume. Images will live under `App_Data/images`; the database stores each item's source image URL and a relative storage key, not the image bytes.

- `WikiSourcePages` uses the MediaWiki page ID as its stable key and tracks the imported revision, latest pending revision, and content hash.
- `CatalogItems` stores an item's name, item category, image references, and requirements.
- `StatCategories` defines canonical statistic keys, display names, value kinds, units, aliases, and comparison mode. Adding an unfamiliar stat means adding a category row, not changing the database schema.
- `ItemStats` stores each item/stat value separately. Numeric values use canonical units. Comparisons use the same `StatCategoryKey` and normalized `ContextKey`; `ContextJson` keeps the qualifiers (for example, trader and loyalty level for a price). `OriginalValue` preserves the wiki's source text.
- `QuestRecords` stores quest requirements, objectives, and rewards as JSON arrays so new kinds can be represented without schema migrations.
- `WikiSyncStates` stores the daily change-feed checkpoint.

Examples of stat keys are `weight`, `recoil`, `damage`, `penetration`, `bullet_velocity`, `healing`, and `vendor_price`. Keys and units must be normalized before values are compared. A price should include its vendor and loyalty level in its context rather than being compared with a price from a different vendor.

Requirements, objectives, and rewards are arrays of typed objects. For example, a requirement can be `{ "kind": "trader-level", "target": "Skier", "value": 4, "sourceText": "Skier LL4" }`, and an item reward can be `{ "kind": "item", "itemPageId": 1234, "quantity": 1 }`. Each object keeps a stable `kind` key and structured values; unknown fields and source wording can be retained as JSON for later mapping. Quest rewards that point to an item should reference that item's MediaWiki page ID.

## Source and update flow

The source is the Tarkov Wiki's MediaWiki API. An initial import will create one `WikiSourcePages` row for each tracked item, quest, and relevant template/module, recording its page ID, revision ID, timestamp, and canonical URL.

`DailyWikiSyncService` runs at 03:00 UTC while the web server is running. It queries the global Recent Changes API from the last successful scan (with a small overlap), follows API continuation tokens, and compares changed page IDs with tracked source pages. For a tracked page it records a pending revision; it does not fetch page content. Pages without a pending revision need no re-parse. The future importer will fetch and parse only pending pages, normalize their data, calculate a content hash, and then advance the imported revision. If there are no tracked pages yet, the daily check records its checkpoint without contacting the wiki.

The importer should also track templates/modules that contribute to item or quest data. A change to one of those dependencies may affect a rendered page without changing that page's own revision.

The database and image directory are ignored by Git. Production hosting must mount persistent storage at the configured paths. This first schema is versioned with EF Core migrations.
