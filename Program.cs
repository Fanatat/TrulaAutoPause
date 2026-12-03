namespace TrulaAutoPause;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        using var instance = new Mutex(true, @"Local\TrulaAutoPause.91ecbb7d-bf5d-4c89-8981-648cdcda6451", out bool firstInstance);
        if (!firstInstance)
            return;

        ApplicationConfiguration.Initialize();
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        using var tray = new TrayApplication(showSettings: !args.Contains("--tray", StringComparer.OrdinalIgnoreCase));
        Application.Run(tray);
    }
}
