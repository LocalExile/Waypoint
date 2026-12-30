using System.Net;
using System.Text;
using System.Text.Json;
using Launcher.Core.BugReports;
using Xunit;

namespace Waypoint.Tests;

public sealed class BugReportsTests : IDisposable
{
    readonly string _temp = Path.Combine(Path.GetTempPath(), "waypoint-bugreport-tests-" + Guid.NewGuid().ToString("N"));

    public BugReportsTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_temp))
                Directory.Delete(_temp, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static BugReportDocument SampleReport(string? id = null, string status = BugReportStatus.Draft, DateTimeOffset? created = null) => new()
    {
        SchemaVersion = 1,
        Id = id ?? BugReportId.Generate(created),
        CreatedUtc = created ?? new DateTimeOffset(2026, 12, 29, 1, 20, 0, TimeSpan.Zero),
        Status = status,
        Source = BugReportSource.InGame,
        Category = BugReportCategory.Gameplay,
        Summary = "Portal fails to spawn in Highgate",
        Description = "1. Enter Highgate\n2. Open portal\n3. Nothing happens",
        Environment = new BugReportEnvironment
        {
            ServerVersion = "0.1.0",
            ServerCommit = "6d258b1e",
            ClientVersion = "3.29.3d",
            Os = "Windows 11",
            ActiveMods = ["LocalExile-AtlasPack"],
        },
        Area = new BugReportArea
        {
            WorldAreaId = "2_9_town",
            WorldAreaName = "Highgate",
            AreaLevel = 60,
            Seed = 123456789,
            X = 184,
            Y = 515,
        },
        PobCode = "eNrtW1tv2zYQf_9V",
        Diagnostics = new BugReportDiagnostics
        {
            PacketHistory = "C2S_USE_SKILL -> S2C_ACTION_DENIED",
            ServerTrace = "at PortalSystem.TryOpen()",
            ExtraLogs = "gateway ok",
        },
        Submission = new BugReportSubmission(),
    };

    [Fact]
    public void SchemaRoundTrip_MatchesCoreV1JsonContract()
    {
        const string coreJson = """
            {
              "schemaVersion": 1,
              "id": "br-20261229-012000-a1b2",
              "createdUtc": "2026-12-29T01:20:00Z",
              "status": "Draft",
              "source": "in-game",
              "category": "gameplay",
              "summary": "Short one-line bug summary",
              "description": "Optional multi-line reproduction steps",
              "environment": {
                "serverVersion": "0.1.0",
                "serverCommit": "6d258b1e",
                "clientVersion": "3.29.3d",
                "os": "Windows 11",
                "activeMods": ["mod-a"]
              },
              "area": {
                "worldAreaId": "2_9_town",
                "worldAreaName": "Highgate",
                "areaLevel": 60,
                "seed": 123456789,
                "x": 184,
                "y": 515
              },
              "pobCode": "eNrt123456",
              "diagnostics": {
                "packetHistory": "pkt-1",
                "serverTrace": "trace-1",
                "extraLogs": "extra-1"
              },
              "submission": {
                "attemptedUtc": null,
                "issueNumber": null,
                "issueUrl": null,
                "lastError": null
              }
            }
            """;

        string dir = Path.Combine(_temp, "bug-reports");
        Directory.CreateDirectory(dir);
        string file = Path.Combine(dir, "br-20261229-012000-a1b2.json");
        File.WriteAllText(file, coreJson, new UTF8Encoding(false));

        var store = new BugReportStore(dir);
        var loaded = store.LoadAll();
        var doc = Assert.Single(loaded);

        Assert.Equal(1, doc.SchemaVersion);
        Assert.Equal("br-20261229-012000-a1b2", doc.Id);
        Assert.Equal(BugReportStatus.Draft, doc.Status);
        Assert.Equal(BugReportSource.InGame, doc.Source);
        Assert.Equal(BugReportCategory.Gameplay, doc.Category);
        Assert.Equal("Short one-line bug summary", doc.Summary);
        Assert.Equal("Optional multi-line reproduction steps", doc.Description);
        Assert.Equal("0.1.0", doc.Environment?.ServerVersion);
        Assert.Equal("6d258b1e", doc.Environment?.ServerCommit);
        Assert.Equal("3.29.3d", doc.Environment?.ClientVersion);
        Assert.Equal("Windows 11", doc.Environment?.Os);
        Assert.Equal(["mod-a"], doc.Environment?.ActiveMods);
        Assert.Equal("2_9_town", doc.Area?.WorldAreaId);
        Assert.Equal("Highgate", doc.Area?.WorldAreaName);
        Assert.Equal(60, doc.Area?.AreaLevel);
        Assert.Equal(123456789, doc.Area?.Seed);
        Assert.Equal(184, doc.Area?.X);
        Assert.Equal(515, doc.Area?.Y);
        Assert.Equal("eNrt123456", doc.PobCode);
        Assert.Equal("pkt-1", doc.Diagnostics?.PacketHistory);
        Assert.Equal("trace-1", doc.Diagnostics?.ServerTrace);
        Assert.Equal("extra-1", doc.Diagnostics?.ExtraLogs);

        // Save back and verify UTF-8 without BOM, LF only, and valid schema keys.
        doc.Summary = "Updated summary";
        store.Save(doc);

        byte[] rawBytes = File.ReadAllBytes(file);
        Assert.False(rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF);
        string rawText = Encoding.UTF8.GetString(rawBytes);
        Assert.DoesNotContain("\r\n", rawText);

        using var parsed = JsonDocument.Parse(rawText);
        Assert.Equal(1, parsed.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Updated summary", parsed.RootElement.GetProperty("summary").GetString());
        Assert.Equal("Highgate", parsed.RootElement.GetProperty("area").GetProperty("worldAreaName").GetString());
    }

    [Fact]
    public void Store_SaveUpdateDelete_AndRejectsInvalidIds()
    {
        var store = BugReportStore.ForRoot(_temp);
        var report = SampleReport("br-20261229-012000-0001");

        store.Save(report);
        Assert.Empty(Directory.EnumerateFiles(store.DirectoryPath, "*.tmp.*"));

        var loaded = store.Load(report.Id);
        Assert.NotNull(loaded);
        Assert.Equal(report.Summary, loaded!.Summary);

        report.Description = "Updated repro steps";
        store.Save(report);
        Assert.Equal("Updated repro steps", store.Load(report.Id)!.Description);

        Assert.True(store.Delete(report.Id));
        Assert.False(store.Delete(report.Id));
        Assert.Null(store.Load(report.Id));

        var bad = SampleReport("br-20261229-012000-0002");
        bad.Id = "../escape";
        Assert.Throws<ArgumentException>(() => store.Save(bad));
        Assert.False(store.Delete("../escape"));
    }

    [Fact]
    public void Store_EnforcesRetentionCap_PruningNonDraftsBeforeDrafts()
    {
        var store = new BugReportStore(Path.Combine(_temp, "retention"), retentionCap: 3);
        var t0 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);

        // Oldest is a Draft, followed by two Reported, then a new Draft.
        store.Save(SampleReport("br-20261229-000000-0001", BugReportStatus.Draft, t0));
        store.Save(SampleReport("br-20261229-000100-0002", BugReportStatus.Reported, t0.AddMinutes(1)));
        store.Save(SampleReport("br-20261229-000200-0003", BugReportStatus.Reported, t0.AddMinutes(2)));
        store.Save(SampleReport("br-20261229-000300-0004", BugReportStatus.Draft, t0.AddMinutes(3)));

        var remaining = store.LoadAll().Select(r => r.Id).ToHashSet();
        Assert.Equal(3, remaining.Count);
        // Oldest non-Draft (0002) should be pruned before oldest Draft (0001).
        Assert.DoesNotContain("br-20261229-000100-0002", remaining);
        Assert.Contains("br-20261229-000000-0001", remaining);
        Assert.Contains("br-20261229-000200-0003", remaining);
        Assert.Contains("br-20261229-000300-0004", remaining);
    }

    [Fact]
    public void Store_SkipsCorruptOversizedAndSymlinkFiles()
    {
        string dir = Path.Combine(_temp, "resilience");
        Directory.CreateDirectory(dir);
        var store = new BugReportStore(dir);

        // 1. Valid report
        var valid = SampleReport("br-20261229-012000-1111");
        store.Save(valid);

        // 2. Corrupt JSON
        File.WriteAllText(Path.Combine(dir, "br-20261229-012000-2222.json"), "{ not valid json", new UTF8Encoding(false));

        // 3. Oversized (> 256 KiB)
        string bigJson = "{\"schemaVersion\":1,\"id\":\"br-20261229-012000-3333\",\"summary\":\"" + new string('a', BugReportLimits.MaxFileBytes + 1024) + "\"}";
        File.WriteAllText(Path.Combine(dir, "br-20261229-012000-3333.json"), bigJson, new UTF8Encoding(false));

        // 4. Wrong schemaVersion
        File.WriteAllText(Path.Combine(dir, "br-20261229-012000-4444.json"),
            "{\"schemaVersion\":99,\"id\":\"br-20261229-012000-4444\",\"summary\":\"future\"}", new UTF8Encoding(false));

        // 5. Symlink (if OS/privileges allow creating one in temp)
        int expectedSkipped = 3;
        string outsideFile = Path.Combine(_temp, "outside-secret.json");
        var secretReport = SampleReport("br-20261229-012000-5555");
        File.WriteAllText(outsideFile, JsonSerializer.Serialize(secretReport, BugReportJson.Options), new UTF8Encoding(false));
        string linkPath = Path.Combine(dir, "br-20261229-012000-5555.json");
        bool createdSymlink = false;
        try
        {
            File.CreateSymbolicLink(linkPath, outsideFile);
            createdSymlink = true;
            expectedSkipped++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Windows without Developer Mode / admin cannot create file symlinks; directory junction test below covers reparse points.
        }

        var result = store.LoadAllWithStats();
        var loaded = Assert.Single(result.Reports);
        Assert.Equal(valid.Id, loaded.Id);
        Assert.Equal(expectedSkipped, result.SkippedCount);

        if (createdSymlink)
        {
            Assert.Null(store.Load("br-20261229-012000-5555"));
            Assert.Throws<IOException>(() => store.Save(secretReport));
        }

        // Also verify ResolveDirectory honors override.
        string customDir = Path.Combine(_temp, "custom-dir");
        Assert.Equal(Path.GetFullPath(customDir), BugReportStore.ResolveDirectory(_temp, customDir));
    }

    [Fact]
    public void Redactor_ScrubsSecretsPathsIpsEmailsAndPreservesPob()
    {
        var report = SampleReport("br-20261229-012000-aaaa");
        report.Summary = "Crash for alice@example.com from 192.168.1.42";
        report.Description =
            "token=ghp_1234567890abcdefghij1234567890\n" +
            "password=\"SuperSecret123!\"\n" +
            "Authorization: Bearer eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.signature12345\n" +
            @"Path: C:\Users\Alice\LocalExile\Client\logs and /home/alice/localexile" + "\n" +
            "IPv6 full: 2001:0db8:85a3:0000:0000:8a2e:0370:7334\n" +
            "IPv6 compressed: fe80::1, 2001:db8::1, fe80::1ff:fe23:4567:890a, 2001:db8:85a3::8a2e:370:7334, 2001:db8::, ::1\n" +
            "Timestamps: [14:05:33] Gateway started at 2026-12-29T01:20:00Z";
        report.Environment = new BugReportEnvironment
        {
            ServerVersion = "0.4.2-beta (192.168.1.9)",
            ServerCommit = "6d258b1e",
            ClientVersion = @"3.29.3d F:\PrivateRepo",
            Os = "Windows 11 /home/alice",
            ActiveMods = ["LocalExile-SecretHero", @"C:\Users\Alice\Mod"],
        };
        report.Area = new BugReportArea
        {
            WorldAreaId = "2_9_town-SecretHero",
            WorldAreaName = "Highgate 10.0.0.7",
        };
        report.PobCode = "eNrtW1tv2zYQf_9V-validBase64Url";
        report.Diagnostics = new BugReportDiagnostics
        {
            PacketHistory = "connected 10.0.0.5 api_key=sk_live_secretvalue999",
            ServerTrace = @"F:\PrivateRepo\Server.cs:42",
            ExtraLogs = "Character=SecretHero",
        };

        var scrubbed = BugReportRedactor.RedactReport(report, ["SecretHero"], [@"F:\PrivateRepo"]);

        Assert.DoesNotContain("alice@example.com", scrubbed.Summary);
        Assert.DoesNotContain("192.168.1.42", scrubbed.Summary);
        Assert.DoesNotContain("ghp_1234567890", scrubbed.Description);
        Assert.DoesNotContain("SuperSecret123!", scrubbed.Description);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9", scrubbed.Description);
        Assert.DoesNotContain("Alice", scrubbed.Description);
        Assert.DoesNotContain("/home/alice", scrubbed.Description);
        Assert.DoesNotContain("2001:0db8", scrubbed.Description);
        Assert.DoesNotContain("fe80::1", scrubbed.Description);
        Assert.DoesNotContain("2001:db8::", scrubbed.Description);
        Assert.DoesNotContain("8a2e:370:7334", scrubbed.Description);
        Assert.DoesNotContain("::1", scrubbed.Description);
        // Timestamps must remain intact.
        Assert.Contains("[14:05:33]", scrubbed.Description);
        Assert.Contains("2026-12-29T01:20:00Z", scrubbed.Description);
        // Environment and Area strings must be scrubbed.
        Assert.DoesNotContain("192.168.1.9", scrubbed.Environment!.ServerVersion!);
        Assert.DoesNotContain("PrivateRepo", scrubbed.Environment.ClientVersion!);
        Assert.DoesNotContain("/home/alice", scrubbed.Environment.Os!);
        Assert.DoesNotContain("SecretHero", scrubbed.Environment.ActiveMods[0]);
        Assert.DoesNotContain("Alice", scrubbed.Environment.ActiveMods[1]);
        Assert.DoesNotContain("SecretHero", scrubbed.Area!.WorldAreaId!);
        Assert.DoesNotContain("10.0.0.7", scrubbed.Area.WorldAreaName!);
        Assert.DoesNotContain("10.0.0.5", scrubbed.Diagnostics!.PacketHistory!);
        Assert.DoesNotContain("sk_live_secretvalue999", scrubbed.Diagnostics.PacketHistory!);
        Assert.DoesNotContain("PrivateRepo", scrubbed.Diagnostics.ServerTrace!);
        Assert.DoesNotContain("SecretHero", scrubbed.Diagnostics.ExtraLogs!);

        // PoB share code must remain intact.
        Assert.Equal("eNrtW1tv2zYQf_9V-validBase64Url", scrubbed.PobCode);
    }

    [Fact]
    public void UrlAndEndpointValidation_EnforcesSafeSchemes()
    {
        Assert.True(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/LocalExile/bug-reports/issues/1234"));
        Assert.True(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/LocalExile/bug-reports/issues/1"));
        Assert.True(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/localexile/bug-reports/issues/42"));
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/42",
            BugReportUrl.NormalizeValidGitHubIssueUrl("  https://github.com/LocalExile/bug-reports/issues/42  "));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/LocalExile/LocalExile/issues/1234"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/attacker/phish/issues/1"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/LocalExile/bug-reports/issues/0"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/LocalExile/bug-reports/issues/0123"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("http://github.com/LocalExile/bug-reports/issues/1234"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("https://evil.example/LocalExile/bug-reports/issues/1234"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl(
            "https://github.com/LocalExile/bug-reports/issues/1234?foo=bar"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/LocalExile/bug-reports/issues/1234#top"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("javascript:alert(1)"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("file:///C:/Windows/System32/calc.exe"));
        Assert.Null(BugReportUrl.NormalizeValidGitHubIssueUrl("http://github.com/LocalExile/bug-reports/issues/1"));
        Assert.Equal(
            "https://github.com/LocalExile/bug-reports/issues/42",
            BugReportUrl.NormalizeValidGitHubIssueUrl("https://github.com/localexile/bug-reports/issues/42"));

        string[] smuggledUrls =
        [
            "https://github.com/LocalExile/bug-reports/issues/1/\" & calc & \"/../../42",
            "https://github.com/LocalExile/bug-reports/issues/1/$(id)/../../42",
            "https://github.com/LocalExile/bug-reports/issues/1/\r\nfoo/../../42",
            @"https://github.com/LocalExile/bug-reports/issues/1\..\42",
        ];
        foreach (string smuggled in smuggledUrls)
        {
            Assert.False(BugReportUrl.IsValidGitHubIssueUrl(smuggled));
            Assert.Null(BugReportUrl.NormalizeValidGitHubIssueUrl(smuggled));
        }

        Assert.Equal("https://localexile-bug-relay.localexile.workers.dev/v1/reports", BugReportRelayClient.DefaultRelayUrl);
        Assert.Equal(BugReportRelayClient.DefaultRelayUrl,
            BugReportRelayClient.ResolveEndpoint(null, envOverride: ""));
        Assert.Null(BugReportRelayClient.ResolveEndpoint("off", envOverride: ""));
        Assert.Null(BugReportRelayClient.ResolveEndpoint("http://localexile-bug-relay.localexile.workers.dev/v1/reports", envOverride: ""));
        Assert.Equal(BugReportRelayClient.DefaultRelayUrl,
            BugReportRelayClient.ResolveEndpoint(BugReportRelayClient.DefaultRelayUrl, envOverride: ""));
        Assert.Equal("https://custom-relay.example/v1/reports",
            BugReportRelayClient.ResolveEndpoint("https://custom-relay.example/v1/reports", envOverride: ""));
        Assert.Equal("https://env-relay.example/v1/reports",
            BugReportRelayClient.ResolveEndpoint("https://custom-relay.example/v1/reports", envOverride: "https://env-relay.example/v1/reports"));
        Assert.Equal("http://127.0.0.1:8787/v1/reports",
            BugReportRelayClient.ResolveEndpoint("http://127.0.0.1:8787/v1/reports", envOverride: ""));
        // Env override takes precedence over settings and default (including disabling).
        Assert.Null(BugReportRelayClient.ResolveEndpoint(BugReportRelayClient.DefaultRelayUrl, envOverride: "off"));
        Assert.Null(BugReportRelayClient.ResolveEndpoint(null, envOverride: "off"));
    }

    [Fact]
    public async Task RelayClient_201Created_UpdatesReportToReportedAndPersists()
    {
        var store = new BugReportStore(Path.Combine(_temp, "relay-201"));
        var report = SampleReport("br-20261229-012000-b001");
        store.Save(report);

        int calls = 0;
        string? capturedBody = null;
        var handler = new StubHttpHandler(async (req, ct) =>
        {
            calls++;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(
                    """{"issueNumber":42,"issueUrl":"https://github.com/LocalExile/bug-reports/issues/42"}""",
                    Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);
        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);

        Assert.True(result.Ok);
        Assert.Equal(201, result.StatusCode);
        Assert.Equal(42, result.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/42", result.IssueUrl);
        Assert.Equal(1, calls);
        Assert.NotNull(capturedBody);

        var persisted = store.Load(report.Id)!;
        Assert.Equal(BugReportStatus.Reported, persisted.Status);
        Assert.Equal(42, persisted.Submission?.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/42", persisted.Submission?.IssueUrl);
        Assert.Null(persisted.Submission?.LastError);
        Assert.NotNull(persisted.Submission?.AttemptedUtc);
    }

    [Theory]
    [InlineData(429, """{"error":"Too many requests","retryAfterSeconds":60}""", 60)]
    [InlineData(500, """{"error":"Upstream failure"}""", null)]
    public async Task RelayClient_HttpError_MarksFailedWithoutAutoRetry(int statusCode, string responseJson, int? expectedRetryAfter)
    {
        var store = new BugReportStore(Path.Combine(_temp, $"relay-{statusCode}"));
        var report = SampleReport("br-20261229-012000-b002");
        store.Save(report);

        int calls = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            });
        });

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);
        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);

        Assert.False(result.Ok);
        Assert.Equal(statusCode, result.StatusCode);
        Assert.Equal(expectedRetryAfter, result.RetryAfterSeconds);
        Assert.Equal(1, calls); // Single attempt, no auto-retry.

        var persisted = store.Load(report.Id)!;
        Assert.Equal(BugReportStatus.Failed, persisted.Status);
        Assert.False(string.IsNullOrWhiteSpace(persisted.Submission?.LastError));
    }

    [Fact]
    public async Task RelayClient_NetworkFailure_ThenRetryTransition_FailedToReported()
    {
        var store = new BugReportStore(Path.Combine(_temp, "relay-retry"));
        var report = SampleReport("br-20261229-012000-b003");
        store.Save(report);

        int calls = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            calls++;
            if (calls == 1)
                throw new HttpRequestException("Connection refused");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(
                    """{"issueNumber":99,"issueUrl":"https://github.com/LocalExile/bug-reports/issues/99"}""",
                    Encoding.UTF8, "application/json"),
            });
        });

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);

        // Attempt 1: network error -> Failed preserved locally.
        var first = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);
        Assert.False(first.Ok);
        Assert.Null(first.StatusCode);
        Assert.Equal(1, calls);
        var afterFail = store.Load(report.Id)!;
        Assert.Equal(BugReportStatus.Failed, afterFail.Status);
        Assert.Contains("Connection refused", afterFail.Submission?.LastError ?? "");

        // Attempt 2: manual retry -> transitions Failed -> Reported.
        var second = await client.SendAsync(afterFail, BugReportRelayClient.DefaultRelayUrl, store);
        Assert.True(second.Ok);
        Assert.Equal(99, second.IssueNumber);
        Assert.Equal(2, calls);

        var afterRetry = store.Load(report.Id)!;
        Assert.Equal(BugReportStatus.Reported, afterRetry.Status);
        Assert.Equal(99, afterRetry.Submission?.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/99", afterRetry.Submission?.IssueUrl);
        Assert.Null(afterRetry.Submission?.LastError);
    }

    [Fact]
    public void DuplicateJsonProperties_RejectedByStoreAndRelay()
    {
        string dir = Path.Combine(_temp, "dup-json");
        Directory.CreateDirectory(dir);
        const string dupReport = """
            {"schemaVersion":1,"schemaVersion":99,"id":"br-20261229-012000-d001","summary":"dup"}
            """;
        File.WriteAllText(Path.Combine(dir, "br-20261229-012000-d001.json"), dupReport, new UTF8Encoding(false));

        var store = new BugReportStore(dir);
        var loaded = store.LoadAllWithStats();
        Assert.Empty(loaded.Reports);
        Assert.Equal(1, loaded.SkippedCount);

        Assert.False(BugReportJson.Options.AllowDuplicateProperties);
        Assert.False(BugReportJson.CompactOptions.AllowDuplicateProperties);
    }

    [Fact]
    public void RelayClient_Truncate_DoesNotSplitSurrogatePairs()
    {
        // U+1F600 (GRINNING FACE) is a UTF-16 surrogate pair (length 2).
        // Use spaced words so secret-token redaction does not shorten the string before truncation.
        string prefix = string.Concat(Enumerable.Repeat("word ", 40))[..(BugReportLimits.MaxSummaryLength - 1)];
        string input = prefix + "\U0001F600tail";
        string truncated = BugReportRelayClient.Truncate(input, BugReportLimits.MaxSummaryLength);
        Assert.Equal(BugReportLimits.MaxSummaryLength - 1, truncated.Length);
        Assert.False(char.IsHighSurrogate(truncated[^1]));

        var report = SampleReport("br-20261229-012000-e001");
        report.Summary = input;
        string descPrefix = string.Concat(Enumerable.Repeat("line ", 1600))[..(BugReportLimits.MaxDescriptionLength - 1)];
        report.Description = descPrefix + "\U0001F600end";
        var (json, error) = BugReportRelayClient.BuildPayloadJson(report);
        Assert.Null(error);
        Assert.NotNull(json);

        // Must decode cleanly as strict UTF-8 without lone surrogate escapes.
        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        byte[] bytes = strictUtf8.GetBytes(json!);
        string decoded = strictUtf8.GetString(bytes);
        using var doc = JsonDocument.Parse(decoded);
        string parsedSummary = doc.RootElement.GetProperty("summary").GetString()!;
        Assert.Equal(prefix.Trim().Length, parsedSummary.Length);
        Assert.False(char.IsHighSurrogate(parsedSummary[^1]));
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.PermanentRedirect)]
    public async Task RelayClient_DisablesAutoRedirect_AndFailsClosedOn3xx(HttpStatusCode redirectStatus)
    {
        using var defaultHandler = BugReportRelayClient.CreateDefaultHandler();
        Assert.False(defaultHandler.AllowAutoRedirect);

        var store = new BugReportStore(Path.Combine(_temp, $"relay-{(int)redirectStatus}"));
        var report = SampleReport("br-20261229-012000-c001");
        store.Save(report);

        var handler = new StubHttpHandler((_, _) =>
        {
            var msg = new HttpResponseMessage(redirectStatus);
            msg.Headers.Location = new Uri("http://127.0.0.1:9999/steal");
            return Task.FromResult(msg);
        });
        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);

        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);
        Assert.False(result.Ok);
        Assert.Equal((int)redirectStatus, result.StatusCode);
        Assert.Equal(BugReportStatus.Failed, store.Load(report.Id)!.Status);
    }

    [Theory]
    [InlineData(HttpStatusCode.Created, false)]
    [InlineData(HttpStatusCode.Created, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    public async Task RelayClient_CapsOversizedResponseBody(HttpStatusCode statusCode, bool unknownLength)
    {
        var store = new BugReportStore(Path.Combine(_temp, $"relay-cap-{(int)statusCode}-{unknownLength}"));
        var report = SampleReport("br-20261229-012000-c002");
        store.Save(report);

        byte[] hugeBytes = Encoding.UTF8.GetBytes(new string('x', BugReportRelayClient.MaxResponseBytes + 1024));
        var handler = new StubHttpHandler((_, _) =>
        {
            HttpContent content = unknownLength
                ? new StreamContent(new NonSeekableMemoryStream(hugeBytes))
                : new ByteArrayContent(hugeBytes);
            return Task.FromResult(new HttpResponseMessage(statusCode) { Content = content });
        });

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);

        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);
        Assert.False(result.Ok);
        Assert.Equal((int)statusCode, result.StatusCode);
        Assert.Contains("limit", result.Error ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(BugReportStatus.Failed, store.Load(report.Id)!.Status);
    }

    [Theory]
    [InlineData("""{"issueNumber":1,"issueUrl":"https://evil.example/LocalExile/bug-reports/issues/1"}""")]
    [InlineData("""{"issueNumber":1,"issueUrl":"https://github.com/other/repo/issues/1"}""")]
    [InlineData("""{"issueNumber":1,"issueUrl":"http://github.com/LocalExile/bug-reports/issues/1"}""")]
    [InlineData("""{"issueNumber":1,"issueUrl":"javascript:alert(1)"}""")]
    [InlineData("""{"issueNumber":0,"issueUrl":"https://github.com/LocalExile/bug-reports/issues/1"}""")]
    [InlineData(
        """{"issueNumber":1,"issueUrl":"https://github.com/LocalExile/bug-reports/issues/1","""
        + """ "issueUrl":"https://evil.example/phish"}""")]
    [InlineData(
        """{"issueNumber":1,"issueUrl":"https://github.com/LocalExile/bug-reports/issues/1","""
        + """ "issue_url":"https://github.com/LocalExile/bug-reports/issues/2"}""")]
    public async Task RelayClient_RejectsInvalidOrDuplicateIssueUrl(string responseJson)
    {
        var store = new BugReportStore(Path.Combine(_temp, "relay-badurl-" + Guid.NewGuid().ToString("N")));
        var report = SampleReport("br-20261229-012000-c003");
        store.Save(report);

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
        }));

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);

        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);
        Assert.False(result.Ok);
        Assert.Equal(201, result.StatusCode);
        Assert.Equal(BugReportStatus.Failed, store.Load(report.Id)!.Status);
    }

    [Fact]
    public async Task RelayClient_LocalSaveFailureAfter201_PreservesReportedSuccess()
    {
        // Point store at a path blocked by an existing regular file so store.Save throws IOException.
        string blockingFile = Path.Combine(_temp, "not-a-directory");
        File.WriteAllText(blockingFile, "blocker", new UTF8Encoding(false));
        var failingStore = new BugReportStore(Path.Combine(blockingFile, "bug-reports"));
        var report = SampleReport("br-20261229-012000-c004");

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(
                """{"issueNumber":42,"issueUrl":"  https://github.com/LocalExile/bug-reports/issues/42  "}""",
                Encoding.UTF8, "application/json"),
        }));

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);

        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, failingStore);
        Assert.True(result.Ok);
        Assert.Equal(201, result.StatusCode);
        Assert.Equal(42, result.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/42", result.IssueUrl);
        Assert.Equal(BugReportStatus.Reported, report.Status);
        Assert.Equal(42, report.Submission?.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/42", report.Submission?.IssueUrl);
    }

    [Fact]
    public void Store_RejectsSymlinkParentBeforeCreateDirectory_AndCatchesDanglingSymlink()
    {
        string realTarget = Path.Combine(_temp, "real-target");
        Directory.CreateDirectory(realTarget);
        string linkDir = Path.Combine(_temp, "link-dir");

        bool createdLink = false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkDir}\" \"{realTarget}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                proc?.WaitForExit(5000);
                createdLink = proc?.ExitCode == 0 && Directory.Exists(linkDir);
            }
            else
            {
                Directory.CreateSymbolicLink(linkDir, realTarget);
                createdLink = true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }

        if (createdLink)
        {
            string childUnderLink = Path.Combine(linkDir, "subdir");
            var store = new BugReportStore(childUnderLink);
            Assert.Throws<IOException>(() => store.Save(SampleReport("br-20261229-012000-f001")));
            // Subdirectory must NOT have been created at the target before rejecting the symlink.
            Assert.False(Directory.Exists(Path.Combine(realTarget, "subdir")));

            // Deleting target turns linkDir into a dangling reparse point / symlink.
            Directory.Delete(realTarget, recursive: true);
            Assert.False(BugReportStore.IsPhysicalPath(linkDir));
            Assert.False(BugReportStore.IsPhysicalPath(Path.Combine(linkDir, "child.json")));
            if (OperatingSystem.IsWindows())
                Directory.Delete(linkDir, recursive: false);
            else
                File.Delete(linkDir);
        }

        // Also test a dangling file symlink if OS permits creating file symlinks.
        string danglingFile = Path.Combine(_temp, "dangling.json");
        try
        {
            File.CreateSymbolicLink(danglingFile, Path.Combine(_temp, "nonexistent-target.json"));
            Assert.False(BugReportStore.IsPhysicalPath(danglingFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
    }

    [Fact]
    public void Store_SetsOwnerOnlyPermissionsOnUnix_AndWritesAtomically()
    {
        string dir = Path.Combine(_temp, "unix-perms");
        var store = new BugReportStore(dir);
        var report = SampleReport("br-20261229-012000-a101");
        store.Save(report);

        string file = store.FilePathFor(report.Id);
        Assert.True(File.Exists(file));
        Assert.Empty(Directory.EnumerateFiles(dir, "*.tmp.*"));

        if (!OperatingSystem.IsWindows())
        {
#pragma warning disable CA1416 // Guarded by !OperatingSystem.IsWindows()
            var dirMode = File.GetUnixFileMode(dir);
            var fileMode = File.GetUnixFileMode(file);
            var forbidden = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            Assert.Equal(UnixFileMode.None, dirMode & forbidden);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                dirMode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
            Assert.Equal(UnixFileMode.None, fileMode & forbidden);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                fileMode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute));
#pragma warning restore CA1416
        }
    }

    [Fact]
    public void Store_EnforceRetention_IgnoresNonReportJsonFiles()
    {
        string dir = Path.Combine(_temp, "retention-non-report");
        Directory.CreateDirectory(dir);
        string settingsPath = Path.Combine(dir, "settings.json");
        string notesPath = Path.Combine(dir, "notes.json");
        File.WriteAllText(settingsPath, "{\"keep\":true}", new UTF8Encoding(false));
        File.WriteAllText(notesPath, "{\"keep\":true}", new UTF8Encoding(false));

        var store = new BugReportStore(dir, retentionCap: 2);
        var t0 = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        store.Save(SampleReport("br-20261229-000000-0001", BugReportStatus.Reported, t0));
        store.Save(SampleReport("br-20261229-000100-0002", BugReportStatus.Reported, t0.AddMinutes(1)));
        store.Save(SampleReport("br-20261229-000200-0003", BugReportStatus.Reported, t0.AddMinutes(2)));

        // Arbitrary non-report .json files must never be deleted or counted against RetentionCap.
        Assert.True(File.Exists(settingsPath));
        Assert.True(File.Exists(notesPath));
        var remaining = store.LoadAll().Select(r => r.Id).ToHashSet();
        Assert.Equal(2, remaining.Count);
        Assert.DoesNotContain("br-20261229-000000-0001", remaining);
        Assert.Contains("br-20261229-000100-0002", remaining);
        Assert.Contains("br-20261229-000200-0003", remaining);
    }

    [Fact]
    public void Redactor_ScrubsIpv4MappedIpv6_7GroupIpv6_FullCookies_UnderscoredSecrets_AndPreservesOsKernel()
    {
        var report = SampleReport("br-20261229-012000-a201");
        report.Summary = "Connection drop from ::ffff:192.0.2.1";
        report.Description =
            "Mapped1: ::ffff:192.0.2.1\n" +
            "Mapped2: 2001:db8::ffff:192.0.2.1\n" +
            "Mapped3: 0:0:0:0:0:ffff:192.0.2.1\n" +
            "SevenGroup: 1:2:3:4:5:6:7::\n" +
            "Cookie: session=abc123; theme=dark; auth=verysecret456\n" +
            "Set-Cookie: sid=xyz789; Path=/; HttpOnly; Secure\n" +
            "JsonCookie: {\"cookie\":\"a=1; b=2\",\"keep\":\"visible\"}\n" +
            "client_secret=cs_live_987654\n" +
            "aws_secret_access_key=wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY\n" +
            "aws_access_key_id=AKIAIOSFODNN7EXAMPLE\n" +
            "api_secret=apisec_112233\n" +
            "private_key=pk_secret_445566\n" +
            "access_token=at_secret_778899\n" +
            "Benign: max_token_length=100 secret_room=true";
        report.Environment = new BugReportEnvironment
        {
            Os = "Unix 6.12.57.1",
            ServerVersion = "0.1.0",
        };
        report.Diagnostics = new BugReportDiagnostics
        {
            ExtraLogs = "OS: Unix 6.12.57.1; Windows NT 10.0.190.1; remote=192.168.1.50",
        };

        var scrubbed = BugReportRedactor.RedactReport(report);

        // IPv4-mapped IPv6 and 7-group trailing-:: must be completely scrubbed with no prefix leak.
        Assert.Equal("Connection drop from <ip>", scrubbed.Summary);
        Assert.DoesNotContain("::ffff:", scrubbed.Description);
        Assert.DoesNotContain("2001:db8", scrubbed.Description);
        Assert.DoesNotContain("192.0.2.1", scrubbed.Description);
        Assert.DoesNotContain("1:2:3:4:5:6:7::", scrubbed.Description);
        Assert.Contains("Mapped1: <ip>", scrubbed.Description);
        Assert.Contains("Mapped2: <ip>", scrubbed.Description);
        Assert.Contains("Mapped3: <ip>", scrubbed.Description);
        Assert.Contains("SevenGroup: <ip>", scrubbed.Description);

        // Cookie / Set-Cookie headers scrubbed to end-of-line; JSON cookie preserves sibling keys.
        Assert.DoesNotContain("abc123", scrubbed.Description);
        Assert.DoesNotContain("verysecret456", scrubbed.Description);
        Assert.DoesNotContain("theme=dark", scrubbed.Description);
        Assert.DoesNotContain("xyz789", scrubbed.Description);
        Assert.DoesNotContain("HttpOnly", scrubbed.Description);
        Assert.Contains("\"keep\":\"visible\"", scrubbed.Description);

        // Underscored secret keys scrubbed; benign keys preserved.
        Assert.DoesNotContain("cs_live_987654", scrubbed.Description);
        Assert.DoesNotContain("wJalrXUtnFEMI", scrubbed.Description);
        Assert.DoesNotContain("AKIAIOSFODNN7EXAMPLE", scrubbed.Description);
        Assert.DoesNotContain("apisec_112233", scrubbed.Description);
        Assert.DoesNotContain("pk_secret_445566", scrubbed.Description);
        Assert.DoesNotContain("at_secret_778899", scrubbed.Description);
        Assert.Contains("max_token_length=100", scrubbed.Description);
        Assert.Contains("secret_room=true", scrubbed.Description);

        // OS kernel versions preserved while real IPs are still scrubbed.
        Assert.Equal("Unix 6.12.57.1", scrubbed.Environment!.Os);
        Assert.Contains("Unix 6.12.57.1", scrubbed.Diagnostics!.ExtraLogs!);
        Assert.Contains("Windows NT 10.0.190.1", scrubbed.Diagnostics.ExtraLogs!);
        Assert.DoesNotContain("192.168.1.50", scrubbed.Diagnostics.ExtraLogs!);
        Assert.Contains("remote=<ip>", scrubbed.Diagnostics.ExtraLogs!);
    }

    [Fact]
    public async Task RelayClient_PreservesDraftOnPreFlightErrors_AndNeverDowngradesReported()
    {
        var store = new BugReportStore(Path.Combine(_temp, "relay-preserve"));

        int httpCalls = 0;
        var handler = new StubHttpHandler((_, _) =>
        {
            httpCalls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("""{"error":"Server exploded"}""", Encoding.UTF8, "application/json"),
            });
        });
        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);

        // 1. Pre-flight invalid/disabled endpoint error must keep Draft untouched.
        var draftBadEndpoint = SampleReport("br-20261229-012000-a301", BugReportStatus.Draft);
        store.Save(draftBadEndpoint);
        var res1 = await client.SendAsync(draftBadEndpoint, "off", store);
        Assert.False(res1.Ok);
        Assert.Null(res1.StatusCode);
        Assert.Equal(0, httpCalls);
        Assert.Equal(BugReportStatus.Draft, draftBadEndpoint.Status);
        Assert.Equal(BugReportStatus.Draft, store.Load(draftBadEndpoint.Id)!.Status);

        // 2. Pre-flight validation error (summary too short) must keep Draft untouched.
        var draftShortSummary = SampleReport("br-20261229-012000-a302", BugReportStatus.Draft);
        draftShortSummary.Summary = "hi";
        store.Save(draftShortSummary);
        var res2 = await client.SendAsync(draftShortSummary, BugReportRelayClient.DefaultRelayUrl, store);
        Assert.False(res2.Ok);
        Assert.Null(res2.StatusCode);
        Assert.Equal(0, httpCalls);
        Assert.Equal(BugReportStatus.Draft, draftShortSummary.Status);
        Assert.Equal(BugReportStatus.Draft, store.Load(draftShortSummary.Id)!.Status);

        // 3. HTTP failure on an already-Reported report must NEVER downgrade it to Failed.
        var alreadyReported = SampleReport("br-20261229-012000-a303", BugReportStatus.Reported);
        alreadyReported.Submission = new BugReportSubmission
        {
            AttemptedUtc = DateTimeOffset.UtcNow,
            IssueNumber = 77,
            IssueUrl = "https://github.com/LocalExile/bug-reports/issues/77",
        };
        store.Save(alreadyReported);
        var res3 = await client.SendAsync(alreadyReported, BugReportRelayClient.DefaultRelayUrl, store);
        Assert.False(res3.Ok);
        Assert.Equal(500, res3.StatusCode);
        Assert.Equal(1, httpCalls);
        Assert.Equal(BugReportStatus.Reported, alreadyReported.Status);
        var persisted = store.Load(alreadyReported.Id)!;
        Assert.Equal(BugReportStatus.Reported, persisted.Status);
        Assert.Equal(77, persisted.Submission?.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/77", persisted.Submission?.IssueUrl);
        Assert.Null(persisted.Submission?.LastError);
    }

    [Fact]
    public async Task RelayClient_BoundsServerErrorToSingleLine_AndFallsBackToRetryAfterHeader()
    {
        var store = new BugReportStore(Path.Combine(_temp, "relay-error-format"));
        var report = SampleReport("br-20261229-012000-e002");
        store.Save(report);

        string longMultiLineError = "line1\r\nline2\n" + new string('E', 1000);
        string body = JsonSerializer.Serialize(new { error = longMultiLineError });

        var handler = new StubHttpHandler((_, _) =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(45));
            return Task.FromResult(resp);
        });

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);
        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);

        Assert.False(result.Ok);
        Assert.Equal(429, result.StatusCode);
        Assert.Equal(45, result.RetryAfterSeconds);
        Assert.NotNull(result.Error);
        Assert.DoesNotContain("\r", result.Error!);
        Assert.DoesNotContain("\n", result.Error!);
        Assert.Contains("Retry after 45s", result.Error!);
        Assert.True(result.Error!.Length <= BugReportRelayClient.MaxServerErrorLength + 64);
    }

    [Fact]
    public void Helper_UsesServerAndClientVersionFromActualSources()
    {
        var previous = Repo.ClientVersion;
        try
        {
            Repo.ClientVersion = ReleaseVersion.Parse("0.4.2-beta");
            string serverVersion = BugReportsHelper.ResolveServerVersion(_temp);
            Assert.Equal("0.4.2-beta", serverVersion);
            Assert.NotEqual(Updates.Current.ToString(), serverVersion);

            var report = BugReportsHelper.CreateNewReport(state: null, serverVersion, "3.29.3d");
            Assert.Equal("0.4.2-beta", report.Environment?.ServerVersion);
            Assert.Equal("3.29.3d", report.Environment?.ClientVersion);
        }
        finally
        {
            Repo.ClientVersion = previous;
        }
    }

    [Theory]
    [InlineData(
        """{"issue_number":55,"issue_url":"https://github.com/LocalExile/bug-reports/issues/55"}""",
        55,
        "https://github.com/LocalExile/bug-reports/issues/55")]
    [InlineData(
        """{"issue_url":"https://github.com/LocalExile/bug-reports/issues/88"}""",
        null,
        "https://github.com/LocalExile/bug-reports/issues/88")]
    [InlineData(
        """{"issueUrl":"https://github.com/LocalExile/bug-reports/issues/91"}""",
        null,
        "https://github.com/LocalExile/bug-reports/issues/91")]
    public async Task RelayClient_ParsesSnakeCaseAndOptionalIssueNumber(
        string responseJson,
        int? expectedNumber,
        string expectedUrl)
    {
        var store = new BugReportStore(Path.Combine(_temp, "relay-variants-" + Guid.NewGuid().ToString("N")));
        var report = SampleReport("br-20261229-012000-a401");
        store.Save(report);

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
        }));
        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);

        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);
        Assert.True(result.Ok);
        Assert.Equal(expectedNumber, result.IssueNumber);
        Assert.Equal(expectedUrl, result.IssueUrl);

        var persisted = store.Load(report.Id)!;
        Assert.Equal(BugReportStatus.Reported, persisted.Status);
        Assert.Equal(expectedNumber, persisted.Submission?.IssueNumber);
        Assert.Equal(expectedUrl, persisted.Submission?.IssueUrl);
    }

    [Fact]
    public void Helper_SubmissionDisplay_SurfacesValidatedIssueLinkAndRejectsUnsafeUrls()
    {
        var draft = SampleReport("br-20261229-012000-a501", BugReportStatus.Draft);
        var draftDisplay = BugReportsHelper.GetSubmissionDisplay(draft);
        Assert.False(draftDisplay.ShowBanner);
        Assert.False(draftDisplay.HasValidIssueUrl);

        var reported = SampleReport("br-20261229-012000-a502", BugReportStatus.Reported);
        reported.Submission = new BugReportSubmission
        {
            IssueNumber = 123,
            IssueUrl = "  https://github.com/LocalExile/bug-reports/issues/123  ",
        };
        var reportedDisplay = BugReportsHelper.GetSubmissionDisplay(reported);
        Assert.True(reportedDisplay.ShowBanner);
        Assert.False(reportedDisplay.IsError);
        Assert.True(reportedDisplay.HasValidIssueUrl);
        Assert.Equal(123, reportedDisplay.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/123", reportedDisplay.ValidatedIssueUrl);
        Assert.Contains("#123", reportedDisplay.Headline);

        var reportedNoNumber = SampleReport("br-20261229-012000-a503", BugReportStatus.Reported);
        reportedNoNumber.Submission = new BugReportSubmission
        {
            IssueUrl = "https://github.com/LocalExile/bug-reports/issues/124",
        };
        var noNumberDisplay = BugReportsHelper.GetSubmissionDisplay(reportedNoNumber);
        Assert.True(noNumberDisplay.ShowBanner);
        Assert.True(noNumberDisplay.HasValidIssueUrl);
        Assert.Null(noNumberDisplay.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/bug-reports/issues/124", noNumberDisplay.ValidatedIssueUrl);

        var tampered = SampleReport("br-20261229-012000-a504", BugReportStatus.Reported);
        tampered.Submission = new BugReportSubmission
        {
            IssueNumber = 125,
            IssueUrl = "https://evil.example/LocalExile/bug-reports/issues/125",
        };
        var tamperedDisplay = BugReportsHelper.GetSubmissionDisplay(tampered);
        Assert.True(tamperedDisplay.ShowBanner);
        Assert.False(tamperedDisplay.HasValidIssueUrl);
        Assert.Null(tamperedDisplay.ValidatedIssueUrl);

        var failed = SampleReport("br-20261229-012000-a505", BugReportStatus.Failed);
        failed.Submission = new BugReportSubmission { LastError = "HTTP 502: Upstream failure" };
        var failedDisplay = BugReportsHelper.GetSubmissionDisplay(failed);
        Assert.True(failedDisplay.ShowBanner);
        Assert.True(failedDisplay.IsError);
        Assert.False(failedDisplay.HasValidIssueUrl);
        Assert.Contains("HTTP 502", failedDisplay.Headline);

        // TryOpenValidatedIssueUrl must reject unsafe URLs immediately without launching a process.
        Assert.False(BugReportsHelper.TryOpenValidatedIssueUrl(
            "http://github.com/LocalExile/bug-reports/issues/1", out string? err1));
        Assert.Null(err1);
        Assert.False(BugReportsHelper.TryOpenValidatedIssueUrl(
            "https://github.com/other/repo/issues/1", out string? err2));
        Assert.Null(err2);
        Assert.False(BugReportsHelper.TryOpenValidatedIssueUrl("javascript:alert(1)", out string? err3));
        Assert.Null(err3);

        // Dialog headline helper handles both numbered and unnumbered results.
        var resWithNum = new BugReportSendResult(
            true, 201, 42, "https://github.com/LocalExile/bug-reports/issues/42", null);
        Assert.Contains("#42", BugReportsHelper.FormatSubmittedDialogHeadline(resWithNum));
        var resNoNum = new BugReportSendResult(
            true, 201, null, "https://github.com/LocalExile/bug-reports/issues/42", null);
        Assert.DoesNotContain("#", BugReportsHelper.FormatSubmittedDialogHeadline(resNoNum));
    }

    [Theory]
    [InlineData("""{"issueNumber":42,"issueUrl":"https://github.com/LocalExile/bug-reports/issues/99"}""")]
    [InlineData("""{"issue_number":7,"issue_url":"https://github.com/LocalExile/bug-reports/issues/8"}""")]
    public async Task RelayClient_RejectsMismatchedIssueNumberAndIssueUrl(string responseJson)
    {
        var store = new BugReportStore(Path.Combine(_temp, "relay-mismatch-" + Guid.NewGuid().ToString("N")[..6]));
        var report = SampleReport("br-20261229-012000-b509");
        store.Save(report);

        var handler = new StubHttpHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
        {
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
        }));

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);
        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);

        Assert.False(result.Ok);
        Assert.Equal(201, result.StatusCode);
        Assert.Null(result.IssueUrl);
        Assert.Null(result.IssueNumber);

        var persisted = store.Load(report.Id)!;
        Assert.Equal(BugReportStatus.Failed, persisted.Status);
    }

    sealed class NonSeekableMemoryStream(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;
    }

    sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
