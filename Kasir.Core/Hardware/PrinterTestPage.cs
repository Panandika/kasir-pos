using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Kasir.Models;
using Kasir.Services;

namespace Kasir.Hardware
{
    // What "print test" sends: a ruler line of exactly `width` characters in each of the two
    // fonts (if the printer fits fewer columns in a font, that ruler visibly wraps, so the
    // owner sees which font fits), the settings in use, then a sample receipt built by the
    // same builder as a real sale.
    public static class PrinterTestPage
    {
        // |-------+----1----+----2 ... with the first and last column marked.
        public static string Ruler(int width)
        {
            var chars = new char[width];
            for (int i = 1; i <= width; i++)
            {
                char c;
                if (i == 1 || i == width) c = '|';
                else if (i % 10 == 0) c = (char)('0' + (i / 10) % 10);
                else if (i % 5 == 0) c = '+';
                else c = '-';
                chars[i - 1] = c;
            }
            return new string(chars);
        }

        public static byte[] Build(PrinterSettings settings, string storeName, DateTime now)
        {
            int width = Math.Clamp(settings.Width, ReceiptBuilder.MinWidth, ReceiptBuilder.MaxWidth);
            var head = new List<byte[]>();
            head.Add(EscPosCommands.Init);
            head.Add(EscPosCommands.NormalFont);
            head.Add(Line(Cut("Font biasa:", width)));
            head.Add(Line(Ruler(width)));
            head.Add(EscPosCommands.SmallFont);
            head.Add(Line(Cut("Font kecil:", width)));
            head.Add(Line(Ruler(width)));
            head.Add(settings.Font == ReceiptFont.Small ? EscPosCommands.SmallFont : EscPosCommands.NormalFont);
            head.Add(Line(Cut("TES PRINTER", width)));
            head.Add(Line(Cut($"Lebar {width} kolom, font {(settings.Font == ReceiptFont.Small ? "kecil" : "biasa")}", width)));
            head.Add(Line(Cut($"Stop bit {(settings.StopBits == 1 ? 1 : 2)}, status {MethodName(settings.StatusMethod)}", width)));
            head.Add(Line(Ruler(width)));
            head.Add(EscPosCommands.LineFeed);

            var sale = new Sale
            {
                JournalNo = "KLR-00-0000-0000",
                DocDate = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Cashier = "TES",
                GrossAmount = 4750000,
                TotalValue = 4750000,
                CashAmount = 5000000,
                ChangeAmount = 250000
            };
            var items = new List<SaleItem>
            {
                new SaleItem { ProductCode = "TES001", ProductName = "CONTOH BARANG SATU", Quantity = 1, UnitPrice = 3200000, Value = 3200000 },
                new SaleItem { ProductCode = "TES002", ProductName = "CONTOH BARANG DUA", Quantity = 1, UnitPrice = 1550000, Value = 1550000 }
            };
            byte[] sample = new ReceiptBuilder().BuildSaleReceipt(sale, items, storeName, null, now, width,
                font: settings.Font);

            return head.SelectMany(b => b).Concat(sample).ToArray();
        }

        // About 150 numbered lines, each exactly the width, to see whether a receipt as long
        // as a big shopping basket reaches the paper whole: every line present, in order, none
        // missing or garbled (a printer that cannot keep up with the cable drops text). The
        // last line, SELESAI, shows the print arrived to the end.
        public static byte[] BuildLongPrint(PrinterSettings settings)
        {
            const int Lines = 150;
            int width = Math.Clamp(settings.Width, ReceiptBuilder.MinWidth, ReceiptBuilder.MaxWidth);
            var parts = new List<byte[]> { EscPosCommands.Init };
            if (settings.Font == ReceiptFont.Small) parts.Add(EscPosCommands.SmallFont);
            parts.Add(Line(Cut($"CETAK PANJANG {Lines} BARIS", width)));
            for (int n = 1; n <= Lines; n++)
            {
                string prefix = n.ToString("000", CultureInfo.InvariantCulture) + " ";
                var filler = new char[width - prefix.Length];
                for (int i = 0; i < filler.Length; i++) filler[i] = (char)('A' + (n + i) % 26);
                parts.Add(Line(prefix + new string(filler)));
            }
            parts.Add(Line(Cut("SELESAI: semua baris tercetak?", width)));
            parts.Add(EscPosCommands.Text("\n\n\n"));
            parts.Add(EscPosCommands.PartialCut);
            return parts.SelectMany(b => b).ToArray();
        }

        public static string MethodName(PrinterStatusMethod method)
        {
            switch (method)
            {
                case PrinterStatusMethod.DleEot: return "metode 1";
                case PrinterStatusMethod.Dsr: return "metode 2";
                default: return "tidak ada";
            }
        }

        private static byte[] Line(string text) => EscPosCommands.Text(text + "\n");

        private static string Cut(string text, int width) => text.Length > width ? text.Substring(0, width) : text;
    }

