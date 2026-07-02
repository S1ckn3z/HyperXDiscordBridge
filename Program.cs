namespace HyperXDiscordBridge;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var mutex = new Mutex(true, "HyperXDiscordBridge_SingleInstance", out bool createdNew);
        if (!createdNew)
        {
            return; // läuft bereits
        }

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetHighDpiMode(HighDpiMode.SystemAware);

        Log.Info("=== HyperXDiscordBridge gestartet ===");
        Application.Run(new TrayAppContext());
    }
}
