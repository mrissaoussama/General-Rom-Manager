using Avalonia.Threading;
using AvaloniaUI.Utils;
using AvaloniaUI.ViewModels;
using AwesomeAssertions;
using RomManagerShared.Base;
using RomManagerShared.Interfaces;

namespace RomManagerTests;

/// <summary>E1: an exception that reaches the dispatcher is logged and shown, not fatal.</summary>
[Collection(nameof(DialogServiceTests))] // swaps the static DialogService.Current
public sealed class ErrorHandlingTests
{
    private sealed class RecordingDialogs : IDialogService
    {
        public List<string> Shown { get; } = [];
        public Task<bool> ShowAsync(DialogViewModel dialog)
        {
            Shown.Add(dialog is ConfirmDialogViewModel c ? $"{c.Title}: {c.Message}" : dialog.Title);
            return Task.FromResult(false);
        }
        public Task<bool> ConfirmAsync(string title, string message, string? confirmText = null) => Task.FromResult(false);
        public Task<bool> PreviewAsync(string title, string summary, IEnumerable<string> lines, string confirmText, bool showCancel = true) =>
            throw new IOException("Access to the path is denied.");
        public Task ShowPropertiesAsync(RomViewModel rom, RomManagerShared.Utils.ImageCache? images = null, Action<Rom>? navigate = null) => Task.CompletedTask;
        public Task<ConsoleDescriptor?> ChooseConsoleAsync(string folder, IReadOnlyList<ConsoleDescriptor> consoles, ConsoleDescriptor? guess, string detail) =>
            Task.FromResult<ConsoleDescriptor?>(null);
        public Task<string?> AskRenameTemplateAsync(IReadOnlyList<Rom> roms, IEnumerable<string> consoleProperties, string consoleName, string template) =>
            Task.FromResult<string?>(null);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<string?> PickFileAsync(string title, string filterName, params string[] extensions) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickFilesAsync(string title) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickSaveFileAsync(string title, string suggestedName, params (string Name, string Extension)[] types) =>
            Task.FromResult<string?>(null);
    }

    private sealed class TestConsoleViewModel() : ConsoleViewModelBase("Test", null)
    {
        public void Show(params Rom[] roms) => ShowRoms(roms);
        protected override Task LoadAsync(bool fullRescan) => Task.CompletedTask;
        public override IReadOnlyList<(string PropName, string Header, bool UsesDictionaryLookup)> GetColumnDescriptors() => [];
        public override IEnumerable<IConsoleRomAction> GetContextActionsForSelection(IEnumerable<Rom> selectedRoms) => [];
        public override IReadOnlyList<ConsoleRequirement> GetAllRequirements() => [];
    }

    [Fact]
    public Task DispatcherExceptions_AreMarkedHandledAndShown() => HeadlessSession.Instance.Dispatch(() =>
    {
        var previous = DialogService.Current;
        var dialogs = new RecordingDialogs();
        DialogService.Current = dialogs;
        ErrorHandling.Install();
        try
        {
            Dispatcher.UIThread.Post(() => throw new InvalidOperationException("boom"));
            var run = () => Dispatcher.UIThread.RunJobs();
            run.Should().NotThrow("the handler marks the exception handled");
            Dispatcher.UIThread.RunJobs(); // the error dialog is posted

            dialogs.Shown.Should().ContainSingle().Which.Should().Contain("boom");
        }
        finally
        {
            ErrorHandling.Uninstall();
            DialogService.Current = previous;
        }
    }, TestContext.Current.CancellationToken);

    // A command whose I/O throws (here: the dry-run preview) reports the error instead of rethrowing.
    [Fact]
    public async Task FailingCommand_SetsTheStatusInsteadOfThrowing()
    {
        var previous = DialogService.Current;
        DialogService.Current = new RecordingDialogs();
        try
        {
            var vm = new TestConsoleViewModel();
            vm.Unrecognized = [new RomManagerShared.Base.Library.UnrecognizedFile(Path.Combine(Path.GetTempPath(), "x.bin"), "test")];

            var act = () => vm.ShowUnrecognizedCommand.ExecuteAsync(null);

            await act.Should().NotThrowAsync();
            vm.StatusMessage.Should().Contain("Access to the path is denied.");
        }
        finally { DialogService.Current = previous; }
    }
}
