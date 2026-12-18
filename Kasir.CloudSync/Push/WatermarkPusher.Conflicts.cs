using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Generation;
using Kasir.CloudSync.Pull;
using Kasir.Data.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Kasir.CloudSync.Push
{
    // A stock line or a shift the cloud refused is RESOLVED, not skipped. Only with the cloud
    // upload switched on (config cloud_upload_enabled); off, the lists are only recorded.
    //
    // A push is refused when the cloud already holds a DIFFERENT row under the same id (the
    // identity-guarded upsert, see the class header). The id is remembered in a conflict list and
    // the watermark moves on. ResolveConflictsAsync works through those lists:
    //
    //   1. Fresh identity proof. The row is sent again under its own id. If the cloud accepts it
    //      it is the same movement / shift (the cloud row went away or was never different): the
    //      id leaves the list, nothing else changes. Only a refusal NOW proves the cloud's row is a
    //      different one. A failed call proves nothing: nothing is changed and the next tick asks again.
    //   2. Re-key. A proven-different row gets a new id, written to the LOCAL row first in one SQLite
    //      transaction (new id, conflict list, re-key counter together). The normal push pass reads it
    //      later because the new id is above the watermark; that push is the guarded upsert again, so a
    //      crash after the cloud commit but before the watermark write re-sends the same row under the
    //      same new id and changes nothing.
    //        stock_movements: the next free id of this till's own range (StockMovementRepository
    //          allocation rule: above the highest local id in range, the cloud floor and the watermark);
    //          rows of the website-request range take PosRequestApplier.NextMovementId().
    //        shifts: above the highest local shift id, the cloud floor and the shift watermark.
    //
    // What is deliberately NOT re-keyed (it stays in the list, which is what is reported):
    //   - rows that are not this till's own lines: legacy / archived ledger rows (is_archived = 1,
    //     GHIST-/GSMRY- journals). They mirror the cloud's own legacy data; a different cloud row under
    //     their id is a data question, and moving them would put a second copy into the ledger;
    //   - ids outside this register's range / the unregistered band / the legacy space (another
    //     register's rows), and everything while register_id is not a number 0..99;
    //   - a shift that is still open: the screen holds its id (CloseShift) until it is closed;
    //   - anything past the caps (MaxStockRekeys / MaxShiftRekeys per till, MaxRekeysPerTick per
    //     pass): a pathological number of collisions is reported, not chased forever.
    public partial class WatermarkPusher
    {
        public const string StockRekeysKey = "cloud_push_rekeys_stock_movements";
        public const string ShiftRekeysKey = "cloud_push_rekeys_shifts";

        // Rows looked at in one pass (one call to the cloud).
        internal const int MaxRekeysPerTick = 50;
        // Re-keys over the life of this till's database. A till that needs more has a bigger
        // problem (a restore gone wrong) than ids; the rest stay in the conflict lists.
        internal const int MaxStockRekeys = 200;
        internal const int MaxShiftRekeys = 50;

        private int _reportedWaiting = -1;

        public sealed class ConflictResolution
        {
            // Asked again and accepted: the same movement / shift.
            public int Accepted { get; set; }
            // Given a new id (pushed by the next normal pass).
            public int Rekeyed { get; set; }
            // Still in a conflict list, not resolved (see the class comment); the existing count.
            public int Waiting { get; set; }
            // The cloud could not be asked; nothing was changed.
            public bool Failed { get; set; }
        }

        // Never throws for a sink failure (Failed is set, the lists are untouched); the worker
        // carries on with its other steps.
        public async Task<ConflictResolution> ResolveConflictsAsync(CancellationToken ct)
        {
            var result = new ConflictResolution();
            if (!CloudUploadEnabled) return result;
            try
            {
                await ResolveStockAsync(ConflictsKey, false, result, ct).ConfigureAwait(false);
                if (!result.Failed && DashboardMovementPushEnabled)
                    await ResolveStockAsync(DashboardConflictsKey, true, result, ct).ConfigureAwait(false);
                if (!result.Failed)
                    await ResolveShiftsAsync(result, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Failed = true;
                _logger?.LogError(ex, "Resolving refused stock lines / shifts failed; nothing was changed, asked again next tick");
            }

            if (result.Waiting != _reportedWaiting)
            {
                if (result.Waiting > 0)
                    _logger?.LogError(
                        "{Count} refused stock line(s) / shift(s) are still unresolved (was {Previous}): not this till's own lines, past the re-key cap, or an open shift; see {Stock}, {Dash}, {Shifts}",
                        result.Waiting, _reportedWaiting < 0 ? 0 : _reportedWaiting, ConflictsKey, DashboardConflictsKey, ShiftConflictsKey);
                else if (_reportedWaiting > 0)
                    _logger?.LogInformation("No refused stock line or shift is waiting any more (was {Previous})", _reportedWaiting);
                _reportedWaiting = result.Waiting;
            }
            return result;
        }

        // ---------------- stock_movements ----------------

        private sealed class StockCandidate
        {
            public long Id;
            public IDictionary<string, object> Row;
            public string Journal;
            public string Product;
        }

        private async Task ResolveStockAsync(string listKey, bool dashboardRange, ConflictResolution result, CancellationToken ct)
        {
            var ids = ReadIdSet(listKey);
            if (ids.Count == 0) return;

            string register = _config.Get("register_id") ?? PosIdRange.DefaultRegisterId;
            bool registerValid = PosIdRange.TryForRegister(register, out long lo, out long hi);
            int rekeysUsed = ReadCount(StockRekeysKey);

            var candidates = new List<StockCandidate>();
            var gone = new List<long>();
            foreach (long id in ids)
            {
                var c = LoadMovementForResolution(id, out bool posOrigin);
                if (c == null) { gone.Add(id); continue; }
                // Website-request ids come from the pull sequence, not a register range: always this
                // till's own. Otherwise only this till's own lines, and only while its register id is valid.
                bool canMove = dashboardRange
                    || (posOrigin && registerValid && (id <= PosIdRange.Base || (id > lo && id <= hi) || id > PosIdRange.UnregisteredLo));
                if (!canMove || rekeysUsed + candidates.Count >= MaxStockRekeys || candidates.Count >= MaxRekeysPerTick)
                {
                    result.Waiting++;
                    continue;
                }
                candidates.Add(c);
            }
            if (gone.Count > 0)
            {
                // The row no longer exists locally: there is nothing left to push or re-key.
                WriteIdSet(listKey, ReadIdSet(listKey).Where(i => !gone.Contains(i)));
                _logger?.LogWarning("Dropped {Count} refused stock_movements id(s) that no longer exist locally: {Ids}",
                    gone.Count, string.Join(",", gone));
            }
            if (candidates.Count == 0) return;

            // 1. Fresh identity proof: one call, the guarded upsert under the original ids.
            IReadOnlyCollection<long> accepted;
            try
            {
                accepted = await _sink.UpsertMatchingAsync(StockMovementsPushMapping,
                    candidates.Select(c => c.Row).ToList(), MovementIdentityColumns, "id", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Failed = true;
                result.Waiting += candidates.Count;
                _logger?.LogError(ex, "Asking the cloud again about {Count} refused stock_movements id(s) failed; nothing changed", candidates.Count);
                return;
            }
            var acceptedSet = new HashSet<long>(accepted);
            var same = candidates.Where(c => acceptedSet.Contains(c.Id)).ToList();
            var different = candidates.Where(c => !acceptedSet.Contains(c.Id)).ToList();

            if (same.Count > 0)
            {
                WriteIdSet(listKey, ReadIdSet(listKey).Where(i => !same.Any(c => c.Id == i)));
                result.Accepted += same.Count;
                _logger?.LogInformation("Refused stock_movements id(s) accepted on a second ask (same movement): {Ids}",
                    string.Join(",", same.Select(c => c.Id)));
            }
            if (different.Count == 0) return;

            // 2. Proven different: re-key locally, everything in one transaction.
            using var txn = (SqliteTransaction)_db.BeginTransaction(IsolationLevel.Serializable);
            try
            {
                var moved = new List<(long Old, long New, StockCandidate C)>();
                foreach (var c in different)
                {
                    long newId = dashboardRange
                        ? NextDashboardRangeId()
                        : NextOwnRangeId(lo, hi);
                    if (newId <= 0)
                    {
                        // This register's range is full: nothing to give out.
                        result.Waiting++;
                        _logger?.LogError("No free stock_movements id left in this register's range ({Lo}..{Hi}); {Id} stays refused", lo, hi, c.Id);
                        continue;
                    }
                    int changed;
                    using (var cmd = _db.CreateCommand())
                    {
                        cmd.Transaction = txn;
                        cmd.CommandText = "UPDATE stock_movements SET id = @new WHERE id = @old";
                        cmd.Parameters.AddWithValue("@new", newId);
                        cmd.Parameters.AddWithValue("@old", c.Id);
                        changed = cmd.ExecuteNonQuery();
                    }
                    if (changed != 1)
                    {
                        // Another process (the in-app uploader and a standalone worker on one
                        // database) moved or removed it first: nothing was changed here, nothing
                        // is counted, and the next pass finds the id gone.
                        _logger?.LogInformation("stock_movements id {Id} was not at that id any more (moved by another process); left alone", c.Id);
                        continue;
                    }
                    moved.Add((c.Id, newId, c));
                }
                if (moved.Count > 0)
                {
                    var remaining = ReadIdSet(listKey);
                    foreach (var m in moved) remaining.Remove(m.Old);
                    WriteIdSet(listKey, remaining);
                    _config.Set(StockRekeysKey, (rekeysUsed + moved.Count).ToString(CultureInfo.InvariantCulture));
                }
                txn.Commit();
                foreach (var m in moved)
                {
                    result.Rekeyed++;
                    _logger?.LogWarning(
                        "stock_movements id {Old} re-keyed to {New}: the cloud holds a different movement under {Old} (this one: {Journal} / {Product}); it is pushed under the new id",
                        m.Old, m.New, m.Old, m.C.Journal, m.C.Product);
                }
            }
            catch
            {
                try { txn.Rollback(); } catch { /* already unusable */ }
                throw;
            }
        }

        private StockCandidate LoadMovementForResolution(long id, out bool posOrigin)
        {
            posOrigin = false;
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT * FROM stock_movements WHERE id = @id";
            cmd.Parameters.AddWithValue("@id", id);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            var row = MapRow(StockMovementsPushMapping, reader);
            string journal = reader.GetString(reader.GetOrdinal("journal_no"));
            bool archived = !reader.IsDBNull(reader.GetOrdinal("is_archived")) && reader.GetInt64(reader.GetOrdinal("is_archived")) != 0;
            // Legacy / archived rows mirror the cloud's own data (Migration_014: "GHIST-/GSMRY-").
            posOrigin = !archived
                && !journal.StartsWith("GHIST-", StringComparison.Ordinal)
                && !journal.StartsWith("GSMRY-", StringComparison.Ordinal);
            return new StockCandidate
            {
                Id = id,
                Row = row,
                Journal = journal,
                Product = reader.GetString(reader.GetOrdinal("product_code"))
            };
        }

        // StockMovementRepository's allocation rule, plus the watermark: above the highest id
        // already in this register's range, the range start, the cloud floor and the position the
        // main push has read to, so the next pass reads the re-keyed row. 0 when the range is full.
        private long NextOwnRangeId(long lo, long hi)
        {
            long localMax = ScalarLong("SELECT COALESCE(MAX(id), 0) FROM stock_movements WHERE id > @lo AND id <= @hi",
                ("@lo", lo), ("@hi", hi));
            long floor = ParseLong(_config.Get(StockMovementRepository.PosIdFloorKey));
            long wm = ReadWatermark(StockMovementsWatermarkKey);
            long next = Math.Max(Math.Max(localMax, lo), Math.Max(InRange(floor, lo, hi), InRange(wm, lo, hi))) + 1;
            return next > hi ? 0 : next;
        }

        // The website-request range: PosRequestApplier.NextMovementId() (the stored sequence, never at
        // or below an id already in the table), raised first to the position this pass has read to.
        private long NextDashboardRangeId()
        {
            long wm = ReadWatermark(StockMovementsDashboardWatermarkKey);
            long seq = ParseLong(_config.Get(PosRequestApplier.MovementIdSeqKey));
            if (wm + 1 > seq) _config.Set(PosRequestApplier.MovementIdSeqKey, (wm + 1).ToString(CultureInfo.InvariantCulture));
            return new PosRequestApplier(_db).NextMovementId();
        }

        private static long InRange(long value, long lo, long hi) => value > lo && value <= hi ? value : 0;

        // ---------------- shifts ----------------

        private async Task ResolveShiftsAsync(ConflictResolution result, CancellationToken ct)
        {
            var ids = ReadIdSet(ShiftConflictsKey);
            if (ids.Count == 0) return;

            int rekeysUsed = ReadCount(ShiftRekeysKey);
            var mapping = TableMappings.Shifts;
            var candidates = new List<(long Id, IDictionary<string, object> Row)>();
            var gone = new List<long>();
            foreach (long id in ids)
            {
                IDictionary<string, object> row = null;
                string status = null;
                using (var cmd = _db.CreateCommand())
                {
                    cmd.CommandText = "SELECT * FROM shifts WHERE id = @id";
                    cmd.Parameters.AddWithValue("@id", id);
                    using var reader = cmd.ExecuteReader();
                    if (reader.Read())
                    {
                        row = MapRow(mapping, reader);
                        status = reader.GetString(reader.GetOrdinal("status"));
                    }
                }
                if (row == null) { gone.Add(id); continue; }
                // An open shift keeps its id: the screen closes it by that id.
                if (!string.Equals(status, "C", StringComparison.Ordinal)
                    || rekeysUsed + candidates.Count >= MaxShiftRekeys
                    || candidates.Count >= MaxRekeysPerTick)
                {
                    result.Waiting++;
                    continue;
                }
                candidates.Add((id, row));
            }
            if (gone.Count > 0)
            {
                WriteIdSet(ShiftConflictsKey, ReadIdSet(ShiftConflictsKey).Where(i => !gone.Contains(i)));
                _logger?.LogWarning("Dropped {Count} refused shift id(s) that no longer exist locally: {Ids}", gone.Count, string.Join(",", gone));
            }
            if (candidates.Count == 0) return;

            IReadOnlyCollection<long> accepted;
            try
            {
                accepted = await _sink.UpsertMatchingAsync(mapping,
                    candidates.Select(c => c.Row).ToList(), ShiftIdentityColumns, "id", ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Failed = true;
                result.Waiting += candidates.Count;
                _logger?.LogError(ex, "Asking the cloud again about {Count} refused shift(s) failed; nothing changed", candidates.Count);
                return;
            }
            var acceptedSet = new HashSet<long>(accepted);
            var same = candidates.Where(c => acceptedSet.Contains(c.Id)).Select(c => c.Id).ToList();
            var different = candidates.Where(c => !acceptedSet.Contains(c.Id)).Select(c => c.Id).ToList();

            if (same.Count > 0)
            {
                WriteIdSet(ShiftConflictsKey, ReadIdSet(ShiftConflictsKey).Where(i => !same.Contains(i)));
                result.Accepted += same.Count;
                _logger?.LogInformation("Refused shift id(s) accepted on a second ask (same shift): {Ids}", string.Join(",", same));
            }
            if (different.Count == 0) return;

            using var txn = (SqliteTransaction)_db.BeginTransaction(IsolationLevel.Serializable);
            try
            {
                var moved = new List<(long Old, long New)>();
                foreach (long oldId in different)
                {
                    long newId = Math.Max(
                        Math.Max(ScalarLong("SELECT COALESCE(MAX(id), 0) FROM shifts"),
                                 ParseLong(_config.Get(ShiftRepository.IdFloorKey))),
                        ReadWatermark(ShiftsWatermarkKey)) + 1;
                    int changed;
                    using (var cmd = _db.CreateCommand())
                    {
                        cmd.Transaction = txn;
                        cmd.CommandText = "UPDATE shifts SET id = @new WHERE id = @old";
                        cmd.Parameters.AddWithValue("@new", newId);
                        cmd.Parameters.AddWithValue("@old", oldId);
                        changed = cmd.ExecuteNonQuery();
                    }
                    if (changed != 1)
                    {
                        _logger?.LogInformation("shift id {Id} was not at that id any more (moved by another process); left alone", oldId);
                        continue;
                    }
                    moved.Add((oldId, newId));
                }
                if (moved.Count > 0)
                {
                    var remaining = ReadIdSet(ShiftConflictsKey);
                    foreach (var m in moved) remaining.Remove(m.Old);
                    WriteIdSet(ShiftConflictsKey, remaining);
                    _config.Set(ShiftRekeysKey, (rekeysUsed + moved.Count).ToString(CultureInfo.InvariantCulture));
                }
                txn.Commit();
                foreach (var m in moved)
                {
                    result.Rekeyed++;
                    _logger?.LogWarning(
                        "shift id {Old} re-keyed to {New}: the cloud holds a different shift under (register, {Old}); it is pushed under the new id",
                        m.Old, m.New, m.Old);
                }
            }
            catch
            {
                try { txn.Rollback(); } catch { /* already unusable */ }
                throw;
            }
        }

        // ---------------- helpers ----------------

        private int ReadCount(string key) => (int)Math.Min(ParseLong(_config.Get(key)), int.MaxValue);

        private static long ParseLong(string raw) =>
            long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : 0;

        private long ScalarLong(string sql, params (string Name, object Value)[] parameters)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
            var raw = cmd.ExecuteScalar();
            return raw == null || raw is DBNull ? 0 : Convert.ToInt64(raw, CultureInfo.InvariantCulture);
        }
    }
}
