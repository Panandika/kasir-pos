using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using Kasir.CloudSync.Generation;

namespace Kasir.CloudSync.Sinks
{
    // Single sink that handles UPSERT for any TableMapping. Replaces the per-table
    // PostgresSink classes that would otherwise multiply across 17 tables. Gives
    // up some compile-time type safety vs hand-written sinks but pairs with the
    // schema-drift CI check (US-B3) to catch drift before runtime.
    public class GenericSink : IMirrorSink
    {
        private readonly string _connectionString;

        public GenericSink(string connectionString)
        {
            _connectionString = connectionString;
        }

        public async Task<int> UpsertAsync(
            TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows,
            CancellationToken ct)
        {
            if (rows == null || rows.Count == 0) return 0;

            // One statement may not touch the same key twice (Postgres 21000);
            // collapse to the newest row per primary key whoever the caller is.
            rows = RowDedup.ByPrimaryKey(mapping, rows);

            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = UpsertSqlBuilder.Build(mapping, rows.Count);
            BindParameters(cmd, mapping, rows);

            return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyCollection<long>> UpsertMatchingAsync(
            TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows,
            IReadOnlyList<string> identityColumns,
            string returningColumn,
            CancellationToken ct)
        {
            var written = new List<long>();
            if (rows == null || rows.Count == 0) return written;

            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = UpsertSqlBuilder.Build(mapping, rows.Count, identityColumns, returningColumn);
            BindParameters(cmd, mapping, rows);

            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
                written.Add(Convert.ToInt64(reader.GetValue(0)));
            return written;
        }

        public async Task<IReadOnlyCollection<string>> UpsertGuardedAsync(
            TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows,
            IReadOnlyList<string> identityColumns,
            CancellationToken ct)
        {
            if (rows == null || rows.Count == 0) return new List<string>();

            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);
            return await UpsertGuardedCoreAsync(conn, null, mapping, rows, identityColumns, ct).ConfigureAwait(false);
        }

        // One INSERT ... ON CONFLICT DO UPDATE ... WHERE <same record> RETURNING key:
        // the comparison runs against the conflicting row under its lock, so it cannot
        // race another writer. A key missing from RETURNING was refused. With a transaction
        // the statement joins it (the sale upload: header and lines commit together).
        private static async Task<IReadOnlyCollection<string>> UpsertGuardedCoreAsync(
            NpgsqlConnection conn,
            NpgsqlTransaction tx,
            TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows,
            IReadOnlyList<string> identityColumns,
            CancellationToken ct)
        {
            var refused = new List<string>();
            if (rows == null || rows.Count == 0) return refused;
            if (mapping.PrimaryKeyColumns.Count != 1)
                throw new ArgumentException("UpsertGuardedAsync needs a single-column primary key: " + mapping.TableName, nameof(mapping));
            if (identityColumns == null || identityColumns.Count == 0)
                throw new ArgumentException("identityColumns required", nameof(identityColumns));

            rows = RowDedup.ByPrimaryKey(mapping, rows);
            string keyColumn = mapping.PrimaryKeyColumns[0];

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = UpsertSqlBuilder.Build(mapping, rows.Count, identityColumns, keyColumn);
            BindParameters(cmd, mapping, rows);

            var written = new HashSet<string>(StringComparer.Ordinal);
            await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    written.Add(Convert.ToString(reader.GetValue(0)));
            }
            foreach (var row in rows)
            {
                string key = Convert.ToString(row[keyColumn]);
                if (!written.Contains(key)) refused.Add(key);
            }
            return refused;
        }

        public async Task UploadSalesAsync(
            TableMapping headerMapping,
            TableMapping lineMapping,
            IReadOnlyList<SaleUpload> sales,
            IReadOnlyList<string> identityColumns,
            Action<SaleUploadResult> onResult,
            CancellationToken ct)
        {
            if (sales == null || sales.Count == 0) return;
            if (onResult == null) throw new ArgumentNullException(nameof(onResult));

            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            foreach (var sale in sales)
            {
                ct.ThrowIfCancellationRequested();
                var result = await UploadOneSaleAsync(conn, headerMapping, lineMapping, sale, identityColumns, ct)
                    .ConfigureAwait(false);
                // Reported before the next sale starts: the caller marks it sent only now.
                onResult(result);
            }
        }

