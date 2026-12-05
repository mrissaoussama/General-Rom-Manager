namespace AvaloniaUI.Utils;

/// <summary>
/// Last line of defence: exceptions that reach the dispatcher (a command that threw, an async-void handler) are
/// logged and shown instead of closing the app; unobserved task and AppDomain exceptions are logged.
/// </summary>
public static class ErrorHandling
{
    private static bool _installed;
    private static bool _dialogOpen;

    /// <summary>Hooks the dispatcher, the task scheduler and the AppDomain. Safe to call more than once.</summary>
    public static void Install()
    {
        if (_installed) return;
        _installed = true;
        Dispatcher.UIThread.UnhandledException += OnDispatcherException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainException;
    }

    public static void Uninstall()
    {
        if (!_installed) return;
        _installed = false;
        Dispatcher.UIThread.UnhandledException -= OnDispatcherException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainException;
    }

    private static void OnDispatcherException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Report(e.Exception, "UI");
        e.Handled = true;
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("Unobserved task exception", e.Exception);
        e.SetObserved();
    }

    private static void OnDomainException(object? sender, UnhandledExceptionEventArgs e) =>
        AppLog.Error($"Unhandled exception (terminating: {e.IsTerminating})", e.ExceptionObject as Exception);

    /// <summary>Logs <paramref name="ex"/> and shows it in a dialog (one at a time; later ones only go to the log).</summary>
    public static void Report(Exception ex, string context)
    {
        AppLog.Error($"[{context}] Unhandled error: {ex.Message}", ex);
        if (ex is OperationCanceledException) return;
        Dispatcher.UIThread.Post(async () =>
        {
            if (_dialogOpen) return;
            _dialogOpen = true;
            try
            {
                await DialogService.Current.ShowAsync(new ConfirmDialogViewModel(Strings.App_ErrorTitle,
                    string.Format(Strings.App_ErrorMessage, ex.Message), Strings.Console_Close, showCancel: false));
            }
            catch (Exception dialogError) { AppLog.Warn($"Cannot show the error dialog: {dialogError.Message}"); }
            finally { _dialogOpen = false; }
        });
    }
}
