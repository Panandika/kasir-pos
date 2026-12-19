using System;
using System.Globalization;
using Kasir.Data.Repositories;
using Kasir.Services;

namespace Kasir.Hardware
{
    // Everything the owner can change about the printer without a new build. Stored in the
    // config table; every reader goes through Load so a missing or garbled value always
    // falls back to the same default.
    public sealed class PrinterSettings
    {
        public const string KindKey = "printer_kind";
        public const string NameKey = "printer_name";
        public const string BaudKey = "printer_baud";
        public const string StopBitsKey = "printer_stop_bits";
        public const string StatusMethodKey = "printer_status_method";

        // The Epson serial port is 9600 baud, no parity, 8 data bits, 2 stop bits.
        public const int DefaultStopBits = 2;
        public const PrinterStatusMethod DefaultStatusMethod = PrinterStatusMethod.None;

        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public int Baud { get; set; } = RawPrinterFactory.DefaultBaud;
        public int StopBits { get; set; } = DefaultStopBits;
        public PrinterStatusMethod StatusMethod { get; set; } = DefaultStatusMethod;
        public int Width { get; set; } = ReceiptBuilder.DefaultWidth;
        public ReceiptFont Font { get; set; } = ReceiptBuilder.DefaultFont;

        public static PrinterSettings Load(ConfigRepository config)
        {
            return new PrinterSettings
            {
                Kind = config.Get(KindKey) ?? "",
                Name = config.Get(NameKey) ?? "",
                Baud = ParseBaud(config.Get(BaudKey)),
                StopBits = ParseStopBits(config.Get(StopBitsKey)),
                StatusMethod = ParseStatusMethod(config.Get(StatusMethodKey)),
                Width = ReceiptBuilder.ResolveWidth(config.Get(ReceiptBuilder.WidthConfigKey)),
                Font = ReceiptBuilder.ResolveFont(config.Get(ReceiptBuilder.FontConfigKey))
            };
        }

        // Saves only what the printer test screen edits; kind / name / baud have their own screen.
        public void SaveTuning(ConfigRepository config)
        {
            config.Set(ReceiptBuilder.WidthConfigKey, Math.Clamp(Width, ReceiptBuilder.MinWidth, ReceiptBuilder.MaxWidth)
                .ToString(CultureInfo.InvariantCulture));
            config.Set(ReceiptBuilder.FontConfigKey, Font == ReceiptFont.Normal ? "normal" : "small");
            config.Set(StopBitsKey, (StopBits == 1 ? 1 : 2).ToString(CultureInfo.InvariantCulture));
            config.Set(StatusMethodKey, StatusMethodToConfig(StatusMethod));
        }

        // "1" -> 1, "2" -> 2; missing or anything else -> DefaultStopBits.
        public static int ParseStopBits(string configValue)
        {
            return configValue?.Trim() == "1" ? 1 : DefaultStopBits;
        }

        // "dle_eot" -> method 1, "dsr" -> method 2, "none" or anything else -> none.
        public static PrinterStatusMethod ParseStatusMethod(string configValue)
        {
            switch ((configValue ?? "").Trim().ToLowerInvariant())
            {
                case "dle_eot": return PrinterStatusMethod.DleEot;
                case "dsr": return PrinterStatusMethod.Dsr;
                default: return PrinterStatusMethod.None;
            }
        }

        public static string StatusMethodToConfig(PrinterStatusMethod method)
        {
            switch (method)
            {
                case PrinterStatusMethod.DleEot: return "dle_eot";
                case PrinterStatusMethod.Dsr: return "dsr";
                default: return "none";
            }
        }

        private static int ParseBaud(string s)
        {
            return int.TryParse(s, out var b) && b > 0 ? b : RawPrinterFactory.DefaultBaud;
        }
    }
}