        private static async Task<SaleUploadResult> UploadOneSaleAsync(
            NpgsqlConnection conn,
            TableMapping headerMapping,
            TableMapping lineMapping,
            SaleUpload sale,
            IReadOnlyList<string> identityColumns,
            CancellationToken ct)
        {
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
            try
            {
                var refused = await UpsertGuardedCoreAsync(conn, tx, headerMapping,
                    new[] { sale.Header }, identityColumns, ct).ConfigureAwait(false);
                if (refused.Count > 0)
                {
                    // Nothing was written (the guard's WHERE failed); the sale stays unsent.
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return new SaleUploadResult
                    {
                        JournalNo = sale.JournalNo, Outcome = SaleUploadOutcome.Refused, Refusal = SaleRefusal.Header
                    };
                }

                var lines = await SyncLinesAsync(conn, tx, lineMapping, sale, ct).ConfigureAwait(false);
                if (lines == LinesOutcome.Conflict)
                {
                    // The cloud holds other lines for this sale: nothing is deleted or replaced, and
                    // the header written above is rolled back with them. The sale stays unsent.
                    await tx.RollbackAsync(ct).ConfigureAwait(false);
                    return new SaleUploadResult
                    {
                        JournalNo = sale.JournalNo, Outcome = SaleUploadOutcome.Refused, Refusal = SaleRefusal.Lines
                    };
                }
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new SaleUploadResult
                {
                    JournalNo = sale.JournalNo, Outcome = SaleUploadOutcome.Written,
                    LinesInserted = lines == LinesOutcome.Inserted
                };
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege)
            {
                try { await tx.RollbackAsync(ct).ConfigureAwait(false); }
                catch (Exception) { /* the connection is broken; the next call will say so */ }
                throw new CloudPermissionException(
                    "The cloud database refused the sale upload: " + ex.MessageText + " (SQLSTATE 42501, sale " + sale.JournalNo
                    + "). The database role this till connects as lacks a privilege: it needs INSERT and UPDATE on public.sales, "
                    + "INSERT and SELECT on public.sale_items and USAGE on public.sale_items_id_seq. Grant what the message names; "
                    + "the unsent sales are retried by themselves.", ex);
            }
            catch (PostgresException ex) when (IsDataRejection(ex))
            {
                // A constraint or data error is about THIS sale (e.g. a product the cloud does
                // not know): roll it back whole and carry on with the next one.
                try { await tx.RollbackAsync(ct).ConfigureAwait(false); }
                catch (Exception) { /* the connection is broken; the next sale's call will say so */ }
                return new SaleUploadResult
                {
                    JournalNo = sale.JournalNo,
                    Outcome = SaleUploadOutcome.Rejected,
                    Error = ex.SqlState + ": " + ex.MessageText
                        + (string.IsNullOrEmpty(ex.ConstraintName) ? "" : " (" + ex.ConstraintName + ")")
                };
            }
        }

        // SQLSTATE class 22 = data exception, 23 = integrity constraint violation. Anything
        // else (connection loss, a missing table or column, a timeout) is not about one sale.
        private static bool IsDataRejection(PostgresException ex) =>
            ex.SqlState != null && (ex.SqlState.StartsWith("22", StringComparison.Ordinal)
                                    || ex.SqlState.StartsWith("23", StringComparison.Ordinal));

        private enum LinesOutcome
        {
            // Nothing to do: the sale has no lines locally, or the cloud already holds the same ones.
            Unchanged,
            // The cloud had no lines for the journal_no: the till's lines were inserted.
            Inserted,
            // The cloud holds lines that differ from the till's.
            Conflict
        }

