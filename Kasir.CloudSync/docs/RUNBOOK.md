# Kasir.CloudSync — Operations Runbook

Final ops guide covering day-to-day running of the Phase 6 cloud sync
pipeline. If you're reading this fresh, also skim:

- `PHASE-A-PROOF.md` — what the pipeline is
- `INITIAL-LOAD.md` — first-time provisioning
- `LITESTREAM-DRILL.md` — DR drill (monthly)
- `CAPACITY.md` — Supabase free-tier monitoring
- `SCHEMA-DRIFT.md` (in repo `docs/`) — adding new columns safely
- `gate-a0-2-litestream-decision.md` (in repo `plans/`) — Litestream
  install steps

This runbook is the single doc you should be able to follow at 4 AM.

---

## Architecture (one paragraph)

Three POS registers each have a local SQLite (`kasir.db`). Existing LAN
sync via SMB outbox keeps them in agreement. **Kasir.CloudSync** runs
as a Windows service on the gateway (Register 01 by default), polls
`sync_queue` for rows where `cloud_synced=0 AND status='synced'`, and
ships them to **Supabase Postgres (Singapore)** via parameterised
`INSERT ... ON CONFLICT DO UPDATE`. Independently, **Litestream**
streams the SQLite WAL to **Cloudflare R2** for byte-level disaster
recovery. The POS never talks to the cloud — internet failure cannot
block a sale.

---

## Daily / passive operation

You shouldn't need to do anything daily. The service runs, polls every
30 seconds, ships rows when they're available.

If you want to spot-check:

```cmd
:: Check the local /health endpoint on the gateway
curl http://localhost:5080/health
```

Or from any machine with Supabase access:

```sql
SELECT updated_at, payload->>'status' AS status,
       payload->>'outbox_depth' AS outbox_depth
FROM _sync_health WHERE id = 'current';
```

Healthy = `payload->>'status' = 'healthy'` and `updated_at` within the
last few minutes.

---

## Startup

The service is registered as a Windows service. Manual control:

```cmd
sc start Kasir.CloudSync
sc stop  Kasir.CloudSync
sc query Kasir.CloudSync
```

Logs go to the Windows Event Log under `Application` source
`Kasir.CloudSync`. Tail for live output: open Event Viewer ->
Windows Logs -> Application -> Filter Current Log -> Source =
Kasir.CloudSync.

For dev runs from the command line:

```cmd
cd C:\path\to\kasir-pos
dotnet run --project Kasir.CloudSync
```

---

## Shutdown / restart

```cmd
sc stop Kasir.CloudSync
:: Wait for service status STOPPED (1-2 seconds)
sc start Kasir.CloudSync
```

The worker checkpoints after every batch via `MarkCloudSynced`, so
resumes don't lose or duplicate rows.

If the service is unresponsive to `sc stop`:

```cmd
taskkill /IM Kasir.CloudSync.exe /F
sc start Kasir.CloudSync
```

A force-kill mid-batch is safe: the rows in flight stay
`cloud_synced=0`, the next tick picks them up, and the
`ON CONFLICT DO UPDATE` makes the retry idempotent.

---

## The cloud upload switch (`cloud_upload_enabled`) and the in-app uploader

One switch, read from the `config` table of the till's `kasir.db` (no screen for
it), turns on everything this section describes, in BOTH hosts: the standalone
exe / service above and the uploader that can run inside the POS app
(`Kasir.Avalonia`). It is **off by default**.

| Setting | Meaning |
|---|---|
| `cloud_upload_enabled` | `true` or `1` (any case) = on. Absent, empty or anything else = off |
| `cloud_push_dashboard_movements` | Second switch, only counts when the first is on. Pushes the stock movements the till wrote for website requests (ids from 5,000,000,000: goods receipts, returns, count adjustments). **Turn it on together with the website stock-formula change** that expects those rows; until then leave it off |

```sql
INSERT INTO config (key, value) VALUES ('cloud_upload_enabled', 'true')
  ON CONFLICT(key) DO UPDATE SET value = excluded.value;
```

### Switch off: the standalone worker behaves exactly as before

With `cloud_upload_enabled` absent or false, the standalone worker does none of
the following (each is gated on the switch where it happens):

