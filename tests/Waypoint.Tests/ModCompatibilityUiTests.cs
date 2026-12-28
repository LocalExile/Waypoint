namespace Waypoint.Tests;

public sealed class ModCompatibilityUiTests
{
    private static ModLoadoutCheckReport MakeReport(params ModCheckFinding[] findings) =>
        new(
            LoadoutKey: "key",
            CheckedUtc: DateTime.UtcNow,
            Findings: findings,
            GatewayDryRunAvailable: false,
            GatewayDryRunRan: false);

    private static ModEntry MakeEntry(string id, bool enabled = true) =>
        new(
            Id: id,
            Version: "1.0.0",
            Kind: "feature",
            Depends: [],
            Enabled: enabled,
            Status: "Not checked",
            Detail: "",
            Folder: "",
            Project: "",
            Fingerprint: "fp",
            Name: id);

    [Fact]
    public void LoadoutCompatibility_idle_when_no_report_and_not_checking()
    {
        var view = ModsText.LoadoutCompatibility(report: null, isChecking: false, hasEnabledMods: true);

        Assert.Equal(LoadoutCompatState.Idle, view.State);
        Assert.False(view.ShowBadge);
        Assert.False(view.CanExpand);
        Assert.Equal("", view.DetailsText);
    }

    [Fact]
    public void LoadoutCompatibility_checking_preserves_prior_findings_while_tier2_runs()
    {
        var checkingFresh = ModsText.LoadoutCompatibility(report: null, isChecking: true, hasEnabledMods: true);
        Assert.Equal(LoadoutCompatState.Checking, checkingFresh.State);
        Assert.False(checkingFresh.ShowBadge);
        Assert.False(checkingFresh.CanExpand);

        var tier1 = MakeReport(new ModCheckFinding(
            "mod-a", ModCheckSeverity.Warning, ModCheckCategory.CrossModConflict,
            "OVERLAP_MOD", "Overlaps with mod-b"));
        var checkingTier2 = ModsText.LoadoutCompatibility(tier1, isChecking: true, hasEnabledMods: true);
        Assert.Equal(LoadoutCompatState.Checking, checkingTier2.State);
        Assert.True(checkingTier2.ShowBadge);
        Assert.Equal(L.Text("Warnings: {0}", 1), checkingTier2.BadgeText);
        Assert.Equal(ModsText.ModCompatibilityBadge(tier1.Findings), checkingTier2.BadgeText);
        Assert.True(checkingTier2.CanExpand);
        Assert.StartsWith(checkingTier2.BadgeText, checkingTier2.DetailsText);
        Assert.Contains("OVERLAP_MOD", checkingTier2.DetailsText);
    }

    [Fact]
    public void LoadoutCompatibility_clean_reflects_enabled_mods_and_info_findings()
    {
        var cleanEnabled = ModsText.LoadoutCompatibility(MakeReport(), isChecking: false, hasEnabledMods: true);
        Assert.Equal(LoadoutCompatState.Clean, cleanEnabled.State);
        Assert.Contains("compatible", cleanEnabled.Headline, StringComparison.OrdinalIgnoreCase);
        Assert.False(cleanEnabled.ShowBadge);
        Assert.False(cleanEnabled.CanExpand);

        var cleanNone = ModsText.LoadoutCompatibility(MakeReport(), isChecking: false, hasEnabledMods: false);
        Assert.Equal(LoadoutCompatState.Clean, cleanNone.State);
        Assert.NotEqual(cleanEnabled.Headline, cleanNone.Headline);

        var withInfo = ModsText.LoadoutCompatibility(
            MakeReport(new ModCheckFinding("mod-a", ModCheckSeverity.Info, ModCheckCategory.ScriptHost, "INFO_NOTE", "Note")),
            isChecking: false,
            hasEnabledMods: true);
        Assert.Equal(LoadoutCompatState.Clean, withInfo.State);
        Assert.False(withInfo.ShowBadge);
        Assert.True(withInfo.CanExpand);
        Assert.Contains("INFO_NOTE", withInfo.DetailsText);
    }