        // Lines are insert-once. The cloud lines of the journal_no are read in order:
        //   none                       -> insert the local lines in order (the cloud sequence gives
        //                                 the ids, ascending in VALUES order);
        //   the same as the local ones -> nothing (a re-send after a crash, a void);
        //   anything else              -> Conflict: the caller rolls the sale back. Cloud lines are
        //                                 never deleted or replaced: a till's lines do not change after
        //                                 the sale, so a difference means another sale, another scale
        //                                 or a hand edit, and the cloud's lines may be the right ones.
        // "Same" compares product_code, quantity and value (SaleUploadShape.LineCompareColumns).
        private static async Task<LinesOutcome> SyncLinesAsync(
            NpgsqlConnection conn,
            NpgsqlTransaction tx,
            TableMapping lineMapping,
            SaleUpload sale,
            CancellationToken ct)
        {
            if (sale.Lines == null || sale.Lines.Count == 0) return LinesOutcome.Unchanged;

            var cloud = new List<object[]>();
            await using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText =
                    "SELECT " + string.Join(", ", SaleUploadShape.LineCompareColumns)
                    + " FROM " + lineMapping.TableName + " WHERE journal_no = @journal_no ORDER BY id";
                read.Parameters.Add(new NpgsqlParameter("@journal_no", NpgsqlDbType.Text) { Value = sale.JournalNo });
                await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var values = new object[SaleUploadShape.LineCompareColumns.Count];
                    reader.GetValues(values);
                    cloud.Add(values);
                }
            }

            if (cloud.Count > 0)
                return cloud.Count == sale.Lines.Count && SameLines(cloud, sale.Lines)
                    ? LinesOutcome.Unchanged
                    : LinesOutcome.Conflict;

            await using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = UpsertSqlBuilder.Build(lineMapping, sale.Lines.Count);
            BindParameters(ins, lineMapping, sale.Lines);
            await ins.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return LinesOutcome.Inserted;
        }

        private static bool SameLines(List<object[]> cloud, IReadOnlyList<IDictionary<string, object>> local)
        {
            for (int i = 0; i < cloud.Count; i++)
            {
                for (int c = 0; c < SaleUploadShape.LineCompareColumns.Count; c++)
                {
                    object localValue = local[i][SaleUploadShape.LineCompareColumns[c]];
                    object cloudValue = cloud[i][c];
                    if (cloudValue is DBNull) cloudValue = null;
                    if (cloudValue is long || localValue is long)
                    {
                        if (cloudValue == null || localValue == null) return false;
                        if (Convert.ToInt64(cloudValue) != Convert.ToInt64(localValue)) return false;
                    }
                    else if (!string.Equals(cloudValue as string, localValue as string, StringComparison.Ordinal))
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        internal static void BindParameters(
            NpgsqlCommand cmd,
            TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows)
        {
            int rowIndex = 0;
            foreach (var row in rows)
            {
                foreach (var col in mapping.Columns)
                {
                    var p = cmd.CreateParameter();
                    p.ParameterName = $"@{col.Name}_{rowIndex}";
                    p.NpgsqlDbType = ToNpgsqlType(col.Kind);

                    object value = row.TryGetValue(col.Name, out var v) ? v : null;
                    p.Value = value ?? (object)DBNull.Value;
                    cmd.Parameters.Add(p);
                }
                rowIndex++;
            }
        }

        private static NpgsqlDbType ToNpgsqlType(ColumnKind kind)
        {
            switch (kind)
            {
                case ColumnKind.Text:        return NpgsqlDbType.Text;
                case ColumnKind.BigintMoney: return NpgsqlDbType.Bigint;
                case ColumnKind.BigintQty:   return NpgsqlDbType.Bigint;
                case ColumnKind.Int:         return NpgsqlDbType.Integer;
                case ColumnKind.TimestampTz: return NpgsqlDbType.TimestampTz;
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }
    }
}
