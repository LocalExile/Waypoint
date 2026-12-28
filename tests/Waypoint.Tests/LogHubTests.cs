using System.Collections.Concurrent;
using Waypoint;

namespace Waypoint.Tests;

public class LogHubTests
{
    [Fact]
    public void ClearAll_clears_lines_and_error_counts_across_all_sources()
    {
        using var hub = new LogHub(startPolling: false);
        Assert.False(hub.HasAnyLines());

        hub.Write("launcher started", Severity.Info);
        hub.Write("launcher failure", Severity.Error);

        var gateway = hub.Sources.First(s => s.Name == "Gateway");
        hub.Append(gateway, [new LogLine(gateway.Name, "gateway error", Severity.Error, DateTime.Now)]);

        var auth = hub.Sources.First(s => s.Name == "Auth");
        hub.Append(auth, [new LogLine(auth.Name, "auth info", Severity.Info, DateTime.Now)]);

        Assert.True(hub.HasAnyLines());
        Assert.NotEmpty(hub.Snapshot(hub.Launcher));
        Assert.NotEmpty(hub.Snapshot(hub.AllErrors));
        Assert.Equal(1, hub.Launcher.Errors);
        Assert.Equal(2, hub.AllErrors.Errors);
        Assert.Single(hub.Snapshot(gateway));
        Assert.Equal(1, gateway.Errors);
        Assert.Single(hub.Snapshot(auth));

        hub.ClearAll();

        Assert.False(hub.HasAnyLines());
        foreach (var source in hub.Sources)
        {
            Assert.Empty(hub.Snapshot(source));
            Assert.Equal(0, source.Errors);
        }
    }

    [Fact]
    public void Write_continues_cleanly_after_ClearAll()
    {
        using var hub = new LogHub(startPolling: false);
        hub.Write("before", Severity.Error);
        hub.ClearAll();
        Assert.False(hub.HasAnyLines());

        hub.Write("after info", Severity.Info);
        hub.Write("after error", Severity.Error);

        Assert.True(hub.HasAnyLines());
        Assert.Equal(["after info", "after error"], hub.Snapshot(hub.Launcher).Select(l => l.Text));
        Assert.Equal(1, hub.Launcher.Errors);
        Assert.Equal(["after error"], hub.Snapshot(hub.AllErrors).Select(l => l.Text));
        Assert.Equal(1, hub.AllErrors.Errors);
    }

    [Fact]
    public void ClearAll_when_already_empty_keeps_sources_empty_and_increments_ClearVersion()
    {
        using var hub = new LogHub(startPolling: false);
        var versionsBefore = hub.Sources.ToDictionary(s => s, s => s.ClearVersion);

        Assert.False(hub.HasAnyLines());
        hub.ClearAll();
        Assert.False(hub.HasAnyLines());

        foreach (var source in hub.Sources)
        {
            Assert.Empty(hub.Snapshot(source));
            Assert.Equal(0, source.Errors);
            Assert.Equal(versionsBefore[source] + 1, source.ClearVersion);
        }
    }

    [Fact]
    public void ClearAll_clears_error_count_even_when_lines_are_empty()
    {
        using var hub = new LogHub(startPolling: false);
        var gateway = hub.Sources.First(s => s.Name == "Gateway");
        hub.SetErrors(gateway, 3);

        Assert.Empty(hub.Snapshot(gateway));
        Assert.True(hub.HasAnyLines());

        hub.ClearAll();

        Assert.False(hub.HasAnyLines());
        Assert.Equal(0, gateway.Errors);
    }

    [Fact]
    public void ClearVersion_increments_on_Clear_and_ClearAll()
    {
        using var hub = new LogHub(startPolling: false);
        var captured = new ConcurrentQueue<(LogSource Source, long ClearVersion)>();
        hub.Appended += (source, _, _) => captured.Enqueue((source, source.ClearVersion));

        var gateway = hub.Sources.First(s => s.Name == "Gateway");
        var gatewayVersionBefore = gateway.ClearVersion;

        hub.Write("before single clear", Severity.Error);
        var beforeSingle = captured.Last(c => c.Source == hub.Launcher).ClearVersion;
        Assert.Equal(hub.Launcher.ClearVersion, beforeSingle);

        hub.Clear(hub.Launcher);
        Assert.NotEqual(beforeSingle, hub.Launcher.ClearVersion);
        Assert.Equal(gatewayVersionBefore, gateway.ClearVersion);

        hub.Write("before clear all", Severity.Error);
        var launcherBeforeAll = captured.Last(c => c.Source == hub.Launcher).ClearVersion;
        var allErrorsBeforeAll = captured.Last(c => c.Source == hub.AllErrors).ClearVersion;
        Assert.Equal(hub.Launcher.ClearVersion, launcherBeforeAll);
        Assert.Equal(hub.AllErrors.ClearVersion, allErrorsBeforeAll);
        var versionsBeforeAll = hub.Sources.ToDictionary(s => s, s => s.ClearVersion);

        hub.ClearAll();
        foreach (var source in hub.Sources)
            Assert.Equal(versionsBeforeAll[source] + 1, source.ClearVersion);

        hub.Write("after clear all", Severity.Error);
        var launcherAfterAll = captured.Last(c => c.Source == hub.Launcher).ClearVersion;
        var allErrorsAfterAll = captured.Last(c => c.Source == hub.AllErrors).ClearVersion;
        Assert.Equal(hub.Launcher.ClearVersion, launcherAfterAll);
        Assert.Equal(hub.AllErrors.ClearVersion, allErrorsAfterAll);
    }

    [Fact]
    public void Append_with_restarted_clears_source_and_increments_ClearVersion()
    {
        using var hub = new LogHub(startPolling: false);
        var gateway = hub.Sources.First(s => s.Name == "Gateway");
        hub.Append(gateway, [new LogLine(gateway.Name, "old error", Severity.Error, DateTime.Now)]);

        var versionBefore = gateway.ClearVersion;
        hub.Append(gateway, [new LogLine(gateway.Name, "restarted info", Severity.Info, DateTime.Now)], restarted: true);

        Assert.Equal(versionBefore + 1, gateway.ClearVersion);
        Assert.Equal(["restarted info"], hub.Snapshot(gateway).Select(l => l.Text));
        Assert.Equal(0, gateway.Errors);
    }
}