    [Fact]
    public void LoadoutCompatibility_warning_and_error_states_format_badge_and_details()
    {
        var warnReport = MakeReport(new ModCheckFinding(
            "mod-a", ModCheckSeverity.Warning, ModCheckCategory.ClientBuild,
            "CLIENT_VERSION_MISMATCH", "Client mismatch", "Expected 3.25"));
        var warnView = ModsText.LoadoutCompatibility(warnReport, isChecking: false, hasEnabledMods: true);
        Assert.Equal(LoadoutCompatState.Warning, warnView.State);
        Assert.True(warnView.ShowBadge);
        Assert.Equal(L.Text("Warnings: {0}", 1), warnView.BadgeText);
        Assert.Equal(ModsText.ModCompatibilityBadge(warnReport.Findings), warnView.BadgeText);
        Assert.True(warnView.CanExpand);
        Assert.StartsWith(warnView.BadgeText, warnView.DetailsText);
        Assert.Contains("CLIENT_VERSION_MISMATCH", warnView.DetailsText);

        var errReport = MakeReport(
            new ModCheckFinding("mod-a", ModCheckSeverity.Error, ModCheckCategory.ServerAbi, "ABI_MISSING_TYPE", "Missing type Foo"),
            new ModCheckFinding("mod-b", ModCheckSeverity.Warning, ModCheckCategory.CrossModConflict, "OVERLAP_MOD", "Overlap"));
        var errView = ModsText.LoadoutCompatibility(errReport, isChecking: false, hasEnabledMods: true);
        Assert.Equal(LoadoutCompatState.Error, errView.State);
        Assert.True(errView.ShowBadge);
        Assert.Equal(L.Text("Errors: {0}, Warnings: {1}", 1, 1), errView.BadgeText);
        Assert.Equal(ModsText.ModCompatibilityBadge(errReport.Findings), errView.BadgeText);
        Assert.True(errView.CanExpand);
        Assert.StartsWith(errView.BadgeText, errView.DetailsText);
        Assert.Contains("ABI_MISSING_TYPE", errView.DetailsText);
        Assert.Contains("OVERLAP_MOD", errView.DetailsText);
    }

    [Fact]
    public void InstalledRow_surfaces_per_mod_compatibility_badge_line_and_tooltip()
    {
        var cleanRow = new InstalledRow(MakeEntry("clean"), Offer: null);
        Assert.False(cleanRow.HasCompatibilityIssues);
        Assert.False(cleanRow.HasCompatibilityErrors);
        Assert.False(cleanRow.HasCompatibilityWarnings);
        Assert.Equal("", cleanRow.CompatibilityBadgeText);
        Assert.Equal("", cleanRow.CompatibilityLine);
        Assert.Null(cleanRow.CompatibilityTip);

        var infoOnlyRow = new InstalledRow(MakeEntry("info"), Offer: null)
        {
            CompatibilityFindings =
            [
                new ModCheckFinding("info", ModCheckSeverity.Info, ModCheckCategory.ScriptHost, "INFO", "Informational")
            ],
        };
        Assert.False(infoOnlyRow.HasCompatibilityIssues);
        Assert.Null(infoOnlyRow.CompatibilityTip);

        var warnRow = new InstalledRow(MakeEntry("warn"), Offer: null)
        {
            CompatibilityFindings =
            [
                new ModCheckFinding("warn", ModCheckSeverity.Warning, ModCheckCategory.CrossModConflict, "OVERLAP_MOD", "Overlaps with mod-x")
            ],
        };
        Assert.True(warnRow.HasCompatibilityIssues);
        Assert.False(warnRow.HasCompatibilityErrors);
        Assert.True(warnRow.HasCompatibilityWarnings);
        Assert.Equal("Warnings: 1", warnRow.CompatibilityBadgeText);
        Assert.Equal("Overlaps with mod-x", warnRow.CompatibilityLine);
        Assert.Contains("[Warning] [OVERLAP_MOD] Overlaps with mod-x", warnRow.CompatibilityTip);

        var errRow = new InstalledRow(MakeEntry("broken"), Offer: null)
        {
            CompatibilityFindings =
            [
                new ModCheckFinding("broken", ModCheckSeverity.Warning, ModCheckCategory.ClientBuild, "WARN_1", "Minor warning"),
                new ModCheckFinding("broken", ModCheckSeverity.Error, ModCheckCategory.ServerAbi, "ABI_MISSING_MEMBER", "Missing method Bar", "Referenced by broken.dll"),
            ],
        };
        Assert.True(errRow.HasCompatibilityIssues);
        Assert.True(errRow.HasCompatibilityErrors);
        Assert.False(errRow.HasCompatibilityWarnings);
        Assert.Equal("Errors: 1, Warnings: 1", errRow.CompatibilityBadgeText);
        Assert.Contains("Missing method Bar", errRow.CompatibilityLine);
        Assert.Contains("+1 more", errRow.CompatibilityLine);
        Assert.Contains("[Error] [ABI_MISSING_MEMBER] Missing method Bar", errRow.CompatibilityTip);
        Assert.Contains("Referenced by broken.dll", errRow.CompatibilityTip);
    }