| New behaviour (switch on only) | Where it is gated |
|---|---|
| Single till (no LAN sync) sends sales without waiting for `status='synced'` | `SyncQueueRepository.LanSyncedFilter` |
| Sales go up as header AND lines; only the till's own journals | `OutboxRouter.ShipTableAsync` |
| Refused stock lines / shifts are asked again and re-keyed | `WatermarkPusher.ResolveConflictsAsync`, `CloudSyncWorker.RunStepsAsync` |
| Pass for ids from 5,000,000,000 (also needs `cloud_push_dashboard_movements`) | `WatermarkPusher.PushStockMovementsAsync`, `CloudSyncWorker.RunStepsAsync` |
| Register-change clamp of the stock watermark and its warning | `WatermarkPusher.PushStockMovementsAsync` |
| A tick that throws is survived instead of ending the worker (the switch is read defensively: a failed read keeps the last known value) | `CloudSyncWorker.ExecuteAsync` (`surviveTickException`) |

What stays on regardless of the switch (changes that cannot depend on it):
the 60 s backoff cap and the 10 minute wait for an invalid register id
(`UploadLoop`, `BackoffPolicy`), 64-bit sale line ids, the unsent-count scope
below, the snapshot builder's rounding of legacy quantities, and register 99
never pulling website requests (below).

**Before deploying a build with this change to a till that runs the standalone
service:** the service reads its own copy of the till's config. If the key is
absent there, it behaves as before this change. Check
`SELECT value FROM config WHERE key IN ('cloud_upload_enabled','cloud_push_dashboard_movements')`
on that database first, so a switch set for testing is not carried along by accident.
The standalone worker reads the switch on every tick (no restart); the in-app
host reads it at start and, once running, only to notice it was turned off.

### In-app uploader

- Read when the app starts (after the database is opened). Turning it ON needs
  an app restart. Turning it OFF while the app runs makes the uploader log
  `cloud_upload_enabled was turned off: the uploader inside the POS stops now`
  and end cleanly at its next tick (within a minute); it does not start again
  until the app is restarted with the switch on. No exception reaches the app.
- Off: nothing is started, nothing is logged, no cloud code runs.
- On, but no saved cloud credentials on this PC (same DPAPI store the
  standalone worker uses): the uploader is not started and one line saying why
  goes to `logs/cloud-upload.log` next to the app.
- It runs on a background thread with its own SQLite connection
  (`busy_timeout=5000`, `synchronous=FULL`); the sale screen never waits for it.
  A failing tick, one that throws included, is logged and retried with a backoff
  of at most 60 seconds (a wrong register id waits 10 minutes); the app never
  shows a dialog for it. If the switch cannot be read at a moment (SQLite busy
  beyond its timeout) the last known value is kept, one warning is logged, and
  the uploader carries on.
- Closing the POS only signals the uploader to stop; it does not wait for it,
  and the process may end first. That is safe: a sale is one cloud transaction
  (all of it or none of it), the local "sent" mark is written only after the
  cloud committed, and a sale that was committed but not marked is simply sent
  again and changes nothing. Nothing is lost or doubled by a kill.
- Do not run the standalone worker on the same database at the same time. It
  would be safe (every upload is idempotent, a re-key that finds the row already
  moved leaves it alone) but wasteful.
- If `data/kasir.db` is replaced while the app runs (cloud import), restart the
  app so the uploader reopens the new file.

### What a sale upload does (switch on)

- **Single till.** With no LAN hub configured (`sync_enabled` not true, or
  `sync_hub_share` blank) every queued sale is sent. With a LAN hub configured
  only rows the LAN push already marked `synced` are sent.
- **Header and lines in one transaction.** Quantities go up x100 and come back
  down /100; the cloud numbers the lines (`sale_items_id_seq`).
- **Own journals only.** A till uploads only journals numbered
  `KLR-<its register_id>-...`. A queued `sales` row for any other journal is
  never uploaded, header or lines. What happens to it depends on what it is:
  - **Not a till receipt at all** (legacy `GHIST-` numbers from a snapshot,
    FoxPro numbers): marked "not for upload": `sync_queue.cloud_synced = 2`,
    `last_error = 'not_for_upload: ...'`. It leaves the pending list and every
    unsent count, stays in the table, and one log line says how many were marked.
  - **A till receipt of another register** (`KLR-<other>-...`): NOT marked and
    NOT dropped. It may well be this till's own sale from before `register_id`
    was edited by hand. It stays unsent (`cloud_synced = 0`, `last_error =
    'foreign_register: ...'`), is read after every other pending row (so a pile
    of them cannot starve the sales behind it), and ONE Warning, repeated at
    most every 10 minutes, names the sales and says to re-pair the till. If
    `register_id` is set back, they upload on the next tick and the note is
    cleared.
  If `register_id` is not a number nothing is classified and nothing is marked;
  the log says so once.
