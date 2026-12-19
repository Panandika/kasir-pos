using System.Linq;
using Kasir.Avalonia.Infrastructure;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Infrastructure;

// The only thing a parent sees when a second copy of the program refuses to start, possibly with
// no window of the first copy in sight: it must say what to do.
[TestFixture]
public class AlreadyRunningNoticeTests
{
    [Test]
    public void TheNotice_SaysWhatIsGoingOn_ThenWhatToDo_InPlainIndonesian()
    {
        var lines = AlreadyRunningNotice.Message.Split('\n').Where(l => l.Length > 0).ToArray();

        Assert.That(lines[0], Is.EqualTo("Program kasir sudah terbuka."));
        Assert.That(lines[1], Is.EqualTo("Kalau jendelanya tidak terlihat, tunggu 10 detik lalu buka lagi."));
        Assert.That(lines[2], Is.EqualTo("Kalau tetap begini, matikan lalu nyalakan ulang komputer."));
        Assert.That(lines, Has.Length.EqualTo(3));
    }

    [Test]
    public void EveryLineOfTheNotice_FitsInAMessageBox()
    {
        foreach (var line in AlreadyRunningNotice.Message.Split('\n'))
            Assert.That(line.Length, Is.LessThanOrEqualTo(70), line);
    }
}
