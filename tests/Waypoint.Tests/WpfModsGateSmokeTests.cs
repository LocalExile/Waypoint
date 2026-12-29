using System.Windows;
using Waypoint;

namespace Waypoint.Tests;

public sealed class WpfModsGateSmokeTests
{
    [Fact]
    public void ModsTab_and_BugReportsTab_xaml_instantiate_with_Shell_resources()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                EnsureShellResources();
                var modsTab = new ModsTab();
                Assert.NotNull(modsTab);
                var bugReportsTab = new BugReportsTab();
                Assert.NotNull(bugReportsTab);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }

    static void EnsureShellResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        bool hasShell = app.Resources.MergedDictionaries.Any(
            d => d.Source?.OriginalString.EndsWith("Shell.xaml", StringComparison.OrdinalIgnoreCase) == true);
        if (!hasShell)
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Waypoint;component/Shell.xaml", UriKind.Absolute),
            });
        }
    }
}
