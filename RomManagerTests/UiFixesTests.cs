using System.Collections.ObjectModel;
using AvaloniaUI.ViewModels;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;

namespace RomManagerTests;

/// <summary>Roadmap v7 Phase E: page state across reloads, cancelling scans, debounced search, panels.</summary>
public class UiFixesTests
{
    private sealed class TestConsoleViewModel(string name = "Test") : ConsoleViewModelBase(name, null)
    {
        public int CancelCount { get; private set; }
        public void Show(params Rom[] roms) => ShowRoms(roms);
        protected override Task LoadAsync(bool fullRescan) => Task.CompletedTask;
        public override void CancelScan()
        {
            CancelCount++;
            base.CancelScan();
        }
        public override IReadOnlyList<(string PropName, string Header, bool UsesDictionaryLookup)> GetColumnDescriptors() => [];
        public override IEnumerable<IConsoleRomAction> GetContextActionsForSelection(IEnumerable<Rom> selectedRoms) => [];
        public override IReadOnlyList<ConsoleRequirement> GetAllRequirements() => [];
    }

    private static Game Game(string id, string title)
    {
        var game = new Game { TitleID = id, Path = Path.Combine(Path.GetTempPath(), "roms", title + ".nes") };
        game.AddTitleName(title);
        return game;
    }

    // E5: a rescan builds new rows; the selected rom stays selected and the view (sort, grouping) is the same one.
    [Fact]
    public void Reload_KeepsTheSelectionAndTheView()
    {
        var vm = new TestConsoleViewModel();
        vm.Show(Game("A", "Alpha"), Game("B", "Beta"), Game("C", "Gamma"));
        vm.SelectedRom = vm.Roms.Single(r => r.Title == "Beta");
        var view = vm.RomsView;
        vm.RomsView.SortDescriptions.Add(Avalonia.Collections.DataGridSortDescription.FromPath(nameof(RomViewModel.Title),
            System.ComponentModel.ListSortDirection.Descending));
        RomViewModel? revealed = null;
        vm.RomRevealed += r => revealed = r;

        vm.Show(Game("A", "Alpha"), Game("B", "Beta"), Game("C", "Gamma"), Game("D", "Delta"));

        vm.RomsView.Should().BeSameAs(view);
        vm.RomsView.SortDescriptions.Should().ContainSingle();
        vm.SelectedRom.Should().NotBeNull();
        vm.SelectedRom!.Title.Should().Be("Beta");
        vm.Roms.Should().Contain(vm.SelectedRom);
        vm.Details!.Rom.Should().BeSameAs(vm.SelectedRom);
        revealed.Should().BeSameAs(vm.SelectedRom, "the view scrolls the row back into view");
    }

    [Fact]
    public void Reload_ClearsTheSelectionWhenTheRomIsGone()
    {
        var vm = new TestConsoleViewModel();
        vm.Show(Game("A", "Alpha"), Game("B", "Beta"));
        vm.SelectedRom = vm.Roms.Single(r => r.Title == "Beta");

        vm.Show(Game("A", "Alpha"));

        vm.SelectedRom.Should().BeNull();
    }

    // E5: an operation that changed the rom replaces its row; a selected row stays selected.
    [Fact]
    public void ReplaceRow_KeepsTheReplacedRowSelected()
    {
        var vm = new TestConsoleViewModel();
        vm.Show(Game("A", "Alpha"), Game("B", "Beta"));
        var row = vm.Roms.Single(r => r.Title == "Beta");
        vm.SelectedRom = row;

        vm.ReplaceRow(row);

        vm.SelectedRom.Should().NotBeSameAs(row);
        vm.SelectedRom!.RomSource.Should().BeSameAs(row.RomSource);
        vm.Roms.Should().Contain(vm.SelectedRom);
    }

    // E8: removing several rows is one collection change (the dashboard and library refresh once).
    [Fact]
    public void RemoveRows_IsOneChange()
    {
        var vm = new TestConsoleViewModel();
        vm.Show(Game("A", "Alpha"), Game("B", "Beta"), Game("C", "Gamma"));
        var changes = 0;
        vm.Roms.CollectionChanged += (_, _) => changes++;

        vm.RemoveRows([.. vm.Roms.Where(r => r.Title != "Beta")]);

        changes.Should().Be(1);
        vm.Roms.Select(r => r.Title).Should().Equal("Beta");
        vm.RomCount.Should().Be(1);
    }

    // E8: the search box filters after a pause in typing, not on every keystroke.
    [Fact]
    public void Search_IsDebounced()
    {
        var vm = new TestConsoleViewModel();
        vm.Show(Game("A", "Alpha"), Game("B", "Beta"));
        List<string> Shown() => [.. vm.RomsView.Cast<RomViewModel>().Select(r => r.Title)];

        vm.SearchText = "b";
        vm.SearchText = "be";
        vm.SearchText = "bet";
        Shown().Should().HaveCount(2, "nothing filters while typing");
        vm.IsFiltered.Should().BeTrue();

        vm.ApplySearch();
        Shown().Should().Equal("Beta");

        // Clearing applies at once.
        vm.SearchText = "";
        Shown().Should().HaveCount(2);
    }

