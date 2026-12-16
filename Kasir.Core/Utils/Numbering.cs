using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Kasir.Data.Repositories;

namespace Kasir.Utils
{
    public static class Numbering
    {
        // Sale receipt numbers: KLR-{register}-{YYMM}-{SEQ:04d} (counters.format). SEQ is the
        // register's running counter (it does not restart each month); up to 9 digits so it
        // always fits the int counter.
        public const string ReceiptPrefix = "KLR";

        public static string GetNextNumber(string prefix, string registerId, SqliteConnection db)
        {
            var repo = new CounterRepository(db);
            return repo.GetNext(prefix, registerId);
        }

        // config register_id is "01".."99" (max 3 digits tolerated). Digits only: the id is
        // interpolated into a regex / GLOB pattern.
        public static bool IsRegisterNumber(string registerId)
        {
            if (string.IsNullOrEmpty(registerId) || registerId.Length > 3) return false;
            foreach (char c in registerId)
                if (c < '0' || c > '9') return false;
            return true;
        }

        // Anchored pattern for one register's receipt numbers. Plain ERE: valid as a .NET
        // regex and as a Postgres `~` pattern, so the local scan and the cloud scan agree.
        // registerId must be digits only (config register_id is "01".."99").
        public static string ReceiptRegexPattern(string registerId)
        {
            return "^" + ReceiptPrefix + "-" + registerId + "-[0-9]{4}-[0-9]{1,9}$";
        }

        // True for a receipt number of ANY register (KLR-{register}-{YYMM}-{SEQ}), i.e. a sale
        // a till wrote. False for legacy numbers (GHIST-..., FoxPro numbers) and other shapes.
        public static bool IsReceiptNumber(string journalNo)
        {
            return !string.IsNullOrEmpty(journalNo)
                && Regex.IsMatch(journalNo, "^" + ReceiptPrefix + "-[0-9]{1,3}-[0-9]{4}-[0-9]{1,9}$");
        }

        // Same shape for any per-register document (OPN, BPB, MSK, TRM, BMC, ...):
        // PRE-{register}-{YYMM}-{SEQ}. Receipt numbers are the PRE = KLR case.
        public static string DocumentRegexPattern(string registerId)
        {
            return "^[A-Z]{3}-" + registerId + "-[0-9]{4}-[0-9]{1,9}$";
        }

        // Splits one of this register's document numbers into its prefix and SEQ. False for
        // another register, a legacy number (GHIST-..., FoxPro numbers) or any other shape.
        public static bool TryParseDocumentNumber(string journalNo, string registerId, out string prefix, out int sequence)
        {
            prefix = null;
            sequence = 0;
            if (string.IsNullOrEmpty(journalNo) || string.IsNullOrEmpty(registerId)) return false;
            if (!Regex.IsMatch(journalNo, DocumentRegexPattern(Regex.Escape(registerId)))) return false;
            if (!int.TryParse(journalNo.Substring(journalNo.LastIndexOf('-') + 1), NumberStyles.None,
                    CultureInfo.InvariantCulture, out sequence)) return false;
            prefix = journalNo.Substring(0, 3);
            return true;
        }

        // Reads SEQ out of one of this register's receipt numbers. False for any other
        // register, prefix or shape (e.g. legacy GHIST-SALE-... numbers).
        public static bool TryParseReceiptSequence(string journalNo, string registerId, out int sequence)
        {
            sequence = 0;
            if (string.IsNullOrEmpty(journalNo) || string.IsNullOrEmpty(registerId)) return false;
            if (!Regex.IsMatch(journalNo, ReceiptRegexPattern(Regex.Escape(registerId)))) return false;
            string seq = journalNo.Substring(journalNo.LastIndexOf('-') + 1);
            return int.TryParse(seq, NumberStyles.None, CultureInfo.InvariantCulture, out sequence);
        }
    }
}
