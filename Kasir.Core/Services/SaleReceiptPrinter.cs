using System;
using System.Linq;
using System.Threading.Tasks;
using Kasir.Data.Repositories;
using Kasir.Hardware;
using Kasir.Models;
using Kasir.Utils;

namespace Kasir.Services
{
    // How printing a finished sale went: the receipt, and the drawer kick when one was asked
    // for (null when none was). For one job they are the same outcome.
    public sealed record SalePrintResult(PrintOutcome Receipt, PrintOutcome Drawer);

    // Prints the receipt of a sale that is already saved. The sale is one job on the shared
    // print queue and one port session: the drawer kick (cash sales) and the receipt go out
    // as one block of bytes, ahead of any later sale. The queue records how it ended in the
    // last-print status. A print can fail in every way a printer can; none of that may reach
    // the sale: PrintAsync never throws and never touches the sale rows.
    public sealed class SaleReceiptPrinter
    {
        private readonly ConfigRepository _config;
        private readonly SaleRepository _sales;
        private readonly ProductRepository _products;
        private readonly IClock _clock;
        private readonly PrintQueue _queue;
        private readonly Func<ConfigRepository, IReceiptPrinter> _printerFactory;

        public SaleReceiptPrinter(ConfigRepository config, SaleRepository sales, ProductRepository products,
            IClock clock, PrintQueue queue, Func<ConfigRepository, IReceiptPrinter> printerFactory = null)
        {
            _config = config;
            _sales = sales;
            _products = products;
            _clock = clock;
            _queue = queue;
            _printerFactory = printerFactory ?? (c => new ReceiptPrinter(c));
        }

        // Everything that reads the database (settings, sale lines, product names) and the
        // printer built from config happen here, on the calling thread, which owns the
        // connection; only the device work runs on the queue's thread. Returns without
        // waiting for the printer; the task completes with the outcome of the receipt.
        //   openDrawer  put the drawer kick in front of the receipt, in the same session.
        // No printer set up is not a print failure: nothing is queued or recorded and the
        // outcome says NotConfigured.
        public async Task<PrintOutcome> PrintAsync(Sale sale, bool openDrawer = false)
        {
            return (await PrintSaleAsync(sale, openDrawer).ConfigureAwait(false)).Receipt;
        }

        // The same, with the drawer's own outcome. Normally the kick and the receipt are one
        // job and share the outcome. When the receipt cannot even be built, a cash sale still
        // gets its drawer kick as a job of its own, and the receipt's failure is reported
        // separately: a till that cannot print must still open the drawer for the cash.
        public Task<SalePrintResult> PrintSaleAsync(Sale sale, bool openDrawer = false)
        {
            string reference = sale?.JournalNo;
            try
            {
                var settings = PrinterSettings.Load(_config);
                if (string.IsNullOrWhiteSpace(settings.Name))
                {
                    var none = PrintOutcome.Failed(PrintFailure.NotConfigured, "Printer belum diatur").ForReceipt(reference);
                    return Task.FromResult(new SalePrintResult(none, openDrawer ? none : null));
                }

                IReceiptPrinter printer = null;
                byte[] receipt = null;
                Exception cannotPrepare = null;
                try
                {
                    printer = _printerFactory(_config);
                    receipt = BuildReceipt(sale, settings);
                }
                catch (Exception ex)
                {
                    cannotPrepare = ex;
                }

                if (cannotPrepare == null)
                    return EnqueueSale(reference, printer, receipt, settings, openDrawer);
                return EnqueueUnprintable(reference, printer, settings, openDrawer, cannotPrepare);
            }
            catch (Exception ex)
            {
                // The settings could not even be read: no printer to kick, but a cash sale
                // still hears that the drawer did not open.
                return EnqueueUnprintable(reference, null, null, openDrawer, ex);
            }
        }

        private Task<SalePrintResult> EnqueueSale(string reference, IReceiptPrinter printer, byte[] receipt,
            PrinterSettings settings, bool openDrawer)
        {
            byte[] data = openDrawer ? WithDrawerKick(receipt) : receipt;
            var job = new PrintJob(reference, () => printer.PrintWithOutcome(data),
                PrintTiming.JobBound(data.Length, settings.Baud), showInFooter: true, target: settings.Name);
            return _queue.Enqueue(job).ContinueWith(
                t => new SalePrintResult(t.Result, openDrawer ? t.Result : null),
                TaskContinuationOptions.ExecuteSynchronously);
        }

        // The receipt could not even be prepared: its failure still takes its turn in the
        // queue, so it is recorded and logged in order with the other jobs, after the drawer
        // kick (cash sale, printer known) that goes out on its own. The failure job touches no
        // printer, so a printer that is stuck cannot replace the real reason with its own.
        private async Task<SalePrintResult> EnqueueUnprintable(string reference, IReceiptPrinter printer,
            PrinterSettings settings, bool openDrawer, Exception why)
        {
            Task<PrintOutcome> drawer = null;
            if (openDrawer && printer != null && settings != null)
            {
                byte[] kick = EscPosCommands.Init.Concat(EscPosCommands.KickDrawerPin0).ToArray();
                drawer = _queue.Enqueue(new PrintJob("Laci " + reference, () => printer.PrintWithOutcome(kick),
                    PrintTiming.JobBound(kick.Length, settings.Baud), showInFooter: false, target: settings.Name));
            }

            var failed = PrintOutcome.FailedBy(why);
            var receiptTask = _queue.Enqueue(new PrintJob(reference, () => failed, TimeSpan.FromSeconds(5),
                showInFooter: true, usesDevice: false));

            var receipt = await receiptTask.ConfigureAwait(false);
            PrintOutcome drawerOutcome = drawer == null ? null : await drawer.ConfigureAwait(false);
            if (openDrawer && drawerOutcome == null) drawerOutcome = receipt;
            return new SalePrintResult(receipt, drawerOutcome);
        }

        // ESC @ first (a printer left half-way through a command by an earlier job starts
        // clean), then the drawer kick, then the rest of the receipt: the kick comes before
        // any text, and nothing resets the printer after it.
        private static byte[] WithDrawerKick(byte[] receipt)
        {
            bool startsWithInit = receipt.Length >= 2 && receipt[0] == EscPosCommands.Init[0] && receipt[1] == EscPosCommands.Init[1];
            return EscPosCommands.Init
                .Concat(EscPosCommands.KickDrawerPin0)
                .Concat(receipt.Skip(startsWithInit ? EscPosCommands.Init.Length : 0))
                .ToArray();
        }

        private byte[] BuildReceipt(Sale sale, PrinterSettings settings)
        {
            var items = _sales.GetItemsByJournalNo(sale.JournalNo);
            // sale_items has no product name column; look it up so the item line shows
            // the name the cashier saw, not the code a second time.
            foreach (var item in items)
                item.ProductName ??= item.ProductCode == SalesService.MiscProductCode
                    ? SalesService.MiscProductName
                    : _products.GetByCode(item.ProductCode)?.Name;
            return new ReceiptBuilder().BuildSaleReceipt(sale, items,
                _config.Get("store_name") ?? "TOKO", null, _clock.Now, settings.Width,
                _config.Get("store_address"), _config.Get("store_tagline"), settings.Font);
        }
    }
}