- **Lines are insert-once.** If the cloud has no lines for the sale they are
  inserted. If it has identical lines nothing is written. If it has DIFFERENT
  lines (product, quantity or value, in order) the whole sale, header included, is
  rolled back and held back with `last_error` starting
  `journal_conflict: lines_conflict ...`; the cloud's lines are never deleted,
  replaced or changed. It is counted with the other held-back sales, logged once
  when it first happens, and asked again every 10 minutes. A person decides
  which side is right (fix the cloud lines, or accept that the till's copy of the
  sale is wrong); the retry then succeeds on its own.
- **A sale the cloud rejects** (for example a product it does not know) is rolled
  back whole, logged, and retried every 10 minutes; other sales continue.
- **Missing database privilege.** If the cloud database refuses the upload with
  SQLSTATE 42501, one log line (Error, repeated at most every 10 minutes) names
  the object and what to grant. The database role the till connects as needs:
  `INSERT, UPDATE` on `public.sales`, `INSERT, SELECT` on `public.sale_items` and
  **`USAGE` on `public.sale_items_id_seq`** (the sequence that numbers the lines).
  The sales stay queued and go up by themselves once the grant is fixed.

### Register number changes

Editing `register_id` by hand under a till that already uploaded is not
supported. When the worker sees a different register than the one its stock
watermark belongs to, it logs one warning (`register_id was changed from X to Y
without re-pairing this till ...`) and reads the new register's id range from
its start. Stock lines written under the OLD register id that had not been
uploaded yet are NOT uploaded any more (their ids are outside the new range;
the worker does not drain an old range). Sales written under the old register
number are not uploaded either: their journals read `KLR-<old>-...`, which is
not this till's number (see "Own journals only"); the worker logs a separate
Warning that names them. They are kept unsent, not dropped, so **the unsent
count stays above zero until the till is re-paired. That is intended**: it is
the visible sign that sales are still waiting. To change a till's number,
re-pair it (cloud import with a new pair code).

### Register 99 (practice till)

Register 99 (also written `099`, ` 99 ` or `KLR-99` in `register_id`: the number
is compared, not the exact text) never pulls website requests, whatever else is
switched on: the
requests are addressed to the hub or to every register, and applying them on
the practice till would consume real receipts and counts. Because only the pull
creates ids from 5,000,000,000, register 99 cannot create such rows, so
`supabase/scripts/wipe-test-register-99.sql` (which refuses to delete
5,000,000,000+ rows) stays valid.

### Counts and queue size

The unsent counts shown in the app (`CloudSyncStatusModel`) and in the health
heartbeat (`HealthService.OutboxDepth`) count only rows for tables in the
configured outbox scope (default `sales`) and only rows meant for upload
(`cloud_synced = 0`). Rows marked not-for-upload are not counted; sales of another
register number stay counted (see "Register number changes"). In the POS the
scope is always the default (`sales`): the uploader inside the app is never
configured otherwise. A standalone worker with other `OutboxTables` is not
reflected in the app's count. Nothing is
pruned: `sync_queue` keeps its rows after they are sent (about one row for the
sale and one more for each later change to it, such as a void).

### Snapshot with legacy quantities

The snapshot builder turns cloud quantities (x100) back into plain units. For
journals that are not `KLR-<nn>-` till sales (legacy `GHIST-`/`GSMRY-` lines,
for example 6.5 kg stored as 650), a quantity that is not a whole number of
units is rounded to the nearest unit (half away from zero, at least 1 when the
original is above zero) and counted; the build logs ONE warning with the count
and the first example. A till-written sale with a quantity that is not a
multiple of 100 still fails the build loudly: that is a bug, not legacy data.

### Known limits

- **Products are not uploaded by this path.** A sale of a product the cloud does
  not know is rejected by the foreign key and retried every 10 minutes for as
  long as the cloud lacks the product. Nothing is lost locally; the website
  misses that revenue. Until products go up from the till (or the legacy sync
  keeps feeding them), a product created on the till must also reach the cloud
  another way.
