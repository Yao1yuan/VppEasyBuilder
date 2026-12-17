using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace VppEasyBuilder;

/// <summary>
/// Interaction logic for App.xaml. Installs process-wide exception handlers so that failures
/// inside the hosted Cognex WinForms editor/display controls (which raise COM errors such as
/// CogDisplay.ClearImage8GreyColorMap → 0x80004005 when their record image changes) are logged
/// and swallowed instead of tearing down the whole application.
/// </summary>
public partial class App : Application
{
    /// <summary>Set by MainWindow so global handlers can surface errors in the chat log.</summary>
    internal static Action<string> UiLog;

    protected override void OnStartup(StartupEventArgs e)
    {
        // FIRST, before any Cognex type is touched: bind Cognex.* to whatever VisionPro version is
        // installed on this machine (not only the exact version we compiled against).
        CognexAssemblyResolver.Install();

        // Must be set before any WinForms control is realized: route WndProc exceptions to us.
        try
        {
            WinForms.Application.SetUnhandledExceptionMode(WinForms.UnhandledExceptionMode.CatchException);
        }
        catch { /* already set / a control already exists — ignore */ }

        WinForms.Application.ThreadException += (s, ev) => Report("WinForms", ev.Exception);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (s, ev) => Report("Fatal", ev.ExceptionObject as Exception);

        base.OnStartup(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Report("UI", e.Exception);
        e.Handled = true; // keep the app alive
    }

    private static void Report(string source, Exception ex)
    {
        if (ex == null) return;
        string line = $"[{source} Error] {ex.GetType().Name}: {ex.Message}";

        // Always persist; the UI may not be up yet (or may be the thing that failed).
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VppCopilot", "logs");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {line}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch { /* best effort */ }

        try { UiLog?.Invoke(line); } catch { }
    }
}
