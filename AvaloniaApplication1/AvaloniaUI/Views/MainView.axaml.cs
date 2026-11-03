using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;

namespace AvaloniaUI.Views;

public partial class MainView : UserControl
{
    public MainView()
    {
        AvaloniaXamlLoader.Load(this);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, OnDrop);
        KeyBindings.Add(new KeyBinding
        {
            Gesture = new KeyGesture(Key.F, KeyModifiers.Control),
            Command = new RelayCommand(() => this.GetVisualDescendants().OfType<ConsoleView>().FirstOrDefault()?.FocusSearch()),
        });
    }

    // Dropped folders become ROM folders; a dropped file adds the folder it is in.
    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is not MainViewModel vm || e.DataTransfer.TryGetFiles() is not { } items) return;
        var folders = items
            .Select(i => i.TryGetLocalPath())
            .OfType<string>()
            .Select(p => Directory.Exists(p) ? p : Path.GetDirectoryName(p))
            .OfType<string>()
            .Distinct(FileUtils.PathComparer)
            .ToList();
        try
        {
            foreach (var folder in folders)
                await vm.AddLibraryFolderAsync(folder);
        }
        catch (Exception ex) { AppLog.Warn($"[Drop] {ex}"); }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is not MainViewModel vm) return;
        // Keep the log scrolled to the newest entry, once per batch, unless the user scrolled up to read.
        var list = this.FindControl<ListBox>("LogList")!;
        if (_logVm is not null) _logVm.LinesAppended -= _scrollLog;
        _logVm = vm.Log;
        _scrollLog = () =>
        {
            if (vm.Log.Lines.Count > 0 && IsAtBottom(list)) list.ScrollIntoView(vm.Log.Lines.Count - 1);
        };
        vm.Log.LinesAppended += _scrollLog;
    }

    private LogViewModel? _logVm;
    private Action? _scrollLog;

    // Within a couple of lines of the end (or nothing to scroll yet).
    private static bool IsAtBottom(ListBox list) =>
        list.Scroll is not { } scroll || scroll.Extent.Height - scroll.Offset.Y - scroll.Viewport.Height < 40;
}
