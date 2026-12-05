using System.ComponentModel;


namespace AvaloniaUI.ViewModels;

/// <summary>"All consoles" page: the rows of every console page in one list, with a console column.</summary>
public sealed partial class LibraryViewModel : ConsoleViewModelBase
{
    private readonly ObservableCollection<ConsoleViewModelBase> _consoles;
    private readonly Func<bool, Task> _scanAll;
    private readonly Action _cancelAll;
    private bool _pending;

    /// <param name="scanAll">Scans every console (full rescan when true).</param>
    /// <param name="cancelAll">Stops that scan and every console's own scan.</param>
    public LibraryViewModel(ObservableCollection<ConsoleViewModelBase> consoles, Func<bool, Task> scanAll, ImageCache? images,
        Action? cancelAll = null)
        : base("All consoles", images)
    {
        _consoles = consoles;
        _scanAll = scanAll;
        _cancelAll = cancelAll ?? (() =>
        {
            foreach (var c in consoles) c.CancelScan();
        });
        Describe(new ConsoleDescriptor(typeof(GamingConsole), "All", Strings.Library_AllConsoles, "", "ALL"));
        // Kept alive by the collection's event.
        _ = new ItemSubscriptions<ConsoleViewModelBase>(consoles, OnConsoleChanged, Schedule);
        Rebuild();
    }

    // The rows belong to the console pages: their group keys are kept per page.
    protected override bool OwnsRows => false;

    private void OnConsoleChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RomCount) or nameof(Roms)) Schedule();
        if (e.PropertyName == nameof(IsLoading)) IsLoading = _consoles.Any(c => c.IsLoading);
    }

    private void Schedule()
    {
        if (_pending) return;
        _pending = true;
        Dispatcher.UIThread.Post(Rebuild, DispatcherPriority.Background);
    }

    /// <summary>Re-collects the console pages' rows (one refresh; the selected rom stays selected).</summary>
    public void Rebuild()
    {
        _pending = false;
        SetRows([.. _consoles.SelectMany(c => c.Roms)]);
        StatusMessage = string.Format(Strings.Library_ROMsInConsoles, Roms.Count, _consoles.Count);
    }

    private ConsoleViewModelBase? Owner(RomViewModel row) => _consoles.FirstOrDefault(c => c.ConsoleName == row.Console);

    protected override ConsoleViewModelBase OwnerOf(RomViewModel row) => Owner(row) ?? this;

    protected override Task LoadAsync(bool fullRescan) => _scanAll(fullRescan);

    /// <summary>Stops the all-consoles scan and every console's own scan.</summary>
    public override void CancelScan() => _cancelAll();

    public override void RemoveRows(IReadOnlyCollection<RomViewModel> rows)
    {
        foreach (var group in rows.GroupBy(Owner))
        {
            if (group.Key is { } owner) owner.RemoveRows([.. group]);
            else base.RemoveRows([.. group]);
        }
    }

    public override void ReplaceRow(RomViewModel row) => Owner(row)?.ReplaceRow(row);

    public override IReadOnlyList<string> DefaultColumns => ["Console", "Title", "TitleID", "RomType", "Region"];

    public override IReadOnlyList<(string PropName, string Header, bool UsesDictionaryLookup)> GetColumnDescriptors() =>
    [
        ("Console", "Console", false),
        ("TitleID", "Title ID", false),
        ("Title", "Title", false),
        ("RomType", "Type", false),
        ("Region", "Region", false),
        ("Version", "Version", false),
        ("FileName", "File Name", true),
        ("Size", "Size", true),
        ("Publisher", "Publisher", true),
        ("File Path", "File Path", true),
    ];

    // Console-specific actions only apply when the whole selection is from one console.
    public override IEnumerable<IConsoleRomAction> GetContextActionsForSelection(IEnumerable<Rom> selectedRoms)
    {
        var roms = selectedRoms.ToList();
        var selected = roms.ToHashSet(ReferenceEqualityComparer.Instance);
        var owners = Roms.Where(r => selected.Contains(r.RomSource)).Select(Owner).Distinct().ToList();
        return owners is [{ } owner] ? owner.GetContextActionsForSelection(roms) : [];
    }

    public override IReadOnlyList<ConsoleRequirement> GetAllRequirements() => [];
}