    // The test screen's "test status" answer, in plain Indonesian: what each method found.
    public static class StatusProbeText
    {
        public static IReadOnlyList<string> Describe(StatusProbeResult result)
        {
            if (result == null)
                return new[] { "Printer ini bukan printer serial (COM): status tidak bisa dibaca. Hasil cetak hanya bisa \"terkirim\"." };

            if (result.PortProblem != null)
                return new[]
                {
                    "Port printer tidak bisa dipakai: " + PrintOutcome.FailureReason(result.PortProblem.Failure) + ".",
                    result.PortProblem.Detail ?? ""
                };

            var lines = new List<string>
            {
                "Metode 1 (balasan status printer): " + Label(result.DleEot) + ". " + result.DleEot.Text,
                "Metode 2 (garis DSR): " + Label(result.Dsr) + ". " + result.Dsr.Text
            };

            bool one = result.DleEot.Kind == PrinterReadingKind.Ready;
            bool two = result.Dsr.Kind == PrinterReadingKind.Ready;
            if (one && two)
                lines.Add("Kedua metode menjawab \"siap\". Pakai Uji Metode (F8) untuk memastikan: matikan printer lalu tes lagi, pilih metode yang berubah.");
            else if (one)
                lines.Add("Hanya metode 1 menjawab. Pakai Uji Metode (F8) untuk memastikan: matikan printer lalu tes lagi.");
            else if (two)
                lines.Add("Hanya metode 2 menjawab. Pakai Uji Metode (F8) untuk memastikan: matikan printer lalu tes lagi.");
            else
                lines.Add("Tidak ada metode yang menjawab \"siap\". Pastikan printer menyala dan berisi kertas; jika tetap sama, pilih \"tidak ada\" (hasil cetak hanya \"terkirim\").");
            return lines;
        }

        private static string Label(PrinterStatusReading reading)
        {
            switch (reading.Kind)
            {
                case PrinterReadingKind.Ready: return "MENJAWAB, SIAP";
                case PrinterReadingKind.NotReady:
                    return reading.Method == PrinterStatusMethod.Dsr ? "TIDAK SIAP" : "MENJAWAB, ADA MASALAH";
                case PrinterReadingKind.Garbage: return "JAWABAN ANEH";
                case PrinterReadingKind.Partial: return "MENJAWAB TIDAK LENGKAP";
                default: return "TIDAK MENJAWAB";
            }
        }
    }

    public enum MethodVerdict
    {
        Usable,             // says "siap" with the printer on, and something else with it off
        SilentWhenOn,       // does not say "siap" even with the printer on
        StillReadyWhenOff,  // says "siap" with the printer off: this cable cannot use the method
        Unclear             // the check could not be done (port problem, nothing to compare)
    }

    public sealed record MethodCheckResult(PrinterStatusMethod Method, MethodVerdict Verdict, string Text);

    // The guided check on the test screen: probe once with the printer on and once with it
    // off; a method is usable only if it tells the two apart. A line that stays "siap" with
    // the printer off (a cable that ties the line high, a driver that fakes it) would show a
    // green tick for a printer that is not there, so such a method must not be chosen.
    public static class MethodCheck
    {
        public static MethodCheckResult Evaluate(PrinterStatusMethod method, StatusProbeResult printerOn, StatusProbeResult printerOff)
        {
            string name = method == PrinterStatusMethod.DleEot ? "Metode 1" : "Metode 2";
            if (method == PrinterStatusMethod.None)
                return new MethodCheckResult(method, MethodVerdict.Unclear, "Tidak ada metode yang diuji.");

            PrinterStatusReading on = Pick(method, printerOn);
            PrinterStatusReading off = Pick(method, printerOff);
            if (on == null || off == null)
                return new MethodCheckResult(method, MethodVerdict.Unclear,
                    name + ": pengujian tidak bisa diselesaikan karena port printer tidak bisa dipakai. Periksa kabel lalu ulangi dari awal.");

            if (on.Kind != PrinterReadingKind.Ready)
                return new MethodCheckResult(method, MethodVerdict.SilentWhenOn,
                    name + " tidak menjawab \"siap\" saat printer NYALA. Metode ini tidak cocok untuk printer dan kabel ini.");

            if (off.Kind == PrinterReadingKind.Ready)
                return new MethodCheckResult(method, MethodVerdict.StillReadyWhenOff,
                    name + " tetap bilang \"siap\" saat printer MATI: kabel ini tidak bisa memakai metode ini. JANGAN dipilih.");

            return new MethodCheckResult(method, MethodVerdict.Usable,
                name + " berubah: siap saat printer nyala, tidak siap saat printer mati. Metode ini bisa dipilih.");
        }

        private static PrinterStatusReading Pick(PrinterStatusMethod method, StatusProbeResult probe)
        {
            if (probe == null || probe.PortProblem != null) return null;
            return method == PrinterStatusMethod.Dsr ? probe.Dsr : probe.DleEot;
        }
    }
}
