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

// Step 0 safety: the product master screen is the other place a stored price can be edited.
// On the practice till (register 99) saving a changed price shows the message and writes
// nothing; renaming a product and every other register keep working.
[TestFixture]
[NonParallelizable]
public class ProductViewTestRegisterTests
{
    private const string Message = "Kasir latihan (KLR-99): ubah harga dimatikan.";
    private static readonly string DataDir = Path.Combine(AppContext.BaseDirectory, "data");
    private ShellWindow _window = null!;
    private ProductView _view = null!;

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

    // Opens the product screen on a till with the given register id, selects the first
    // product and switches the detail panel to edit mode.
    private void OpenAndEdit(string registerId)
    {
        ResetDbConnection();
        _window = new ShellWindow();
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        DbConnection.FirstRunHandler = () => new FirstRunResult { Choice = "seed" };
        DbConnection.InitializeDatabase();
        new ConfigRepository(DbConnection.GetConnection()).Set("register_id", registerId);
        _view = new ProductView(1);
        NavigationService.Navigate(_view);
        Pump();
        var grid = _view.FindControl<DataGrid>("DgvProducts")!;
        grid.SelectedIndex = 0;
        Pump();
        _code = Box("TxtCode").Text!;
        typeof(ProductView).GetMethod("SetDetailEnabled", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_view, new object[] { true });
        Pump();
    }

    private ContentControl OverlayHost => _window.FindControl<ContentControl>("OverlayHost")!;

    private string OverlayText() =>
        string.Join("\n", OverlayHost.Content is Control c
            ? c.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "")
            : Array.Empty<string>());

    private TextBox Box(string name) => _view.FindControl<TextBox>(name)!;

    // The product the screen has selected (first row of the grid).
    private string _code = "";

    private Models.Product Stored() => new ProductRepository(DbConnection.GetConnection()).GetByCode(_code)!;

    [AvaloniaTest]
    public void OnRegister99_SavingAChangedSellingPrice_ShowsTheMessage_AndWritesNothing()
    {
        OpenAndEdit("99");
        long before = Stored().Price;
        Box("TxtSellingPrice").Text = "12.345";

        Press(Key.F10);

        Assert.That(OverlayHost.Content, Is.InstanceOf<MsgBoxOverlay>());
        Assert.That(OverlayText(), Does.Contain(Message).And.Not.Contain("Gagal"));
        Assert.That(Stored().Price, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public void OnRegister99_SavingAChangedBuyingPrice_ShowsTheMessage_AndWritesNothing()
    {
        OpenAndEdit("99");
        long before = Stored().BuyingPrice;
        Box("TxtBuyingPrice").Text = "9.999";

        Press(Key.F10);

        Assert.That(OverlayText(), Does.Contain(Message).And.Not.Contain("Gagal"));
        Assert.That(Stored().BuyingPrice, Is.EqualTo(before));
    }

    [AvaloniaTest]
    public void OnRegister99_RenamingAProduct_StillSaves()
    {
        OpenAndEdit("99");
        Box("TxtName").Text = "Nama Latihan";

        Press(Key.F10);

        Assert.That(OverlayText(), Does.Not.Contain(Message));
        Assert.That(Stored().Name, Is.EqualTo("Nama Latihan"));
    }

    [AvaloniaTest]
    public void OnAnotherRegister_ChangingTheSellingPrice_StillSaves()
    {
        OpenAndEdit("01");
        Box("TxtSellingPrice").Text = "12.345";

        Press(Key.F10);

        Assert.That(OverlayText(), Does.Not.Contain(Message));
        Assert.That(Stored().Price, Is.EqualTo(1234500));
    }

    [AvaloniaTest]
    public void OnRegister99_TheWholesaleSavePath_ShowsTheMessage_KeepsTheStoredTiers_AndDropsTheInMemoryEdit()
    {
        OpenAndEdit("99");
        long tier = Stored().Price2;
        var field = typeof(ProductView).GetField("_currentProduct", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var inMemory = (Models.Product)field.GetValue(_view)!;
        inMemory.Price2 = tier + 500; // what WholesaleTierDialog does to the in-memory product

        var save = (System.Threading.Tasks.Task)typeof(ProductView)
            .GetMethod("SaveWholesaleTiers", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_view, new object[] { NavigationService.Owner! })!;
        Pump();

        Assert.That(OverlayText(), Does.Contain(Message).And.Not.Contain("Gagal"));
        Assert.That(Stored().Price2, Is.EqualTo(tier));
        Assert.That(((Models.Product)field.GetValue(_view)!).Price2, Is.EqualTo(tier));
    }

    [AvaloniaTest]
    public void OnAnotherRegister_TheWholesaleSavePath_StoresTheTiers()
    {
        OpenAndEdit("01");
        long tier = Stored().Price2;
        var field = typeof(ProductView).GetField("_currentProduct", BindingFlags.NonPublic | BindingFlags.Instance)!;
        ((Models.Product)field.GetValue(_view)!).Price2 = tier + 500;

        typeof(ProductView).GetMethod("SaveWholesaleTiers", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_view, new object[] { NavigationService.Owner! });
        Pump();

        Assert.That(Stored().Price2, Is.EqualTo(tier + 500));
    }

    // A person's edit must never read as the cloud pull's (changed_by 0): the pull's price catch-up
    // treats a row last written by the pull as unedited and may overwrite it.
    [AvaloniaTest]
    public void OnAnotherRegister_TheWholesaleSavePath_StampsTheSessionUserAsTheEditor()
    {
        OpenAndEdit("01");
        var db = DbConnection.GetConnection();
        SqlHelper.ExecuteNonQuery(db, "UPDATE products SET changed_by = 0 WHERE product_code = @code",
            SqlHelper.Param("@code", _code));
        var field = typeof(ProductView).GetField("_currentProduct", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var loaded = Stored();
        Assert.That(loaded.ChangedBy, Is.EqualTo(0), "precondition: the loaded product carries the pull's editor");
        loaded.Price2 += 500;
        field.SetValue(_view, loaded);

        typeof(ProductView).GetMethod("SaveWholesaleTiers", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(_view, new object[] { NavigationService.Owner! });
        Pump();

        Assert.That(Stored().Price2, Is.EqualTo(loaded.Price2));
        Assert.That(Stored().ChangedBy, Is.EqualTo(1));
    }
}
