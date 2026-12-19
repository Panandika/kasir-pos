using FluentAssertions;
using Kasir.Hardware;
using NUnit.Framework;

namespace Kasir.Tests.Hardware
{
    [TestFixture]
    public class LastPrintStatusTests
    {
        private LastPrintStatus _status;

        [SetUp]
        public void SetUp() => _status = new LastPrintStatus();

        [Test]
        public void NothingPrintedYet_IsNeutral()
        {
            var line = _status.Describe();

            line.Severity.Should().Be(PrintSeverity.None);
            line.Text.Should().Be("Belum ada struk dicetak");
        }

        [Test]
        public void Confirmed_IsOk()
        {
            _status.Record(PrintOutcome.Confirmed());

            _status.Describe().Severity.Should().Be(PrintSeverity.Ok);
        }

        [Test]
        public void SentUnconfirmed_IsAWarning_NeverOk()
        {
            _status.Record(PrintOutcome.SentUnconfirmed());

            var line = _status.Describe();
            line.Severity.Should().Be(PrintSeverity.Warning);
            line.Text.Should().Contain("terkirim, periksa kertas");
        }

        [Test]
        public void Failure_IsAnErrorNamingTheReceiptAndTheReason()
        {
            _status.Record(PrintOutcome.Failed(PrintFailure.PaperOut).ForReceipt("KLR-01-2612-0007"));

            var line = _status.Describe();
            line.Severity.Should().Be(PrintSeverity.Error);
            line.Text.Should().Be("STRUK KLR-01-2612-0007 TIDAK TERCETAK: kertas habis");
        }

        [Test]
        public void Failure_StaysUntilTheNextPrintThatWentOut()
        {
            _status.Record(PrintOutcome.Failed(PrintFailure.Offline));

            // Time passing, other screens, nothing printed: still red.
            _status.Describe().Severity.Should().Be(PrintSeverity.Error);
            _status.Describe().Severity.Should().Be(PrintSeverity.Error);

            _status.Record(PrintOutcome.Failed(PrintFailure.PortBusy));
            _status.Describe().Severity.Should().Be(PrintSeverity.Error, "a second failure keeps it red");
            _status.Describe().Text.Should().Contain("port printer sedang dipakai");
        }

        [Test]
        public void Failure_IsClearedByASentPrint_EvenWhenUnconfirmed()
        {
            _status.Record(PrintOutcome.Failed(PrintFailure.Offline));

            _status.Record(PrintOutcome.SentUnconfirmed());

            _status.Describe().Severity.Should().Be(PrintSeverity.Warning);
        }

        [Test]
        public void Failure_IsClearedByAConfirmedPrint()
        {
            _status.Record(PrintOutcome.Failed(PrintFailure.Offline));

            _status.Record(PrintOutcome.Confirmed());

            _status.Describe().Severity.Should().Be(PrintSeverity.Ok);
        }

        [Test]
        public void RecordingNull_ChangesNothing()
        {
            _status.Record(PrintOutcome.Failed(PrintFailure.Offline));

            _status.Record(null);

            _status.Describe().Severity.Should().Be(PrintSeverity.Error);
        }

        [Test]
        public void Record_RaisesChanged()
        {
            int raised = 0;
            _status.Changed += () => raised++;

            _status.Record(PrintOutcome.Confirmed());
            _status.Record(PrintOutcome.Failed(PrintFailure.Other));

            raised.Should().Be(2);
        }

        // Confirmed means the printer received the receipt, not that it is on paper.
        [Test]
        public void Confirmed_SaysReceived_NeverPrinted()
        {
            _status.Record(PrintOutcome.Confirmed().ForReceipt("KLR-1"));

            var line = _status.Describe();
            line.Text.Should().Be("KLR-1: Struk diterima printer");
            line.Text.Should().NotContain("tercetak").And.NotContain("dicetak");
        }

        [Test]
        public void Confirmed_WithPaperNearlyOut_IsAWarningNotice_NotRed()
        {
            _status.Record(PrintOutcome.Confirmed(paperNearEnd: true));

            var line = _status.Describe();
            line.Severity.Should().Be(PrintSeverity.Warning);
            line.Text.Should().Contain("kertas hampir habis");
        }

        // The data went out and then the printer reported a problem: it may still print.
        [Test]
        public void SentWithProblem_IsRed_ButNeverSaysNotPrinted()
        {
            _status.Record(PrintOutcome.SentWithProblem(PrintFailure.PaperOut).ForReceipt("KLR-1"));

            var line = _status.Describe();
            line.Severity.Should().Be(PrintSeverity.Error);
            line.Text.Should().Be("Printer: kertas habis \u2014 struk KLR-1 mungkin tercetak setelah diperbaiki");
            line.Text.Should().NotContain("TIDAK");
        }

