# Initial Load — Phase C US-C2

One-shot bulk loader that ships every row of every registered TableMapping
from the local SQLite to Supabase Postgres. Run **once** when first
provisioning the cloud mirror, before steady-state outbox sync starts.

## Pre-requisites

- Phase A Gate A0.1 passed (TLS to Supabase confirmed)
- Phase A Gate A0.3 applied to the source `kasir.db` (sync_queue has
  cloud_synced columns; not strictly required for the loader, but the
  steady-state worker will not start without it)
- Supabase project provisioned in Singapore region with empty target tables
- All `Kasir.CloudSync/Sql/*.sql` DDL files applied to Supabase

## Apply the DDL once

```bash
# All DDL in dependency-safe order (parent tables first):
for t in departments accounts locations credit_cards subsidiaries members \
         products product_barcodes discounts discount_partners \
         purchases sales sale_items \
         cash_transactions memorial_journals orders \
         stock_transfers stock_adjustments stock_movements; do
    psql "$KASIR_CLOUDSYNC_SUPABASE" -f "Kasir.CloudSync/Sql/$t.sql"
done
```

## Run the loader

```bash
export KASIR_CLOUDSYNC_SUPABASE="Host=db.PROJECT.supabase.co;Port=5432;Database=postgres;Username=postgres;Password=...;SslMode=Require"
export KASIR_CLOUDSYNC_DBPATH="/path/to/kasir.db"

cd kasir-pos
dotnet run --project Kasir.CloudSync -- --initial-load
```

Exit codes:
- `0` — every table loaded with row-count parity, FK constraints applied
- `1` — at least one parity mismatch OR FK constraint failed (see logs)
- `64` — missing `KASIR_CLOUDSYNC_SUPABASE` or `KASIR_CLOUDSYNC_DBPATH`

Optional flags:
- `--skip-orphans` — bypass the pre-load orphan scan. Use when you've
  already verified the source manually and want to ship anyway.
  Orphan rows that point at missing parents will still fail at the
  FK constraint step at the end of the load.
- `--skip-constraints` — load data but do NOT apply `Sql/constraints.sql`
  at the end. Use when you want a FK-less mirror for analytics-only
  scenarios. Strongly recommend running constraints.sql separately
  later.

## What the loader does

1. **Orphan scan** (skipped with `--skip-orphans`) — `OrphanScanner`
   queries SQLite for rows whose FK parents are missing (e.g.
   `sale_items.product_code` pointing at a `products` row that does not
   exist). If any orphans are found, the loader logs the count and
   sample keys and aborts with exit 1. Re-run with `--skip-orphans` to
   load anyway.
2. **Empty-target check** — every table in `InitialLoader.LoadOrder` must
   hold no rows in Postgres. If any does, the loader logs which tables,
   changes nothing and exits 1 (it never truncates or merges).
3. **`SET session_replication_role = replica`** — disables FK enforcement
   on the Postgres session so child rows can land before parents on the
   wire.
4. **For each table in `InitialLoader.LoadOrder`:**
   - Read all rows from local SQLite via `RowMapper.FromReader` (applies
     the same type conversions as the steady-state worker)
   - Ship in batches of 1,000 via parameterised `INSERT ... ON CONFLICT
     DO UPDATE` (same `UpsertSqlBuilder` used by `GenericSink`)
   - Record SQLite row count vs Postgres row count
5. **`SET session_replication_role = origin`** — re-enables FK
   enforcement.
6. **Parity report** — log per-table SQLite vs Postgres row counts; exit
   1 if any mismatch.
7. **Apply `Sql/constraints.sql`** (skipped with `--skip-constraints`,
   or when parity step 6 has any mismatch). Adds the strict FK
   constraints documented in that file. If a FK fails to apply, an
   orphan escaped step 1 — investigate the offending row and either
   clean the source or skip the offending constraint.

## Scale notes

- Source `kasir.db` is ~55 MB / 343K rows total
- Loader keeps all rows for one table in memory before the upsert phase;
  the largest table (`stock_movements`, ~334K rows) fits comfortably
- Expected wall-clock: 5–15 minutes against a free-tier Supabase project
  on a normal home internet connection
- For a 5–10x speed-up, swap the parameterised UPSERT for `NpgsqlBinaryImporter`
  (COPY) — defer until proven necessary

## After the load

Verify the parity report shows 0 mismatches, then start the steady-state
worker. The first tick will pick up any rows that were modified between
load start and worker start (cloud_synced=0 from the Gate A0.3 migration)
and ship them via the normal outbox path.

## Re-running the loader

The loader only fills an EMPTY database: it refuses to run (and changes
nothing) while any of its target tables holds rows, and it never
truncates. A load that failed half-way therefore has to be cleared by hand
before the next attempt. **Do not run the loader against a cloud the
steady-state worker (or the website) has written to.**
