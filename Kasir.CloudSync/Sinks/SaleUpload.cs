using System;
using System.Collections.Generic;
using System.Linq;
using Kasir.CloudSync.Generation;

namespace Kasir.CloudSync.Sinks
{
    // One sale to upload: its sales row and its sale_items rows, in the order they were
    // sold. Lines carry the CLOUD scale already (quantity x100, SaleLineQuantity) and no
    // id: the website assigns line ids from its own sequence (dashboard 0093).
    public sealed class SaleUpload
    {
        public string JournalNo { get; set; }
        public IDictionary<string, object> Header { get; set; }
        public IReadOnlyList<IDictionary<string, object>> Lines { get; set; }
    }

    public enum SaleUploadOutcome
    {
        // The header (and, when the cloud had none, the lines) are in the cloud; the transaction
        // committed. The sale may also have been in the cloud already, identical.
        Written,
        // The cloud holds something different under this journal_no (see SaleRefusal); nothing
        // was written and the transaction was rolled back.
        Refused,
        // The cloud rejected the data itself (a constraint, e.g. a product the cloud does
        // not know yet); the transaction was rolled back, nothing was written.
        Rejected
    }

    // Why a sale was Refused.
    public enum SaleRefusal
    {
        None,
        // A different sale (other doc_date or total_value) is under this journal_no.
        Header,
        // The header is the same sale, but the cloud already holds lines for this journal_no that
        // differ from the till's (product, quantity or value, in order). Lines are insert-once:
        // they are never replaced or deleted.
        Lines
    }

    public sealed class SaleUploadResult
    {
        public string JournalNo { get; set; }
        public SaleUploadOutcome Outcome { get; set; }
        public SaleRefusal Refusal { get; set; }
        // True when the cloud had no lines for the sale and the till's lines were inserted.
        public bool LinesInserted { get; set; }
        // The cloud's reason for a Rejected sale.
        public string Error { get; set; }
    }

    // The cloud database refused the upload for lack of a privilege (SQLSTATE 42501). It is
    // not about one sale: every upload fails until the grant is fixed, so it is its own type
    // and carries a message that says what to do.
    public sealed class CloudPermissionException : Exception
    {
        public CloudPermissionException(string message, Exception inner) : base(message, inner)
        {
        }
    }

    // The shape of an upload: which columns make a header "the same sale" and which make
    // a cloud line "the same line" (compared in order, row by row).
    public static class SaleUploadShape
    {
        // sale_items without its id column: a plain INSERT, the cloud default gives the id.
        public static readonly TableMapping Lines = new TableMapping(
            "sale_items",
            TableMappings.SaleItems.Columns.Where(c => c.Name != "id").ToList());

        // A cloud line equals a local line when all three match; anything else about the
        // line (cogs, unit_price, ...) is written only when the lines are first inserted.
        public static readonly IReadOnlyList<string> LineCompareColumns =
            new[] { "product_code", "quantity", "value" };
    }
}