    // E10: "no matches" is not the "no roms yet" state.
    [Fact]
    public void NoMatches_IsItsOwnState()
    {
        var vm = new TestConsoleViewModel();
        vm.Show(Game("A", "Alpha"));
        vm.TypeFilter = "DLC";

        vm.ShowNoMatches.Should().BeTrue();
        vm.ShowEmptyState.Should().BeFalse();

        vm.ClearFiltersCommand.Execute(null);
        vm.ShowNoMatches.Should().BeFalse();
    }

    // E9/E10: "unnamed" is about the data, not the display text "Unknown".
    [Fact]
    public void Unnamed_UsesTheDataNotTheLabel()
    {
        var vm = new TestConsoleViewModel();
        var untitled = new Game { TitleID = "X", Path = Path.Combine(Path.GetTempPath(), "roms", "x.nes") };
        var named = Game("Y", "Unknown"); // a real game may be called that
        named.Path = Path.Combine(Path.GetTempPath(), "roms", "y.nes");
        vm.Show(untitled, named);

        var rows = vm.Roms.ToDictionary(r => r.TitleID);
        rows["X"].HasTitle.Should().BeFalse();
        ConsoleViewModelBase.IsUnnamed(rows["X"]).Should().BeTrue();
        ConsoleViewModelBase.IsUnnamed(rows["Y"]).Should().BeFalse();
    }

    // E6: Cancel on the all-consoles page stops every console's scan.
    [Fact]
    public void Library_CancelStopsEveryConsole()
    {
        var a = new TestConsoleViewModel("A");
        var b = new TestConsoleViewModel("B");
        var library = new LibraryViewModel([a, b], _ => Task.CompletedTask, null);

        library.CancelScanCommand.Execute(null);

        a.CancelCount.Should().Be(1);
        b.CancelCount.Should().Be(1);
    }

    [Fact]
    public void MainViewModel_CancelScansReachesEveryConsole()
    {
        var main = new MainViewModel(new ServiceCollection().BuildServiceProvider());
        var a = new TestConsoleViewModel("A");
        main.ConsoleViewModels.Add(a);

        main.Library.CancelScanCommand.Execute(null);

        a.CancelCount.Should().Be(1);
    }

    // E10: rebuilding the console list (Clear + Add) must not pile up handlers on the pages.
    [Fact]
    public void Subscriptions_SurviveAReset()
    {
        var consoles = new ObservableCollection<ConsoleViewModelBase> { new TestConsoleViewModel("A"), new TestConsoleViewModel("B") };
        var calls = 0;
        var subscriptions = new ItemSubscriptions<ConsoleViewModelBase>(consoles, (_, _) => calls++);

        var kept = consoles.ToList();
        consoles.Clear();
        foreach (var c in kept) consoles.Add(c);
        consoles.Clear();
        foreach (var c in kept) consoles.Add(c);

        subscriptions.Count.Should().Be(2);
        ((TestConsoleViewModel)kept[0]).StatusMessage = "x";
        calls.Should().Be(1, "one handler per page, not one per rebuild");
    }

    // E3: nothing running, nothing to ask.
    [Fact]
    public async Task Close_DoesNotAskWhenIdle()
    {
        var main = new MainViewModel(new ServiceCollection().BuildServiceProvider());
        main.HasRunningWork.Should().BeFalse();
        (await main.ConfirmCloseAsync()).Should().BeTrue();
    }

    [Fact]
    public void Close_DialogDefaultsToWait()
    {
        var dialog = new CloseWhileBusyDialogViewModel(2, scanning: true, downloads: 0);
        dialog.Choice.Should().Be(CloseChoice.Wait);
        dialog.Message.Should().Contain("2 operation(s)").And.Contain("scan");

        dialog.CancelAndQuitCommand.Execute(null);
        dialog.Choice.Should().Be(CloseChoice.CancelAndQuit);
        dialog.Confirmed.Should().BeTrue();
    }

    // E9: states are shown as words from the resources, not enum names.
    [Fact]
    public void States_AreLocalizedLabels()
    {
        OperationItemViewModel.StateLabel(OperationState.Pending).Should().Be("Waiting");
        new DownloadEntryViewModel { Status = DownloadStatus.Cancelled }.StatusText.Should().Be("Cancelled");
        new DownloadEntryViewModel { Status = DownloadStatus.Failed }.CanRetry.Should().BeTrue();
    }

    // E8: row strings are computed once; the property list only when asked for.
    [Fact]
    public void RomViewModel_CachesStringsAndSortKeys()
    {
        var game = new Game { TitleID = "T", Path = "/roms/a.nes", Version = "1.10", Size = 2048 };
        game.AddTitleName("Zelda");
        game.AddRegion(Region.Europe);
        game.AddRegion(Region.USA);
        var row = new RomViewModel(game);

        row.Region.Should().Be("Europe, USA");
        row.RegionNames.Should().Equal("Europe", "USA");
        row.SearchKey.Should().Contain("zelda").And.Contain("/roms/a.nes");
        row.SizeBytes.Should().Be(2048);
        row.VersionSortKey.CompareTo(RomManagerShared.Utils.VersionKey.Parse("1.9")).Should().BePositive();
        row.Properties.Should().Contain(p => p.Key == "Size");
    }

}