        [Test]
        public void NotPrintedWording_IsOnlyForDataThatNeverWentOut()
        {
            foreach (var failure in new[] { PrintFailure.PortMissing, PrintFailure.PortBusy, PrintFailure.WriteTimeout })
                LastPrintStatus.Describe(PrintOutcome.Failed(failure).ForReceipt("A")).Text.Should().Contain("TIDAK TERCETAK");

            LastPrintStatus.Describe(PrintOutcome.Failed(PrintFailure.NotResponding).ForReceipt("A")).Text
                .Should().Be("STRUK A MUNGKIN TIDAK TERCETAK: printer tidak menjawab");
            PrintOutcome.Failed(PrintFailure.NotResponding).Message
                .Should().Be("Struk mungkin tidak tercetak: printer tidak menjawab");
            LastPrintStatus.Describe(PrintOutcome.SentUnconfirmed().ForReceipt("A")).Text.Should().NotContain("TIDAK TERCETAK");
            LastPrintStatus.Describe(PrintOutcome.SentWithProblem(PrintFailure.CoverOpen).ForReceipt("A")).Text.Should().NotContain("TIDAK TERCETAK");
        }

        [Test]
        public void Pending_ShowsAPrintingLine_UntilTheJobCompletes_AndKeepsTheOldProblemInView()
        {
            _status.Record(PrintOutcome.Failed(PrintFailure.Offline));

            _status.BeginPending();

            _status.IsPending.Should().BeTrue();
            _status.Describe().Text.Should().StartWith("Mencetak...").And.Contain("printer mati atau offline");
            _status.Describe().Severity.Should().Be(PrintSeverity.Error, "the earlier problem is still there");
            _status.Last.Failure.Should().Be(PrintFailure.Offline, "the old result is kept underneath");

            _status.CompletePending(PrintOutcome.Confirmed());

            _status.IsPending.Should().BeFalse();
            _status.Describe().Severity.Should().Be(PrintSeverity.Ok);
        }

        [Test]
        public void TwoPendingJobs_StayPendingUntilBothComplete_AndTheLastToCompleteWins()
        {
            _status.BeginPending();
            _status.BeginPending();

            _status.CompletePending(PrintOutcome.Confirmed().ForReceipt("1"));
            _status.IsPending.Should().BeTrue();

            _status.CompletePending(PrintOutcome.Failed(PrintFailure.PortBusy).ForReceipt("2"));
            _status.IsPending.Should().BeFalse();
            _status.Last.Reference.Should().Be("2");
        }

        [Test]
        public void CompletePending_RaisesChangedOnce_AndNeverGoesBelowZero()
        {
            int raised = 0;
            _status.Changed += () => raised++;

            _status.CompletePending(PrintOutcome.Confirmed());
            _status.IsPending.Should().BeFalse();
            raised.Should().Be(1);

            _status.BeginPending();
            raised.Should().Be(2);
        }

        [Test]
        public void Clear_ForgetsTheLastPrint_AndRaisesChanged()
        {
            _status.Record(PrintOutcome.Failed(PrintFailure.Offline));
            int raised = 0;
            _status.Changed += () => raised++;

            _status.Clear();

            _status.Last.Should().BeNull();
            _status.Describe().Text.Should().Be("Belum ada struk dicetak");
            raised.Should().Be(1);
        }

        // ── The "Mencetak..." line does not hide an earlier problem ───

        [Test]
        public void WhilePending_AfterAProblem_TheLineIsRed_AndNamesIt()
        {
            var status = new LastPrintStatus();
            status.CompletePending(PrintOutcome.Failed(PrintFailure.PaperOut).ForReceipt("A"));
            status.BeginPending();

            var line = status.Describe();

            line.Severity.Should().Be(PrintSeverity.Error);
            line.Text.Should().Be("Mencetak... (struk sebelumnya bermasalah: A, kertas habis)");
        }

        [Test]
        public void WhilePending_AfterAGoodPrint_TheLineIsJustMencetak()
        {
            var status = new LastPrintStatus();
            status.CompletePending(PrintOutcome.Confirmed().ForReceipt("A"));
            status.BeginPending();

            status.Describe().Should().Be(LastPrintStatus.PendingLine);
        }

        [Test]
        public void ReceiptThatMayHaveLeft_IsWordedMaybe_InTheLine()
        {
            var line = LastPrintStatus.Describe(PrintOutcome.Failed(PrintFailure.WriteTimeout, null, bytesMayHaveLeft: true).ForReceipt("A"));

            line.Text.Should().Be("STRUK A MUNGKIN TIDAK TERCETAK: printer tidak menerima data");
            line.Severity.Should().Be(PrintSeverity.Error);
        }
    }
}
