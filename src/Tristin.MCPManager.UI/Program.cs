using Avalonia;
using System;
using System.Threading;
using System.Text.Json;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Tristin.MCPManager.UI;

sealed class Program
{
    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(uint processId);

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] != "--background")
        {
            if (!Console.IsOutputRedirected)
                AttachConsole(uint.MaxValue);
            Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
            if (args[0] is "--help" or "help" or "-h")
            {
                Console.WriteLine("unity-hub list | status <project> | connect <project|--all> | disconnect <project|--all>");
                Console.WriteLine("Use the exact project name, full path, or Unity PID. Output is JSON.");
                return 0;
            }
            if (args is not ["list"] && args is not ["connect" or "disconnect" or "status", _])
            {
                Console.WriteLine(JsonSerializer.Serialize(new HubResult(false, Error: "Invalid arguments. Run unity-hub --help."), HubControl.Json));
                return 2;
            }
            var request = new HubRequest(args[0], args.Length == 2 ? args[1] : null);
            var result = HubControl.SendAsync(request).GetAwaiter().GetResult();
            Console.WriteLine(JsonSerializer.Serialize(result, HubControl.Json));
            return result.Ok ? 0 : 1;
        }

        // A second Hub must never recover the running Hub's package transactions.
        using var instance = new Mutex(true, "Tristin.UnityMCPHub", out var first);
        if (first)
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();
}
