using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using Kasir.Models;

namespace Kasir.Data.Repositories
{
    public class SyncQueueRepository
    {
        // last_error prefix of a sales row the cloud upload guard refused: the cloud already
        // holds a DIFFERENT sale under that journal_no, so nothing was written for the key.
        public const string JournalConflictMarker = "journal_conflict";

        private readonly SqliteConnection _db;

        public SyncQueueRepository(SqliteConnection db)
        {
            _db = db;
        }

        // Includes 'failed' rows that are still under the retry cap so a transient
        // transport error (SMB share briefly unreachable) is retried on the next push
        // instead of permanently stranding the events (F05/F14). Once retry_count reaches
        // SyncConfig.MaxRetries the poison row drops out here (parked as failed with a
        // maxed retry_count + last_error) so it no longer consumes batch slots.
        public List<SyncQueueEntry> GetPending(string registerId, int limit)
        {
            return SqlHelper.Query(_db,
                @"SELECT * FROM sync_queue
                  WHERE register_id = @reg
                    AND (status = 'pending'
                         OR (status = 'failed' AND retry_count < @maxRetries))
                  ORDER BY id ASC LIMIT @limit",
                MapEntry,
                SqlHelper.Param("@reg", registerId),
                SqlHelper.Param("@maxRetries", Kasir.Sync.SyncConfig.MaxRetries),
                SqlHelper.Param("@limit", limit));
        }

        public List<SyncQueueEntry> GetAfter(long afterId, int limit)
        {
            return SqlHelper.Query(_db,
                @"SELECT * FROM sync_queue
                  WHERE id > @afterId AND status = 'pending'
                  ORDER BY id ASC LIMIT @limit",
                MapEntry,
                SqlHelper.Param("@afterId", afterId),
                SqlHelper.Param("@limit", limit));
        }

        // Phase 6 cloud-sync reader: LAN must already be synced (status='synced')
        // AND cloud must not yet be synced (cloud_synced=0). Preserves the plan's
        // "LAN sync is authoritative" principle — the cloud worker never sees a
        // row before its LAN peers have.
        public List<SyncQueueEntry> GetPendingCloud(int limit)
        {
            return QueryPendingCloud(limit, null, true);
        }

        // Same as GetPendingCloud, limited to the given tables (CloudSync push scope,
        // WP-02 / OB-8). Filtering in SQL keeps an out-of-scope backlog (e.g. products)
        // from starving the in-scope rows behind it.
        public List<SyncQueueEntry> GetPendingCloud(int limit, IReadOnlyCollection<string> tables)
        {
            return QueryPendingCloud(limit, tables, true);
        }

        // includeConflicts = false leaves out the rows the upload guard refused (last_error
        // starts with JournalConflictMarker): the worker retries those on their own slow
        // schedule instead of every tick. Either way refused rows sort after all others, so
        // a pile of them at the head of the queue cannot starve the sales queued behind.
        public List<SyncQueueEntry> GetPendingCloud(int limit, IReadOnlyCollection<string> tables, bool includeConflicts)
        {
            return QueryPendingCloud(limit, tables, includeConflicts);
        }

        private List<SyncQueueEntry> QueryPendingCloud(int limit, IReadOnlyCollection<string> tables, bool includeConflicts)
        {
            if (tables != null && tables.Count == 0) return new List<SyncQueueEntry>();

            var parameters = new List<SqliteParameter>
            {
                SqlHelper.Param("@limit", limit),
                SqlHelper.Param("@conflict", JournalConflictMarker + "%")
            };
            string tableFilter = TableFilter(tables, parameters);
            string conflictFilter = includeConflicts ? "" : " AND (last_error IS NULL OR last_error NOT LIKE @conflict)";
            return SqlHelper.Query(_db,
                @"SELECT * FROM sync_queue
                  WHERE cloud_synced = 0 AND status = 'synced'" + tableFilter + conflictFilter + @"
                  ORDER BY CASE WHEN last_error LIKE @conflict THEN 1 ELSE 0 END, id ASC LIMIT @limit",
                MapEntry,
                parameters.ToArray());
        }

        // One page of the rows the upload guard refused (last_error starts with
        // JournalConflictMarker): queue ids above afterId, oldest first. The worker asks the
        // cloud about them again on its own slow schedule, one page per retry, moving afterId
        // to the last id it got and back to 0 after a short page, so with more refused rows
        // than one batch every one of them is still asked again in turn.
        public List<SyncQueueEntry> GetRefusedCloud(int limit, IReadOnlyCollection<string> tables, long afterId)
        {
            if (tables != null && tables.Count == 0) return new List<SyncQueueEntry>();

            var parameters = new List<SqliteParameter>
            {
                SqlHelper.Param("@limit", limit),
                SqlHelper.Param("@after", afterId),
                SqlHelper.Param("@conflict", JournalConflictMarker + "%")
            };
            string tableFilter = TableFilter(tables, parameters);
            return SqlHelper.Query(_db,
                @"SELECT * FROM sync_queue
                  WHERE cloud_synced = 0 AND status = 'synced' AND last_error LIKE @conflict AND id > @after" + tableFilter + @"
                  ORDER BY id ASC LIMIT @limit",
                MapEntry,
                parameters.ToArray());
        }

