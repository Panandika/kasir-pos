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
            var refused = new List<string>();
            if (rows == null || rows.Count == 0) return refused;
            if (mapping.PrimaryKeyColumns.Count != 1)
                throw new ArgumentException("UpsertGuardedAsync needs a single-column primary key: " + mapping.TableName, nameof(mapping));
            if (identityColumns == null || identityColumns.Count == 0)
                throw new ArgumentException("identityColumns required", nameof(identityColumns));

            rows = RowDedup.ByPrimaryKey(mapping, rows);
            string keyColumn = mapping.PrimaryKeyColumns[0];

            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            // One INSERT ... ON CONFLICT DO UPDATE ... WHERE <same record> RETURNING key:
            // the comparison runs against the conflicting row under its lock, so it cannot
            // race another writer. A key missing from RETURNING was refused.
            await using var cmd = conn.CreateCommand();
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
