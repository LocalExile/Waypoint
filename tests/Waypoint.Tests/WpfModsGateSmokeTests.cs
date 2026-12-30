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
                // Mods tab owns the master Mods toggle & gate overlay, and has zero LECE maintenance/settings controls.
                Assert.NotNull(modsTab.FindName("ModsMasterToggle"));
                Assert.NotNull(modsTab.FindName("ModsGateOverlay"));
                Assert.Null(modsTab.FindName("NativeModsGroup"));
                Assert.Null(modsTab.FindName("NativeModsAdvancedExpander"));
                Assert.Null(modsTab.FindName("NativeModsGitHubButton"));
                Assert.Null(modsTab.FindName("NativeModsProxyMode"));
                Assert.Null(modsTab.FindName("NativeModsImportMode"));
                Assert.Null(modsTab.FindName("NativeModsVerifyButton"));

                // Settings tab owns LECE maintenance & load mode, with NO standalone "Enable LECE" checkbox.
                var settingsTab = new SettingsTab();
                Assert.NotNull(settingsTab);
                Assert.NotNull(settingsTab.FindName("NativeModsGroup"));
                Assert.NotNull(settingsTab.FindName("NativeModsGitHubButton"));
                Assert.NotNull(settingsTab.FindName("NativeModsDisabledHint"));
                Assert.NotNull(settingsTab.FindName("NativeModsAdvancedExpander"));
                Assert.NotNull(settingsTab.FindName("NativeModsProxyMode"));
                Assert.NotNull(settingsTab.FindName("NativeModsImportMode"));
                Assert.NotNull(settingsTab.FindName("NativeModsZipButton"));
                Assert.NotNull(settingsTab.FindName("NativeModsFolderButton"));
                Assert.NotNull(settingsTab.FindName("NativeModsVerifyButton"));
                Assert.Null(settingsTab.FindName("NativeModsEnabled"));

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