- **No draining of an old register's range** (see "Register number changes").
- **A refused stock line is re-keyed only when it is the till's own line.**
  Legacy / archived rows, ids outside this register's range, open shifts, more
  than 200 stock re-keys or 50 shift re-keys over the life of a database, and any
  id while `register_id` is invalid stay in their conflict list: reported, not
  chased.
- **Re-keying moves a line to a new id.** An old plain-unit till row that is
  re-keyed lands above `stock_ledger_x100_from_id` (the only marker of the ledger
  scale; nothing reads it today), and views that sort by `doc_date, id` or by id
  alone may order the line differently afterwards.
- **The identity check for a refused stock line cannot tell apart two lines of the
  same journal, product, type, date and quantity.** If the cloud row at the id is
  such a twin it is accepted as the same movement.
- **"LAN configured" now means `sync_enabled` true AND a non-blank
  `sync_hub_share`.** A LAN install that set only `sync_hub_share` is treated as a
  single till when the switch is on. No LAN install exists today.
- **Two uploaders on one database** (the in-app host and a standalone worker) are
  safe but double the traffic; one process should own the database.
- **A cloud import under a running uploader** needs an app restart.
- **The snapshot divides line quantities by 100 whether or not the switch is on.**
  Accepted as it is: only the till's upload depends on the switch, the snapshot
  builder always reads the cloud's quantities as x100.
- **The own-receipt rule knows only the prefix `KLR`.** Today only `KLR` is written
  (`SalesService`), but `sales` also allows `doc_type = 'SALE_RETURN'` and legacy
  returns used `RKL`/`RKD`. When sales returns are built, the own-receipt rule
  (`OutboxRouter.SeparateOwnSales`, `Numbering.IsReceiptNumber`) must be extended
  to their journal prefix, or a return journal would be marked not for upload.

---

## Alert response

The `/health` endpoint and `_sync_health` Supabase row include an
`alerts` array. Each alert has `severity` (`WARNING` / `CRITICAL`) and
`code`. Response per code:

| Code | Severity | Response |
|---|---|---|
| `LAG_WARNING` | WARNING | Likely transient. If persistent for >30 min, escalate to LAG_CRITICAL. |
| `LAG_CRITICAL` | CRITICAL | Cloud sync is >15 min behind. Check internet on gateway, check Supabase dashboard for outage, check `sc query Kasir.CloudSync`. |
| `OUTBOX_DEEP` | WARNING | Outbox >10K rows. Likely internet outage; will catch up on its own. Stop being concerned if the depth is decreasing. |
| `OUTBOX_FULL` | CRITICAL | Outbox >100K rows. Cloud sync should self-pause. Investigate why dispatch is failing — see logs. Risk: gateway disk fill. |
| `DB_GROWING` | WARNING | Supabase >400 MB. Run `_capacity_summary` to find the largest tables. Consider pruning or upgrading. |
| `DB_NEAR_CEILING` | CRITICAL | Supabase >475 MB. INSERTs will start failing soon. Either prune (carefully) or upgrade to Pro within days. |
| `ERROR_RATE` | WARNING | >10 errors per 5 min on a single table. Check Event Log for the actual exception — usually a column-type drift. |

A critical alert that persists >24h = open an incident; the local POS
is unaffected but the cloud mirror is no longer trustworthy.

---

## Capacity check (monthly)

```sql
-- Supabase psql
SELECT * FROM _capacity_total;
SELECT * FROM _capacity_summary LIMIT 10;
SELECT * FROM _trgm_status;
```

Record `_capacity_total.bytes_total` in a calendar entry. After 4 weeks
of samples, compute weekly growth and run
`CapacityMonitor.ProjectedDaysUntilCeiling`. Any projection under 90
days = act now.

---

## Key rotation (quarterly)

1. **Supabase service-role key**:
   - Supabase dashboard -> Project Settings -> API -> Service Role -> Reveal
   - Generate new -> copy
   - On gateway: re-encrypt via DPAPI (the Kasir.CloudSync first-run
     prompt; or run `dotnet run --project Kasir.CloudSync -- --reset-credentials`)
   - Restart service: `sc stop && sc start Kasir.CloudSync`
   - Verify next /health request shows healthy
   - In Supabase dashboard, revoke the old key

