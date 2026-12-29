using System.Globalization;
using System.Windows;
using System.Windows.Threading;

namespace TelegramMediaRecovery.Desktop.Tests;

internal static class Wpf
{
    private static readonly Dispatcher Ui = Start();
    public static Task Run(Func<Task> action) => Ui.InvokeAsync(action).Task.Unwrap();
    private static Dispatcher Start()
    {
        using var ready = new ManualResetEventSlim();
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("/TelegramMediaRecovery;component/Themes/Controls.xaml", UriKind.Relative),
            });
            dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            ready.Set();
            Dispatcher.Run();
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();
        return dispatcher!;
    }
}