    [Fact]
    public void LoadoutCompatibility_top_bar_badge_uses_localized_catalog_entries()
    {
        var pluralReport = MakeReport(
            new ModCheckFinding("mod-a", ModCheckSeverity.Error, ModCheckCategory.ServerAbi, "E1", "Err 1"),
            new ModCheckFinding("mod-b", ModCheckSeverity.Error, ModCheckCategory.ServerAbi, "E2", "Err 2"),
            new ModCheckFinding("mod-c", ModCheckSeverity.Warning, ModCheckCategory.ClientBuild, "W1", "Warn 1"),
            new ModCheckFinding("mod-d", ModCheckSeverity.Warning, ModCheckCategory.ClientBuild, "W2", "Warn 2"));

        var errorView = ModsText.LoadoutCompatibility(pluralReport, isChecking: false, hasEnabledMods: true);
        var checkingView = ModsText.LoadoutCompatibility(pluralReport, isChecking: true, hasEnabledMods: true);
        string expected = ModsText.ModCompatibilityBadge(pluralReport.Findings);

        Assert.Equal(expected, errorView.BadgeText);
        Assert.Equal(expected, checkingView.BadgeText);
        Assert.Equal(L.Text("Errors: {0}, Warnings: {1}", 2, 2), errorView.BadgeText);
        Assert.StartsWith(expected, errorView.DetailsText);

        var infoReport = MakeReport(
            new ModCheckFinding("mod-a", ModCheckSeverity.Info, ModCheckCategory.ScriptHost, "INFO_1", "Info note"));
        var infoView = ModsText.LoadoutCompatibility(infoReport, isChecking: false, hasEnabledMods: true);
        Assert.StartsWith(L.Text("All compatibility checks passed."), infoView.DetailsText);

        // Verify satellite catalogs provide localized entries for all badge and details tokens without mutating global L.Current.
        var rm = new System.Resources.ResourceManager("Launcher.Core.Resources.Strings", typeof(L).Assembly);
        foreach (string lang in new[] { "ru", "zh-CN" })
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(lang);
            foreach (string token in new[] { "Errors: {0}", "Warnings: {0}", "Errors: {0}, Warnings: {1}", "All compatibility checks passed." })
            {
                string? localized = rm.GetString(L.ResourceKey(token), culture);
                Assert.False(string.IsNullOrWhiteSpace(localized), $"Missing {lang} resource for '{token}'");
            }
        }
    }
}