2. **Cloudflare R2 token** (Litestream):
   - Cloudflare dashboard -> R2 -> Manage API Tokens -> Create
   - Update `C:\ProgramData\Litestream\litestream.yml`
   - `sc stop Litestream && sc start Litestream`
   - Run a drill (`Tools/LitestreamDrill/restore-and-verify.ps1`) to
     confirm the new token works
   - Revoke the old token

3. **HMAC sync key** (LAN sync between registers): not part of cloud
   sync. Documented in the legacy sync runbook; rotation requires
   coordinated restart of all 3 registers + hub.

---

## Adding a new column to a synced table

This is the most common change after first install. Procedure:

1. Add the column to `Kasir.Core/Data/Schema.sql` (the SQLite source).
2. Run the matching `ALTER TABLE` on every register's `kasir.db`
   (sync_queue style: schema first, code second).
3. Add the column to `Kasir.CloudSync/Sql/{table}.sql`.
4. Add the column to the matching `TableMapping` in
   `Kasir.CloudSync/Generation/TableMappings.cs`.
5. Apply the Postgres `ALTER TABLE` to Supabase.
6. Push. Schema-drift CI must pass.
7. Rebuild + redeploy `Kasir.CloudSync`.

---

## Adding a brand new mirrored table

1. Add the new table to `Kasir.Core/Data/Schema.sql`.
2. Add it to `Kasir.Core.Sync.SyncConfig.SyncedTables` (the LAN sync
   trigger registry).
3. Write `Kasir.CloudSync/Sql/{table}.sql` (Postgres DDL).
4. Add a `TableMapping` to `Kasir.CloudSync/Generation/TableMappings.cs`
   and register it in `TableMappings.All`.
5. Add `{table}` to the `TABLES` array in
   `scripts/check-schema-drift.sh`.
6. Add to `InitialLoader.LoadOrder` in dependency-safe position.
7. Push. CI passes. Do NOT use `--initial-load` to backfill the new table: it refuses
   to run once any target table holds rows. Backfill the new table with a one-off
   `INSERT ... SELECT` / copy for that table alone.

---

## Gateway hardware failure recovery

If the gateway machine (Register 01 by default) dies:

1. Designate replacement hardware (another register or a fresh mini-PC).
2. Install .NET 10 runtime + `sqlite3` CLI.
3. Restore `kasir.db`:
   - **Option A (preferred):** Pull from latest LAN sync —
     the SMB outbox has the data, just point the new machine at it.
   - **Option B:** Restore from Litestream WAL via
     `Tools/LitestreamDrill/restore-and-verify.ps1` (run with the
     existing R2 credentials; the `-o` parameter writes the recovered
     DB to a chosen path).
4. Install Litestream on the new machine; copy the `litestream.yml` from
   a backup, set `R2_ACCESS_KEY_ID` + `R2_SECRET_ACCESS_KEY` env vars.
5. Install Kasir.CloudSync; first run will prompt for the Supabase
   service-role key (DPAPI is machine-bound, so the encrypted credential
   on the dead machine is unrecoverable; fetch the key from your
   password manager).
6. `sc start Kasir.CloudSync` — first tick picks up everything that
   was in flight.
7. Run a Litestream drill to confirm the new gateway's WAL replication
   is healthy. Don't skip this — if step 4 was misconfigured we want
   to know now.

Until step 6 completes, **the local SQLite is the only authoritative
data source**. Owners reading the Supabase mirror should be told it is
stale.

---

## Deferred / out of scope

- **Kasir.WebApi (Track B):** local read-only REST API on the hub.
  Gated on Phase A 1-week stability + Phase D health green for a week.
  Not required for cloud sync to function.
- **Hard delete in Postgres mirror:** Phase A chose soft-delete via
  `status='D'`. Hard delete deferred until ops experience tells us
  whether the audit trail is worth more than the storage.
- **Per-register cloud filtering:** every register's outbox ships to
  the same Supabase tables. If multi-store ever happens, add a
  `store_id` column and migrate. Don't pre-build it.

---

## Smoke test for a new operator

These four commands prove the pipeline is alive end-to-end:

```cmd
:: 1. Service is running
sc query Kasir.CloudSync

:: 2. Local health endpoint responds
curl http://localhost:5080/health

:: 3. Litestream service running
sc query Litestream

:: 4. Remote health row is fresh
:: (run in any psql / Supabase Studio session)
:: SELECT updated_at FROM _sync_health WHERE id='current';
:: -> within last 2 minutes = healthy
```

If all four are green, you can leave it alone.