        // " AND table_name IN (@t0, @t1 ...)" (parameters added), or "" for no table filter.
        private static string TableFilter(IReadOnlyCollection<string> tables, List<SqliteParameter> parameters)
        {
            if (tables == null) return "";
            var names = new List<string>();
            int i = 0;
            foreach (var t in tables)
            {
                string n = "@t" + i++;
                names.Add(n);
                parameters.Add(SqlHelper.Param(n, t));
            }
            return " AND table_name IN (" + string.Join(", ", names) + ")";
        }

        public void MarkSynced(int id)
        {
            SqlHelper.ExecuteNonQuery(_db,
                @"UPDATE sync_queue SET status = 'synced',
                  synced_at = datetime('now','localtime')
                  WHERE id = @id",
                SqlHelper.Param("@id", id));
        }

        // Marks the row failed and increments retry_count. Rows stay retryable via
        // GetPending until retry_count reaches SyncConfig.MaxRetries, after which they are
        // parked as failed-with-maxed-retry (poison rows) and surfaced by retry_count +
        // last_error. Kept within the existing status CHECK ('pending','synced','failed')
        // so no live-DB schema migration is required.
        public void MarkFailed(int id, string error)
        {
            SqlHelper.ExecuteNonQuery(_db,
                @"UPDATE sync_queue SET status = 'failed',
                  retry_count = retry_count + 1,
                  last_error = @error
                  WHERE id = @id",
                SqlHelper.Param("@id", id),
                SqlHelper.Param("@error", error));
        }

        // Poison rows: failed and past the retry cap — surfaced for manual attention.
        public List<SyncQueueEntry> GetDead(string registerId)
        {
            return SqlHelper.Query(_db,
                @"SELECT * FROM sync_queue
                  WHERE register_id = @reg AND status = 'failed' AND retry_count >= @maxRetries
                  ORDER BY id ASC",
                MapEntry,
                SqlHelper.Param("@reg", registerId),
                SqlHelper.Param("@maxRetries", Kasir.Sync.SyncConfig.MaxRetries));
        }

        // Phase 6 cloud-sync writer: invoked only after PostgresSink confirms the row
        // landed in Supabase. Independent of MarkSynced; the two flags never conflict.
        // An upload-guard refusal note (JournalConflictMarker) is cleared: the row did reach the
        // cloud, so it is no longer a conflict. Any other last_error is left as it was.
        public void MarkCloudSynced(long id)
        {
            SqlHelper.ExecuteNonQuery(_db,
                @"UPDATE sync_queue SET cloud_synced = 1,
                  cloud_synced_at = datetime('now','localtime'),
                  last_error = CASE WHEN last_error LIKE @conflict THEN NULL ELSE last_error END
                  WHERE id = @id",
                SqlHelper.Param("@id", id),
                SqlHelper.Param("@conflict", JournalConflictMarker + "%"));
        }

        // Upload guard refusal (cloud holds a different sale under this journal_no): the row
        // stays cloud_synced = 0 and is retried; only last_error records why. status and
        // retry_count are LAN-sync state (a 'failed' status would also drop the row out of
        // the cloud drain), so they are left alone.
        public void MarkCloudConflict(long id, string reason)
        {
            SqlHelper.ExecuteNonQuery(_db,
                "UPDATE sync_queue SET last_error = @error WHERE id = @id",
                SqlHelper.Param("@id", id),
                SqlHelper.Param("@error", JournalConflictMarker + ": " + reason));
        }

        // Sales currently refused by the upload guard (distinct journal_no still unsent).
        public int CountCloudJournalConflicts()
        {
            return SqlHelper.ExecuteScalar<int>(_db,
                @"SELECT COUNT(DISTINCT record_key) FROM sync_queue
                  WHERE table_name = 'sales' AND cloud_synced = 0 AND last_error LIKE @conflict",
                SqlHelper.Param("@conflict", JournalConflictMarker + "%"));
        }

        public long GetMaxId()
        {
            return SqlHelper.ExecuteScalar<long>(_db,
                "SELECT COALESCE(MAX(id), 0) FROM sync_queue");
        }

        public int PruneSynced(long beforeId)
        {
            return SqlHelper.ExecuteNonQuery(_db,
                "DELETE FROM sync_queue WHERE status = 'synced' AND id < @id",
                SqlHelper.Param("@id", beforeId));
        }

        private static SyncQueueEntry MapEntry(SqliteDataReader reader)
        {
            return new SyncQueueEntry
            {
                Id = SqlHelper.GetInt(reader, "id"),
                RegisterId = SqlHelper.GetString(reader, "register_id"),
                TableName = SqlHelper.GetString(reader, "table_name"),
                RecordKey = SqlHelper.GetString(reader, "record_key"),
                Operation = SqlHelper.GetString(reader, "operation"),
                Payload = SqlHelper.GetString(reader, "payload"),
                CreatedAt = SqlHelper.GetString(reader, "created_at"),
                SyncedAt = SqlHelper.GetString(reader, "synced_at"),
                Status = SqlHelper.GetString(reader, "status"),
                RetryCount = SqlHelper.GetInt(reader, "retry_count"),
                LastError = SqlHelper.GetString(reader, "last_error"),
                // Cloud sync bookkeeping — SqlHelper.GetInt/GetString return 0/null when
                // the column is missing (e.g. a pre-migration register running new code),
                // so this is backward-compatible.
                CloudSynced = SqlHelper.GetInt(reader, "cloud_synced"),
                CloudSyncedAt = SqlHelper.GetString(reader, "cloud_synced_at")
            };
        }
    }
}
