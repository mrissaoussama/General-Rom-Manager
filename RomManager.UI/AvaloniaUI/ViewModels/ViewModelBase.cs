namespace AvaloniaUI.ViewModels;

public abstract class ViewModelBase : ObservableObject
{
    /// <summary>Dialogs and pickers; tests swap <see cref="DialogService.Current"/>.</summary>
    protected static IDialogService Dialogs => DialogService.Current;

    /// <summary>
    /// Runs a command body that touches files or services: an exception is logged and reported through
    /// <see cref="OnCommandFailed"/> instead of reaching the dispatcher (CommunityToolkit rethrows there, which
    /// would close the app). Cancellation is not an error.
    /// </summary>
    protected async Task GuardAsync(Func<Task> body, string context)
    {
        try { await body(); }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Error($"[{context}] failed: {ex.Message}", ex);
            OnCommandFailed(ex);
        }
    }

    /// <summary>Shows a failed command's error; pages override it to use their status line too.</summary>
    protected virtual void OnCommandFailed(Exception ex) => ShowError(ex);

    protected static void ShowError(Exception ex) => Dispatcher.UIThread.Post(async () =>
    {
        try
        {
            await Dialogs.ShowAsync(new ConfirmDialogViewModel(Strings.App_ErrorTitle,
                string.Format(Strings.App_ErrorMessage, ex.Message), Strings.Console_Close, showCancel: false));
        }
        catch (Exception dialogError) { AppLog.Warn($"Cannot show the error dialog: {dialogError.Message}"); }
    });
}
