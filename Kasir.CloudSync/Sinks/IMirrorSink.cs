using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Kasir.CloudSync.Generation;

namespace Kasir.CloudSync.Sinks
{
    // The cloud-mirror write surface used by OutboxRouter and WatermarkPusher.
    // GenericSink is the Npgsql implementation; tests substitute an in-memory one.
    public interface IMirrorSink
    {
        // Plain UPSERT on the mapping's primary key. Returns rows affected.
        Task<int> UpsertAsync(
            TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows,
            CancellationToken ct);

        // UPSERT that only overwrites an existing row when every identityColumns value
        // matches (same logical row). Returns the values of returningColumn for the rows
        // actually inserted or updated; a row missing from the result was refused
        // because a different row already holds its key.
        Task<IReadOnlyCollection<long>> UpsertMatchingAsync(
            TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows,
            IReadOnlyList<string> identityColumns,
            string returningColumn,
            CancellationToken ct);

        // Upload guard for tables keyed by a business number (sales, journal_no). UPSERT
        // on the single-column primary key, except that an existing cloud row is only
        // overwritten when it is the SAME record: every identityColumns value matches
        // (null-safe). Lookup and write are one statement, hence one Postgres transaction:
        // there is no window between "check the cloud row" and "write it". Returns the
        // primary-key values that were NOT written because the cloud already holds a
        // different record under that key; nothing is written for those keys.
        Task<IReadOnlyCollection<string>> UpsertGuardedAsync(
            TableMapping mapping,
            IReadOnlyCollection<IDictionary<string, object>> rows,
            IReadOnlyList<string> identityColumns,
            CancellationToken ct);

        // Uploads whole sales, ONE transaction per sale (all on one connection):
        //   1. the guarded header upsert (as UpsertGuardedAsync); if the cloud refuses it
        //      (a different sale holds that journal_no) nothing else happens for the sale;
        //   2. the sale's lines are insert-once: the cloud lines for the journal_no are read in id
        //      order. None = insert sale.Lines in order (the cloud assigns the ids). The same lines
        //      (SaleUploadShape.LineCompareColumns, in order) = no write at all. Different lines =
        //      the whole sale, header included, is rolled back and reported Refused (SaleRefusal.Lines);
        //      cloud lines are never deleted, replaced or updated.
        //      A sale with no lines leaves the cloud lines alone.
        // onResult is called right AFTER each sale's transaction ended (committed, refused
        // or rolled back), so the caller can record the outcome before the next sale starts;
        // that is the only moment a local "sent" mark is safe. A constraint or data error on
        // one sale rolls that sale back and is reported as Rejected; any other failure
        // (a lost connection) throws, and the sales that already have a result stay done.
        Task UploadSalesAsync(
            TableMapping headerMapping,
            TableMapping lineMapping,
            IReadOnlyList<SaleUpload> sales,
            IReadOnlyList<string> identityColumns,
            Action<SaleUploadResult> onResult,
            CancellationToken ct);
    }
}
