using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;

namespace ZavaDiscoveryCoach;

internal static class Program
{
    internal const string AppId = "ReferenceArchitecture.Zava.DiscoveryCoach";
    internal static bool Rehearsal { get; private set; } = true;
    internal static bool Smoke { get; private set; }
    internal static string? Profile { get; private set; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--mock-d365-server", StringComparer.OrdinalIgnoreCase))
        {
            if (args.Length != 1)
            {
                Console.Error.WriteLine("--mock-d365-server must be used alone.");
                Environment.ExitCode = 1;
                return;
            }
            Crm.MockD365Server.RunAsync().GetAwaiter().GetResult();
            return;
        }
        if (args.Any(value => value.Equals("--diagnostics", StringComparison.OrdinalIgnoreCase)
            || value.Equals("--list-profiles", StringComparison.OrdinalIgnoreCase) || value.Equals("--live-test", StringComparison.OrdinalIgnoreCase)
            || value.Equals("--replay", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Headless.RunAsync(args).GetAwaiter().GetResult();
            return;
        }
        Smoke = args.Contains("--smoke", StringComparer.OrdinalIgnoreCase);
        Rehearsal = Smoke || !args.Contains("--live", StringComparer.OrdinalIgnoreCase)
            || args.Contains("--rehearsal", StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index + 1 < args.Length; index++)
            if (string.Equals(args[index], "--profile", StringComparison.OrdinalIgnoreCase)) Profile = args[index + 1];
        using var instance = new Mutex(true, @"Local\ZavaDiscoveryCoach." + (Smoke ? "Smoke" : Rehearsal ? "Rehearsal" : "Live"), out var first);
        if (!first)
        {
            foreach (var process in Process.GetProcessesByName("Zava.DiscoveryCoach"))
            {
                using (process)
                    if (process.Id != Environment.ProcessId && process.MainWindowHandle != IntPtr.Zero
                        && process.MainWindowTitle.Contains(Smoke ? "(Smoke)" : Rehearsal ? "(Rehearsal)" : "(Live)", StringComparison.Ordinal))
                    { SetForegroundWindow(process.MainWindowHandle); break; }
            }
            return;
        }
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID(AppId));
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject.ToString() ?? "Unhandled failure");
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception.ToString()); e.SetObserved(); };
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(parameters =>
        {
            SynchronizationContext.SetSynchronizationContext(new Microsoft.UI.Dispatching.DispatcherQueueSynchronizationContext(
                Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()));
            _ = new CoachApplication();
        });
    }

    internal static void Log(string message)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZavaDiscoveryCoach");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "native-error.log"), $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Trace.TraceError(e.Message); }
    }
}

public sealed partial class CoachApplication : Application
{
    private MainWindow? _window;

    public CoachApplication()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Program.Log(e.Exception.ToString());
            e.Handled = true;
            _window?.ShowError(e.Message);
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _window = new MainWindow();
        _window.Activate();
    }
}
