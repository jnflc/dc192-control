using System;
using System.Linq;
using System.Threading;
using Dc192Control.Core;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Dc192Control;

public static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args.Contains("--mcp"))
        {
            McpStdio.RunAsync(() => { var s = AppSettings.Load(); return (s.McpEnabled, s.McpPort, s.McpToken); }).GetAwaiter().GetResult();
            return;
        }
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
    }
}
