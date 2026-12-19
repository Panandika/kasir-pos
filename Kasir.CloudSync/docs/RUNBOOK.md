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
  and the process may end first (the one thing closing does wait for, at most 3
  seconds, is one last upload attempt and then the clean-close beat of the alive
  signal, below). That is safe: a sale is one cloud transaction
  (all of it or none of it), the local "sent" mark is written only after the
  cloud committed, and a sale that was committed but not marked is simply sent
  again and changes nothing. Nothing is lost or doubled by a kill.
- Do not run the standalone worker on the same database at the same time. It
  would be safe (every upload is idempotent, a re-key that finds the row already
  moved leaves it alone) but wasteful.
- If `data/kasir.db` is replaced while the app runs (cloud import), restart the
  app so the uploader reopens the new file.

### Alive signal (cutover step 4)

With the switch on, the in-app uploader also tells the website once a minute that
the till is alive, so the dashboard can raise a banner when it is not. It is
the same switch: off sends nothing, and turning it off while the app runs ends
the signal too (the dashboard then shows red 30 minutes later until midnight,
because it can no longer tell "off on purpose" from "dead").

- **What is sent** (one call to the website's `till_heartbeat_report()`, dashboard
  migration 0094): the register number as two digits (`01`), whether it is the
  test till (register 99 under any spelling), one random id per run of the app and
  a beat counter, whether this is the closing beat, how many things are unsent
  (sales in the queue plus stock lines behind the push watermarks), whether the
  oldest unsent item is waiting or just going out (below), how many refused ids
  are unresolved (refused sales plus the remembered stock-line, website-range and
  shift conflicts), the till's own clock, and the app version. The till sends
  **no** "last seen" time: the website stamps every time itself, and uses the
  till's clock only to show how far it is off. The call answers `accepted`,
  `ignored_old_seq` (the website already holds a beat of this run with the same or a
  higher number) or `ignored_other_session` (see "Two copies reporting for one register"); the
  till logs the first ignored beat of a streak, a reminder every 30 beats and when the
  reason changes, and the recovery once.
