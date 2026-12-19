using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Kasir.Avalonia.Forms;
using Kasir.Avalonia.Forms.Master;
using Kasir.Avalonia.Forms.Shared;
using Kasir.Avalonia.Navigation;
using Kasir.Data;
using Kasir.Data.Repositories;
using Microsoft.Data.Sqlite;
using NUnit.Framework;

namespace Kasir.Avalonia.Tests.Forms.Master;

// Owner decision 2026-12-18: products are added on the website, not at the till. With the
// creation setting off (the default) no screen lets the cashier add one: the Master menu has
// no "Barang Masuk Cepat" tile, its shortcut and the Insert key say where products come from,
// and a form that is reached anyway still saves nothing.
[TestFixture]
[NonParallelizable]
public class ProductCreationGateViewTests
{
    private static readonly string DataDir = Path.Combine(AppContext.BaseDirectory, "data");
    private ShellWindow _window = null!;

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

    private void Type(string text)
    {
        _window.KeyTextInput(text);
        Pump();
    }

    private void OpenDatabase(bool creationOn)
    {
        ResetDbConnection();
        _window = new ShellWindow();
        _window.Show();
        Dispatcher.UIThread.RunJobs();
        DbConnection.FirstRunHandler = () => new FirstRunResult { Choice = "seed" };
        DbConnection.InitializeDatabase();
        if (creationOn)
            new ConfigRepository(DbConnection.GetConnection()).Set(ProductCreationPolicy.ConfigKey, "true");
    }

    private ContentControl OverlayHost => _window.FindControl<ContentControl>("OverlayHost")!;

    private string OverlayText() =>
        string.Join("\n", OverlayHost.Content is Control c
            ? c.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "")
            : Array.Empty<string>());

    private static string TileLabel(Button b) =>
        string.Concat(b.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.Inlines is { Count: > 0 })
            .SelectMany(t => t.Inlines!.OfType<Run>()).Select(r => r.Text));

    private static string[] TileLabels(MainMenuView menu) =>
        menu.FindControl<Grid>("BentoGrid")!.Children.OfType<Button>().Select(TileLabel).ToArray();

    private MainMenuView OpenMasterMenu(bool creationOn)
    {
        OpenDatabase(creationOn);
        var menu = new MainMenuView(1);
        NavigationService.Navigate(menu);
        Pump();
        Press(Key.M); // Master
        return menu;
    }

    [AvaloniaTest]
    public void CreationOff_MasterMenu_HasNoQuickIntakeTile()
    {
        var menu = OpenMasterMenu(creationOn: false);

        Assert.That(TileLabels(menu), Does.Contain("Departemen"), "the Master sub-menu is open");
        Assert.That(TileLabels(menu), Has.None.EqualTo("Barang Masuk Cepat"));
    }

    [AvaloniaTest]
    public void CreationOff_QuickIntakeShortcut_SaysProductsAreAddedOnTheWebsite_AndOpensNothing()
    {
        var menu = OpenMasterMenu(creationOn: false);

        Press(Key.M);

        var status = menu.FindControl<TextBlock>("StatusLabel")!;
        Assert.That(status.Text, Is.EqualTo(ProductCreationPolicy.BlockedMessage));
        Assert.That(ProductCreationPolicy.BlockedMessage, Does.Contain("website"));
        Assert.That(_window.GetVisualDescendants().OfType<QuickProductView>(), Is.Empty);
    }

    [AvaloniaTest]
    public void CreationOn_MasterMenu_ShowsTheQuickIntakeTile_AndTheShortcutOpensTheForm()
    {
        var menu = OpenMasterMenu(creationOn: true);

        Assert.That(TileLabels(menu), Does.Contain("Barang Masuk Cepat"));

        Press(Key.M);

        Assert.That(_window.GetVisualDescendants().OfType<QuickProductView>(), Is.Not.Empty);
    }

    [AvaloniaTest]
    public void CreationOff_InsertKeyInProductScreen_ShowsTheMessage_AndOpensNoBlankForm()
    {
        OpenDatabase(creationOn: false);
        var view = new ProductView(1);
        NavigationService.Navigate(view);
        Pump();

        Press(Key.Insert);

        Assert.That(view.FindControl<TextBlock>("StatusLabel")!.Text, Is.EqualTo(ProductCreationPolicy.BlockedMessage));
        Assert.That(view.FindControl<TextBox>("TxtName")!.IsEnabled, Is.False, "no blank product form was opened");
    }

    [AvaloniaTest]
    public void CreationOn_InsertKeyInProductScreen_OpensABlankForm()
    {
        OpenDatabase(creationOn: true);
        var view = new ProductView(1);
        NavigationService.Navigate(view);
        Pump();

        Press(Key.Insert);

        Assert.That(view.FindControl<TextBox>("TxtName")!.IsEnabled, Is.True);
    }

    [AvaloniaTest]
    public void CreationOff_QuickIntakeFormReachedAnyway_SavesNothing_AndSaysWhy()
    {
        OpenDatabase(creationOn: false);
        NavigationService.Navigate(new QuickProductView(1));
        Pump();

        Type("lampu tidur"); Press(Key.Enter);
        Type("1"); Press(Key.Enter);
        Type("15000"); Press(Key.Enter);
        Type("25000"); Press(Key.Enter);
        Type("3"); Press(Key.Enter);

        Assert.That(OverlayHost.Content, Is.InstanceOf<MsgBoxOverlay>());
        Assert.That(OverlayText(), Does.Contain(ProductCreationPolicy.BlockedMessage));
        Assert.That(new ProductRepository(DbConnection.GetConnection()).GetByCode("9000"), Is.Null);
    }

    // The repository, not just the screen's own Insert-key check, refuses the save: a form that
    // was opened while creation was on, and saved after it was switched off, stores nothing.
    [AvaloniaTest]
    public void ProductScreen_SaveAfterCreationWasSwitchedOff_StoresNothing_AndSaysWhy()
    {
        OpenDatabase(creationOn: true);
        var view = new ProductView(1);
        NavigationService.Navigate(view);
        Pump();
        Press(Key.Insert);
        view.FindControl<TextBox>("TxtCode")!.Text = "ZZ1";
        view.FindControl<TextBox>("TxtName")!.Text = "BARANG TES";
        new ConfigRepository(DbConnection.GetConnection()).Set(ProductCreationPolicy.ConfigKey, "false");

        Press(Key.F10);

        Assert.That(OverlayHost.Content, Is.InstanceOf<MsgBoxOverlay>());
        Assert.That(OverlayText(), Does.Contain(ProductCreationPolicy.BlockedMessage));
        Assert.That(new ProductRepository(DbConnection.GetConnection()).GetByCode("ZZ1"), Is.Null);
    }

    [AvaloniaTest]
    public void ProductScreen_SaveWithCreationOn_StoresTheProduct()
    {
        OpenDatabase(creationOn: true);
        var view = new ProductView(1);
        NavigationService.Navigate(view);
        Pump();
        Press(Key.Insert);
        view.FindControl<TextBox>("TxtCode")!.Text = "ZZ2";
        view.FindControl<TextBox>("TxtName")!.Text = "BARANG TES DUA";

        Press(Key.F10);

        Assert.That(new ProductRepository(DbConnection.GetConnection()).GetByCode("ZZ2"), Is.Not.Null);
    }
}
