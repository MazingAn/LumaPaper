using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using WinRT;

namespace LumaPaper.App;

public static class Program
{
    internal static EventWaitHandle? Activation { get; private set; }

    [STAThread]
    public static void Main()
    {
        using var activation = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\LumaPaper.Show");
        using var mutex = new Mutex(true, @"Local\LumaPaper.Instance", out bool first);
        if (!first)
        {
            activation.Set();
            return;
        }

        Activation = activation;
        try
        {
            ComWrappersSupport.InitializeComWrappers();
            Application.Start(args =>
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new App();
            });
        }
        finally
        {
            Activation = null;
            mutex.ReleaseMutex();
        }
    }
}