- **Waiting, or just going out.** "Unsent for 30 minutes" is red only when the same
  item has been waiting all that time, never merely because something was unsent at
  every look of a busy half hour. At each beat the till looks, for each of four
  kinds of item, at the id of the oldest one still waiting: sales (the lowest
  waiting `sync_queue` id), and the stock lines of the three push passes (the lowest
  `stock_movements` id above that pass's watermark). Sales go up in id order, one
  sale per cloud transaction, marked sent only after it committed. Each stock
  pass pushes in id order and a failed push stops at the line that failed, so a
  line that cannot go up stays the oldest of its pass. The beat says "stuck" when
  the oldest id of any kind is the same, and not zero, as at the previous beat; a
  beat with nothing unsent says "not stuck". The first beat of a run has nothing to
  compare with and says "cannot tell" (NULL), like a beat whose count could not be
  read. No clock is involved, so a wrong till clock cannot change the answer. The
  website restarts its 30 minutes whenever a beat says "not stuck" and keeps them
  when it says "stuck" or "cannot tell": **restarting the program never resets how
  long something has been stuck.**
- **A restart does not reset the stuck clock, and does not flash red either.** Items
  left over from the evening go out in the first minute of the next morning's run
  (that is normal), so the banner raises no "unsent" in the first 2 minutes of a
  run. Items that are really stuck turn red again 2 minutes after the start, with
  their true "since" (last night, say). A program that crashes and starts again
  within 5 minutes of its last beat (no clean close) continues the same stretch,
  so a crash loop cannot keep the banner green by restarting. A start after a clean
  close (an update, a normal evening) is a new run with its own 2 minutes.
- **Rows the till will never send as they are are not "waiting".** A sale refused by
  the upload guard (the cloud holds a different sale under that receipt number,
  `last_error` starting `journal_conflict`) and a till receipt for another register
  number (`foreign_register`) stay in the queue by design (neither is uploaded nor
  dropped), but a person has to act on them, not the internet. Both are left out of
  the unsent count and of the oldest-waiting id, and are reported through the
  "cannot be sent" line instead: each distinct receipt counts once, and the
  banner's advice is "do not reset or re-pair the till, call the system operator".
  Only the alive signal changes: the app's own status and the health heartbeat
  (`CountCloudUnsent`) still count every row that has not been uploaded.
- **A count that cannot be read** is sent as unknown, never as 0, and the first
  failure of each count is logged once (with its recovery). The website keeps the
  last value it has and records since when it does not know; a running till whose
  unsent count has been unreadable for 30 minutes shows an amber "cannot be read"
  notice instead of staying green. A clean close does not hide it: a till that
  closed after 30 minutes or more of an unreadable count stays amber ("closed, but
  the count could not be read since ...", advice: switch it on again) until
  midnight or until the count can be read; a count that failed only at the
  closing beat itself raises nothing.
- **Clean close.** Closing the POS normally, `desktop.Shutdown()` (the updater) or
  Windows shutting down / logging off does, in this order and all inside one
  bound of 3 seconds: read what is unsent; if anything is, one last upload pass of
  the uploader (it never overlaps the uploader's own pass and is cut at about two
  fifths of the time that is left); read the counts again; send the closing beat
  with everything that is left of the bound. It never blocks beyond the bound and
  never throws; killing the process or pulling the plug sends nothing, which is
  exactly how the website tells a dead till from a closed one. If the internet is
  down at the moment of closing the beat is lost and the dashboard shows red until
  midnight; that is a true warning of a till that went quiet, not a bug. What is
  left unsent after a clean close stays red overnight ("sent when the till is
  switched on with internet"); the next morning's run keeps the true "since" and
  goes red again 2 minutes after it starts if the items are still stuck.
- **A shutdown that did not happen.** If the process is still running two minutes
  after a closing beat (something cancelled the shutdown), the signal carries on,
  and its next beat reopens the day on the website. The real exit later sends its own
  closing beat as usual. Nothing in the POS calls off a shutdown today.
- **Exit time.** Closing waits for the signal at most 3 seconds, plus up to half a
  second of slack for the thread that waits, so 3.5 seconds at the very worst and
  well under a second with a working link. Any other wait the closing window adds
  (a print drain, say) must run beside it, not after it.
  The print drain does: both places that close the till (the `ShutdownRequested` handler in
  `App.axaml.cs` and `ShellWindow.OnClosed`) call `ExitWait.RunOnce()`, which runs the print drain
  and the closing signal together under one 3.5 second bound, once per closing (a second
  call within 30 seconds does not wait again). `RequestStop()` comes after it in
  `ShellWindow.OnClosed` only: the uploader cannot be started again once stopped, so it is
  stopped only where the window is really gone, never on a shutdown request alone. A slow
  closing writes one line to the crash log naming the slow side (printer or closing signal).
- **Never in the way.** Own loop, own SQLite connection per beat (read-only, a
  2 second lock wait, no durability setting: it only reads), own Postgres connection
  with 8 second limits; a beat that fails or hangs is cut and the next one comes a
  minute later. The first failure of a streak and the recovery are logged
  (`logs/cloud-upload.log`), a long streak every 30th beat. A `register_id` that is
  empty or not usable is logged with its value, once, and the signal starts by
  itself when it is fixed. A missing `register_id` is register 01, as for the
  uploads. If starting the uploader fails (a locked database at boot, credentials
  that cannot be read yet) it is tried again after 10 s, 30 s, 1, 2 and then every 5
  minutes, and the same failure is written to the log once, not at every try (a
  different reason is written again); "off", "no cloud credentials" and a
  configuration error are answers, not failures, and are not retried.
- **One copy of the program per data folder (the single-instance guard).** A second
  start on the same `data/kasir.db` shows a message box and exits: "Program kasir sudah
  terbuka. Kalau jendelanya tidak terlihat, tunggu 10 detik lalu buka lagi. Kalau
  tetap begini, matikan lalu nyalakan ulang komputer." It waits up to 6 seconds first,
  for a copy that is still closing, so a double-click shows nothing for those 6
  seconds. The guard is a lock file under `%LocalAppData%\Kasir\locks`, one per
  database path, held while the program runs; Windows lets go of it however the
  program ends, so nothing is ever left locked after a crash or a power cut. A second
  install in another folder (the office test till, for instance) has its own data
  folder and runs beside it. If the guard cannot be made at all (no rights, no
  folder) the program starts without it. A first copy that is hung with no window
  keeps the lock until it is ended (Task Manager, or restarting the PC), which is why
  the message says what to do. The guard is independent of the alive signal: it is
  live as soon as this version is installed, whatever `cloud_upload_enabled` says.
- **Two copies reporting for one register (the website's rule).** Should two copies
  report for one register (a second copy of the program, a copy of the database on
  another PC), the website keeps the newest run's beats and ignores the other's for
  as long as the newest one is alive, and the till logs "the website ignored a beat
  of register ...: another run of the program is reporting for it" (once, then a
  reminder with the count every 30 beats, about every half hour, for as long as it
  goes on).
  When the newest run stops for more than 2 minutes, the other run's next beat takes
  the row, so a till that is really running is never locked out for the day. A run
  that really is old and silent cannot take over a live one.
- **Keep the till awake.** The signal needs the till PC running. Set its power plan
  to never sleep and never turn the disks off (Control Panel > Power Options >
  Change plan settings > "Put the computer to sleep" = Never). A sleeping till
  looks exactly like a dead one; the website goes red 30 minutes after it fell asleep
  (and amber "has not reported since ..." if nothing has come in for three store days:
  today, yesterday and the day before; one closed day, a Sunday or a holiday, shows
  nothing the next morning, two closed days do).
- **Database role.** The role the till connects as needs `EXECUTE` on
  `public.till_heartbeat_report(text, boolean, text, bigint, boolean, integer,
  boolean, integer, timestamptz, text)` (migration 0094 grants it to
  `service_role`). If it is refused (SQLSTATE 42501) or the function does not exist
  (42883, migration 0094 not applied) the log says which; sales and uploads are not
  affected. The website cannot tell that from a till that never started, so it shows
  the amber "the till has never reported" notice (only while the legacy sync is off
  and no till has reported for three store days).
- **A register that is retired for good** (a real one, not the test register 99):
  unsent and refused data are never hidden by the passing of days, so a retired
  register whose last report still carried some stays red until its row is removed.
  Remove it, in the website's SQL editor:
  `delete from public.till_heartbeat where register_id = '02';` (with the register
  number in place of `02`). A till that reports again simply makes a new row.
- **Not detected.** A till whose screen is frozen but whose background threads still
  run keeps reporting "alive": the signal says the process is running, not that a
  person can sell. A hung sale screen shows as the till going quiet only when the
  process stops too.
- **Deploying.** Order matters:
  1. Apply dashboard migration 0094 first (check that the `migrate` job of the
     dashboard repository is green, or apply it by hand).
  2. Only then let the website with the banner go live (the merge to `main` deploys it).
     If the website is live before 0094, every page shows the amber "Status kasir tidak
     bisa dibaca", before and after cutover, because the banner's view does not exist
     yet; it clears by itself once 0094 is applied.
  3. Then the POS version that sends the signal.
  If migration 0095 (another change) is merged too, apply 0094 first and regenerate
  `src/types/supabase.ts` with the generator rather than merging the two by hand.
- **What the fixture fingerprint protects, and what it does not.**
  `Kasir.CloudSync.Tests/Health/till_heartbeat.fixture.sql` is the till repository's
  copy of the table and the two functions of 0094 for its Postgres tests. The
  dashboard test `till-heartbeat-sql.test.ts` and the POS test
  `TillHeartbeatFixtureTests` (which runs in every plain test run) hold the same
  fingerprint of those three statements. It protects: editing 0094's table or one of
  the two functions in place on one side only, which fails a build until both copies
  and both constants are updated together. It does NOT protect: the grants, row level
  security, comments and the banner view of 0094; a later migration that replaces one
  of the functions (0094 stays unchanged, so both fingerprints stay green: whoever
  writes it must update the till's copy and both constants by hand); that 0094 was
  applied to the live database; or that someone updated both constants without copying
  the SQL. It is a reminder, not a contract test; the Postgres tests
  (`Step4AlivePostgresTests`, in CI) are what prove the till's call against the SQL.
- Not part of the signal yet: log rows and cost pushes (those features do not
  exist yet), so they are not in the unsent count.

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
the visible sign that sales are still waiting. (The website's alive banner reports
them as "cannot be sent", not as "unsent", see "Alive signal".) To change a till's number,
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

### Website price changes (`PRICE_CHANGE`) and the release gate

After the cutover the website owns prices. The price page queues a `PRICE_CHANGE`
request in `pos_stock_requests` (key `PRICE_CHANGE:<code>:<UTC time>`, payload
`{"price_level":0,"new_price":N,"old_price":O}`, all x100) and the till applies it
through the same pull as receipts and counts.

**Release gate: every till must run a build that knows `PRICE_CHANGE` before
`legacy_sync_disabled` is set, and before the cutover date is reached.** The price
page opens only when both are true, so this is the last moment to update the till.

If a till still runs an older build when the first price change is made:

- The old applier throws `unknown request_kind` for it. That error is not marked
  as deferred, so the row stays pending and is fetched again every tick.
- The old pull then holds back every later `PURCHASE`, `RETURN_OUT` and `OPNAME` of
  that product, every tick, because it treats the unapplied request as an earlier
  request that failed.
- The fetch takes the oldest 200 pending rows (`LIMIT 200`, oldest first), so 200 stuck
  rows would crowd every newer request out of the batch: the whole queue starves, not
  only that product.
- Prices on the till stay at the old value, while the website shows the new one.

Fix: update the till to a build with `PRICE_CHANGE`; the pending requests then apply
in order and nothing is lost.

What this build does with a request kind it does not know (a newer dashboard than
the till): it leaves the row pending, logs one warning per kind per start ("request_kind
X is not known to this build ... Update this till to apply it"), holds nothing back,
and fetches the kinds it can apply first, so unknown rows cannot fill the batch.

Other rules of the price request:

- A price the till can never apply (a manual price code, a price level it does not
  sell, a missing, fractional, oversized or malformed number, a payload that is not
  a JSON object) is rejected with a reason and marked failed. The website then puts
  its own price back to the price the till holds, whatever order the refusals arrive in:
  after every mark the website price is the new price of the newest change of the product
  that is not refused (one still waiting counts as not refused), else the price before the
  first change of its chain. This is computed from the changes' current state, not from what an earlier
  refusal recorded. It holds for a chain of changes: a change made while an older one still
  waited belongs to that one's chain, a change made when every older one was already refused
  or applied starts a new chain on the price it was made on. So a price another writer set
  between two website changes (a price pushed up from the till, a manual SQL correction) is
  the price put back, not an older one, and a refusal never walks back through changes that
  were decided before the refused one was made. Nothing moves while a newer change still
  waits for the till, or when the website price is not the one the chain says it should be
  (another writer changed it). While a change waits the website refuses any other write to the
  price, so such a write can only be forced by hand; one that happens to equal the price the
  chain says at the moment of a refusal cannot be told apart from the chain's own price and is
  moved. A refused change is never marked applied afterwards (the mark skips a failed row).
- A change that finds a newer change already applied (`applied_outcome` =
  `superseded`) or the same price already in place (`same_price`) writes nothing and
  is marked applied with that outcome, which the website shows in its history.
- **Restoring a till from a snapshot** starts with an empty `applied_requests` and
  an empty `price_history`, and the requests the website already marked applied are
  never fetched again. A snapshot built before such a change would leave the old price
  for good, so the restore leaves a marker in config (`price_catchup_pending` = the
  restore time) and the first pulls run a catch-up. An ordinary start has no marker and
  asks the website nothing. The catch-up has no age bound (it runs once per restore and
  reads only the price-change rows of the request queue, so the number of products does
  not matter).
  For each product whose newest applied change asks for exactly the price the website
  holds now (a change the website has moved on from, or put back after a refusal, is
  never replayed), the till writes that price, with a `price_history` row, and records
  the change in `applied_requests` so the newer-only rule holds afterwards. It writes
  nothing when the till already holds the price, and **never overwrites a price edited
  on this till after the restore**. An edit is a product row written by a person after
  the restore: `products.changed_at` is a local time (no offset) at or after the restore
  time and `changed_by` is not 0, the pull's own user (text that cannot be read counts as
  an edit too). A row that came from the snapshot carries the website's clock with an
  offset (`...Z`) and is never an edit, whatever this till's clock says. The log says
  "left as it is" for an edit. The row is read again inside the transaction that writes
  the price, so an edit that lands in between wins.
  A product that could not be done on a tick (database busy, product not here yet, or a
  newer change of it still waiting on the website: if that one is refused the price goes
  back to the applied one) is retried on later ticks, at most 10; after that the marker
  is cleared and the log lists the products given up on, so check those prices against
  the website. A failed read of the website is retried on the next tick and does not
  block the normal pull.
  **Order: restore, then start CloudSync.** The restore only writes
  `data\kasir.db.cloud-staging` (the POS first-run screen); the POS copies it to
  `kasir.db` when it starts on a fresh install. The CloudSync worker is a separate process
  that opens an existing `kasir.db` once and keeps that one connection, and it remembers
  per process that the catch-up is done. So it is never in the middle of a restore, but
  a worker that was already running keeps working on the database it opened: start (or
  restart) CloudSync after the restored till has run once, and it runs the catch-up on
  its first tick. (Not tried on Windows: what happens when the file is replaced under a
  running worker.)
  Known limits:
  - A product a person edited for another reason after the restore (a name, a cost) also
    counts as edited and keeps its snapshot price. The same goes for a product whose cost
    the pull updated (a PURCHASE writes `changed_at` but leaves `changed_by` as it was) when
    that `changed_by` is not 0. The pull only gets to that product before the catch-up if
    the catch-up could not do it on the first tick (busy, not here yet), because the first
    tick runs the catch-up before the pull writes anything.
  - A product a person edited on the till and that the pull then changed (a status or
    pack change, which write `changed_by` 0) looks unedited; its price is then replaced.
  - A change refused after the snapshot was built, with no applied change behind it, is
    not brought to the till (the next price change from the website fixes it).
  - The catch-up giving up, and a price left as it is because it was edited, are visible
    only in the till's log. The website still shows "Sudah di kasir" for that change. Check
    the log of the CloudSync service after a restore (`left as it is`, `gave up`).
- The till's own price screen still writes prices after the cutover, and the website
  does not see those changes in its history. Closing that is the offline-fallback
  step.

#### Cutover-day checklist for prices

Do these in order; each one closes a way for a price on the website and the price on
the till to end up apart.

1. **Update every till** to a build that knows `PRICE_CHANGE` (see the release gate
   above) before the cutover date and before the old sync is switched off.
2. **Check the nightly script copy on the master laptop (Laptop1).** The script that
   actually runs there is `C:\sync\dbf_to_supabase.py`, not the copy in the repository.
   It must contain the `legacy_sync_disabled` check:
   `findstr /C:"legacy_sync_disabled" C:\sync\dbf_to_supabase.py` prints the line
   inside `cutover_disabled()`, and `findstr /C:"cutover_disabled" C:\sync\dbf_to_supabase.py`
   prints its definition and its call in `run_sync`. A copy without it keeps overwriting
   website prices every night, whatever the switch says.
3. **Switch the old sync off** (website, Sync DBF page, card "Kontrol cutover", button
   "Matikan sync legacy"), then **wait at least 10 minutes before changing any price.**
   The check runs only when a run starts: a run already in progress keeps writing its
   prices for up to about 9 minutes (the longest observed on Win7). Before the first
   price change also check `legacy_sync_run_log` has no run still in status `running`.
4. **Change prices only on the website** ("ubah harga hanya lewat website"). The till's
   own price screen (and the product form) is still a second writer: a price set there
   is not in the website's history and is overwritten by the next website change of that
   product. Tell the people at the till not to use it.
5. **Do not switch the old sync back on** ("Aktifkan kembali sync legacy") unless the
   FoxPro till is in use again: the nightly run overwrites the prices set on the website
   with FoxPro's. The button's confirmation says so.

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
