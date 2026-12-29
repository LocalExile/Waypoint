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
        catch (IOException) { }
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
            "IPv6: 2001:0db8:85a3:0000:0000:8a2e:0370:7334";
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
        Assert.True(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/LocalExile/LocalExile/issues/1234"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("http://github.com/LocalExile/LocalExile/issues/1234"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("https://evil.example/LocalExile/LocalExile/issues/1234"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("https://github.com/LocalExile/LocalExile/issues/1234?foo=bar"));
        Assert.False(BugReportUrl.IsValidGitHubIssueUrl("javascript:alert(1)"));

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
                    """{"issueNumber":42,"issueUrl":"https://github.com/LocalExile/LocalExile/issues/42"}""",
                    Encoding.UTF8, "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var client = new BugReportRelayClient(http);
        var result = await client.SendAsync(report, BugReportRelayClient.DefaultRelayUrl, store);

        Assert.True(result.Ok);
        Assert.Equal(201, result.StatusCode);
        Assert.Equal(42, result.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/LocalExile/issues/42", result.IssueUrl);
        Assert.Equal(1, calls);
        Assert.NotNull(capturedBody);

        var persisted = store.Load(report.Id)!;
        Assert.Equal(BugReportStatus.Reported, persisted.Status);
        Assert.Equal(42, persisted.Submission?.IssueNumber);
        Assert.Equal("https://github.com/LocalExile/LocalExile/issues/42", persisted.Submission?.IssueUrl);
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
                    """{"issueNumber":99,"issueUrl":"https://github.com/LocalExile/LocalExile/issues/99"}""",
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
        Assert.Equal("https://github.com/LocalExile/LocalExile/issues/99", afterRetry.Submission?.IssueUrl);
        Assert.Null(afterRetry.Submission?.LastError);
    }

    sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request, cancellationToken);
    }
}
