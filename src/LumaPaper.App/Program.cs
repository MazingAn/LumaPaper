using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace LumaPaper.App;

public static class Program
{
    internal static string? PipeName { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        if (!args.Contains("--client", StringComparer.OrdinalIgnoreCase)) return;
        int pipe = Array.IndexOf(args, "--pipe");
        if (pipe >= 0 && pipe + 1 < args.Length) PipeName = args[pipe + 1];
        ComWrappersSupport.InitializeComWrappers();
        Application.Start(init =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
    }
}
