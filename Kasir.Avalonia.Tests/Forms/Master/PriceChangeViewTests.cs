using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kasir.Avalonia.Forms.Master;
using Kasir.Avalonia.Forms.Shared;
using Kasir.Avalonia.Navigation;
using Kasir.Data;
using Kasir.Data.Repositories;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Forms.Master;

// Step 0 safety: on the practice till (register 99) the stored-price screen says so and
// changes nothing; on any other register it behaves as before.
[TestFixture]
[NonParallelizable]
public class PriceChangeViewTests
{
    private static readonly string DataDir = Path.Combine(AppContext.BaseDirectory, "data");
    private ShellWindow _window = null!;
    private PriceChangeView _view = null!;

    [TearDown]
    public void TearDown()
    {
        _window?.Close();
        ResetDbConnection();
    }

    private static void ResetDbConnection()
    {
        DbConnection.CloseConnection();
        SqliteConnection.ClearAllPools();
        typeof(DbConnection).GetProperty(nameof(DbConnection.IsInitialized))!.SetValue(null, false);
        typeof(DbConnection).GetField("_uiThreadId", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, 0);
        DbConnection.FirstRunHandler = null;
        if (Directory.Exists(DataDir)) Directory.Delete(DataDir, true);
    }

    private static void Pump()
    {
        for (int i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();
    }

    private void Press(Key key)
    {
        _window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        Pump();
    }

    private void Open(string registerId)
    {
        ResetDbConnection();
        _window = new ShellWindow();
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        DbConnection.FirstRunHandler = () => new FirstRunResult { Choice = "seed" };
        DbConnection.InitializeDatabase();
        new ConfigRepository(DbConnection.GetConnection()).Set("register_id", registerId);
        _view = new PriceChangeView(1);
        NavigationService.Navigate(_view);
        Pump();
    }

    private ContentControl OverlayHost => _window.FindControl<ContentControl>("OverlayHost")!;

    private string OverlayText() =>
        string.Join("\n", OverlayHost.Content is Control c
            ? c.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "")
            : Array.Empty<string>());

    [AvaloniaTest]
    public void OnRegister99_EditingAPrice_ShowsTheIndonesianMessage_AndOpensNoEditor()
    {
        Open("99");
        Press(Key.F5);
        _view.FindControl<DataGrid>("DgvPrices")!.SelectedIndex = 0;

        Press(Key.Enter);

        Assert.That(OverlayHost.Content, Is.InstanceOf<MsgBoxOverlay>());
        Assert.That(OverlayText(), Does.Contain("Kasir latihan (KLR-99): ubah harga dimatikan."));
    }

    [AvaloniaTest]
    public void OnRegister99_Save_ShowsTheMessage_AndLeavesPricesAlone()
    {
        Open("99");
        long before = new ProductRepository(DbConnection.GetConnection()).GetByCode("1")!.Price;

        Press(Key.F10);

        Assert.That(OverlayHost.Content, Is.InstanceOf<MsgBoxOverlay>());
        Assert.That(OverlayText(), Does.Contain("Kasir latihan (KLR-99): ubah harga dimatikan."));
        Assert.That(new ProductRepository(DbConnection.GetConnection()).GetByCode("1")!.Price, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public void OnAnotherRegister_TheScreenBehavesAsBefore()
    {
        Open("01");

        Press(Key.Enter); // nothing selected

        Assert.That(OverlayHost.Content, Is.InstanceOf<MsgBoxOverlay>());
        Assert.That(OverlayText(), Does.Contain("Pilih produk dulu."));
        Assert.That(OverlayText(), Does.Not.Contain("Kasir latihan"));
    }
}
