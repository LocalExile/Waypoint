using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Waypoint;

namespace Waypoint.Tests;

[Collection("Mod release presentation")]
public sealed class GiteeModRepositoryTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "waypoint-gitee-" + Guid.NewGuid().ToString("N"));
    readonly string _data = SettingsStore.DataDirectory;
    string Data => Path.Combine(_root, "data");

    public GiteeModRepositoryTests()
    {
        SettingsStore.DataDirectory = Data;
        Directory.CreateDirectory(Data);
    }

    public void Dispose()
    {
        SettingsStore.DataDirectory = _data;
        try { Directory.Delete(_root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        public List<(string Url, string? Agent)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!.AbsoluteUri, request.Headers.UserAgent.ToString()));
            return Task.FromResult(reply(request));
        }
    }

    const string RepoMeta = """{"id":52460112,"full_name":"tutu-5456/LocalExile-GM-Bridge","private":false,"default_branch":"main","owner":{"id":18064321,"login":"tutu-5456"}}""";
    const string IndexJson = """{"version":1,"mods":[{"id":"zoom","name":"Zoom","version":"1.0.0","type":"project","path":"mods/zoom"}]}""";

    static ModSource GiteeSource() => ModSource.Parse("https://gitee.com/tutu-5456/LocalExile-GM-Bridge")!;

    static HttpResponseMessage Json(string json, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    static byte[] ZipOf(params (string Name, string Content)[] files)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        return stream.ToArray();
    }

    [Fact]
    public void Parse_accepts_gitee_urls_and_keeps_hosts_apart()
    {
        var source = GiteeSource();
        Assert.Equal("gitee.com", source.Host);
        Assert.True(source.IsGitee);
        Assert.Equal("tutu-5456", source.Owner);
        Assert.Equal("LocalExile-GM-Bridge", source.Name);
        Assert.Equal("main", source.Branch);
        Assert.False(source.SourceOnly);
        Assert.Equal("gitee.com/tutu-5456/LocalExile-GM-Bridge", source.Selection);
        Assert.Equal("https://gitee.com/tutu-5456/LocalExile-GM-Bridge", source.Page);
        Assert.Equal(source, ModSource.Parse(source.Selection));

        var tree = ModSource.Parse("gitee.com/tutu-5456/LocalExile-GM-Bridge/tree/dev");
        Assert.NotNull(tree);
        Assert.Equal("dev", tree.Branch);
        Assert.True(tree.SourceOnly);
        Assert.Equal("gitee.com/tutu-5456/LocalExile-GM-Bridge/tree/dev", tree.Selection);
        Assert.Equal(tree, ModSource.Parse(tree.Selection));

        var withGit = ModSource.Parse("https://www.gitee.com/tutu-5456/LocalExile-GM-Bridge.git/");
        Assert.Equal(source, withGit);

        var github = ModSource.Parse("https://github.com/tutu-5456/LocalExile-GM-Bridge");
        Assert.Equal("github.com", github!.Host);
        Assert.Equal("tutu-5456/LocalExile-GM-Bridge", github.Selection);
        Assert.NotEqual(github.CacheKey, source.CacheKey);
        Assert.NotEqual(github.Selection, source.Selection);

        Assert.Null(ModSource.Parse("https://gitlab.com/tutu-5456/LocalExile-GM-Bridge"));
        Assert.False(new ModSource("LocalExile", "LocalExile-Mods") { Host = ModSource.Gitee }.IsOfficial);
        Assert.True(new ModSource("LocalExile", "LocalExile-Mods").IsOfficial);
    }

    [Fact]
    public async Task Gitee_repository_reads_index_releases_and_attach_ids()
    {
        string zip = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v1.0.0/zoom-1.0.0.zip";
        string hash = zip + ".sha256";
        string releases = $$"""
            [
              {"id":123001,"tag_name":"zoom-v1.0.0","prerelease":false,"body":"First release","created_at":"2026-12-01T10:00:00+08:00",
               "assets":[{"name":"zoom-1.0.0.zip","browser_download_url":"{{zip}}"},
                         {"name":"zoom-1.0.0.zip.sha256","browser_download_url":"{{hash}}"},
                         {"name":"zoom-v1.0.0.zip","browser_download_url":"https://gitee.com/tutu-5456/LocalExile-GM-Bridge/archive/refs/tags/zoom-v1.0.0.zip"}]},
              {"id":123000,"tag_name":"zoom-v0.9.0","prerelease":false,"body":"No sidecar",
               "assets":[{"name":"zoom-0.9.0.zip","browser_download_url":"https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v0.9.0/zoom-0.9.0.zip"}]},
              {"id":122999,"tag_name":"zoom-v0.8.0","prerelease":true,"body":"Pre-release",
               "assets":[{"name":"zoom-0.8.0.zip","browser_download_url":"https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v0.8.0/zoom-0.8.0.zip"},
                         {"name":"zoom-0.8.0.zip.sha256","browser_download_url":"https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v0.8.0/zoom-0.8.0.zip.sha256"}]}
            ]
            """;
        string attach = $$"""
            [{"id":8801,"name":"zoom-1.0.0.zip","size":2048,"browser_download_url":"{{zip}}"},
             {"id":8802,"name":"zoom-1.0.0.zip.sha256","size":70,"browser_download_url":"{{hash}}"}]
            """;
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge" => Json(RepoMeta),
            "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/raw/main/mods.json" => new(HttpStatusCode.OK) { Content = new StringContent(IndexJson) },
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases?per_page=100" => Json(releases),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/123001/attach_files?per_page=100" => Json(attach),
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, GiteeSource(), tryStaticReleaseIndex: true);
        Assert.True(view.HistoryComplete);
        Assert.False(view.FromStaticSnapshot);
        Assert.True(view.Source.IsGitee);
        Assert.Equal(52460112, view.Publisher!.RepositoryId);
        Assert.Equal(18064321, view.Publisher.OwnerId);
        Assert.Equal("gitee.com/tutu-5456/LocalExile-GM-Bridge", view.Publisher.Source.Selection);
        var listing = Assert.Single(view.Mods);
        Assert.True(listing.IsProject);

        var release = Assert.Single(Assert.Single(view.History).Value);
        Assert.Equal("zoom", release.Id);
        Assert.Equal("1.0.0", release.Version.ToString());
        Assert.Equal("zoom-v1.0.0", release.Tag);
        Assert.Equal(zip, release.ZipUrl);
        Assert.Equal(hash, release.HashUrl);
        Assert.Equal(123001, release.ReleaseId);
        Assert.Equal(8801, release.AssetId);
        Assert.Equal(8802, release.HashAssetId);
        Assert.Equal(2048L, release.ZipBytes);
        Assert.Null(release.Sha256);
        Assert.True(release.Identified);
        Assert.Equal("First release", release.Notes);
        Assert.Equal("https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/tag/zoom-v1.0.0", release.Page);
        Assert.DoesNotContain(stub.Requests, r => r.Url.Contains("github", StringComparison.OrdinalIgnoreCase));
        // Only the release with both the zip and its .sha256 sidecar asks for its attach ids.
        Assert.Equal(1, stub.Requests.Count(r => r.Url.Contains("/attach_files", StringComparison.Ordinal)));

        // The disk cache keeps a Gitee view, and refuses one whose download URL was rewritten to another host.
        var cache = new ModViewCache(Path.Combine(Data, "mod-cache"));
        cache.SaveView(view.Source, view);
        var cached = cache.TryLoadView(view.Source);
        Assert.NotNull(cached);
        Assert.True(cached!.Publisher!.Source.IsGitee);
        Assert.Equal(8801, cached.Releases["zoom"].AssetId);
        Assert.Null(cache.TryLoadView(new ModSource("tutu-5456", "LocalExile-GM-Bridge")));
        Assert.Equal(ModTrust.Ready, ModOrigins.Evaluate(cached, null, cached.Releases["zoom"]));

        string cacheFile = Assert.Single(Directory.GetFiles(Path.Combine(Data, "mod-cache"), "repo-*.json"));
        File.WriteAllText(cacheFile, File.ReadAllText(cacheFile).Replace("https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/", "https://github.com/tutu-5456/LocalExile-GM-Bridge/releases/download/"));
        Assert.Null(cache.TryLoadView(view.Source));
    }

    [Fact]
    public async Task Gitee_release_install_verifies_sha256_sidecar_and_origin()
    {
        byte[] zipBytes = ZipOf(("zoom/mod.json", """{"id":"zoom","version":"1.0.0"}"""), ("zoom/zoom.dll", "assembly"));
        string sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));
        const string zip = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v1.0.0/zoom-1.0.0.zip";
        const string hash = zip + ".sha256";
        const string releaseJson = $$"""
            {"id":123001,"tag_name":"zoom-v1.0.0","prerelease":false,"body":"Notes","created_at":"2026-12-01T10:00:00+08:00",
             "assets":[{"name":"zoom-1.0.0.zip","browser_download_url":"{{zip}}"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"{{hash}}"}]}
            """;
        string attach = $$"""
            [{"id":8801,"name":"zoom-1.0.0.zip","size":{{zipBytes.Length}},"browser_download_url":"{{zip}}"},
             {"id":8802,"name":"zoom-1.0.0.zip.sha256","size":70,"browser_download_url":"{{hash}}"}]
            """;
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/tags/zoom-v1.0.0" => Json(releaseJson),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/tags/zoom-v0.9.0" => Json("""{"id":123000,"tag_name":"zoom-v0.9.0","prerelease":false,"assets":[{"name":"zoom-0.9.0.zip","browser_download_url":"https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v0.9.0/zoom-0.9.0.zip"}]}"""),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/123001/attach_files?per_page=100" => Json(attach),
            zip => new(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) },
            hash => new(HttpStatusCode.OK) { Content = new StringContent($"{sha}  zoom-1.0.0.zip\n") },
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);
        var source = GiteeSource();

        var release = await ModRepository.ReadReleaseByTagAsync(client, source, "zoom-v1.0.0");
        Assert.NotNull(release);
        Assert.Equal(8801, release!.AssetId);
        Assert.Equal(8802, release.HashAssetId);
        Assert.True(release.Identified);

        // A release without its .sha256 sidecar cannot be verified from the Gitee API, so it is not offered.
        Assert.Null(await ModRepository.ReadReleaseByTagAsync(client, source, "zoom-v0.9.0"));
        Assert.Null(await ModRepository.ReadReleaseByTagAsync(client, source, "missing-v9.9.9"));

        var publisher = new ModPublisher(52460112, 18064321, source);
        var staged = await ModRepository.DownloadReleaseAsync(client, release, null, default);
        try
        {
            Assert.Equal("zoom", staged.Id);
            Assert.Equal("1.0.0", staged.Version);
            Assert.Equal(sha, staged.Sha256);
            Assert.Equal("Binaries", staged.Target);
            File.WriteAllText(Path.Combine(staged.Folder, "zoom.dll"), "assembly");
            var origin = new ModOrigin(1, ModOrigins.ServerKey(_root), "zoom", staged.Version, "Binaries", "manual",
                publisher, ReleaseEvidence.From(release, staged.Sha256));
            Assert.NotEmpty(ModOrigins.Prepare(Data, origin));
        }
        finally { ModRepository.Discard(staged); }
    }

    [Fact]
    public async Task Gitee_source_archive_download_sends_the_agent_gitee_expects()
    {
        byte[] archive = ZipOf(
            ("LocalExile-GM-Bridge-main/mods/zoom/mod.json", """{"id":"zoom","version":"1.0.0","type":"project"}"""),
            ("LocalExile-GM-Bridge-main/mods/zoom/zoom.csproj", "<Project />"),
            ("LocalExile-GM-Bridge-main/mods/other/mod.json", """{"id":"other","version":"1.0.0"}"""));
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/repository/archive/main.zip" => new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) },
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);
        var listing = new ModListing("zoom", "Zoom", "", "a", "1.0.0", "feature", true, "mods/zoom", [], false);

        var staged = await ModRepository.DownloadSourceAsync(client, GiteeSource(), listing, null, default);
        try
        {
            Assert.Equal("1.0.0", staged.Version);
            Assert.Equal("Source", staged.Target);
            Assert.True(File.Exists(Path.Combine(staged.Folder, "mod.json")));
            Assert.True(File.Exists(Path.Combine(staged.Folder, "zoom.csproj")));
            Assert.False(File.Exists(Path.Combine(staged.Folder, "other", "mod.json")));
            var request = Assert.Single(stub.Requests);
            Assert.Equal(ModSource.GiteeArchiveUserAgent, request.Agent);
        }
        finally { ModRepository.Discard(staged); }
    }

    [Fact]
    public void ParseForHost_defaults_bare_names_to_the_chosen_host_and_refuses_the_other()
    {
        var gitee = ModSource.ParseForHost("tutu-5456/LocalExile-GM-Bridge", ModSource.Gitee);
        Assert.NotNull(gitee);
        Assert.Equal("gitee.com/tutu-5456/LocalExile-GM-Bridge", gitee.Selection);
        Assert.Equal("https://gitee.com/tutu-5456/LocalExile-GM-Bridge", gitee.Page);
        Assert.Equal("gitee.com/tutu-5456/LocalExile-GM-Bridge/tree/dev",
            ModSource.ParseForHost("tutu-5456/LocalExile-GM-Bridge/tree/dev", ModSource.Gitee)!.Selection);
        Assert.Equal("gitee.com/tutu-5456/LocalExile-GM-Bridge",
            ModSource.ParseForHost("https://www.gitee.com/tutu-5456/LocalExile-GM-Bridge.git", ModSource.Gitee)!.Selection);
        Assert.Null(ModSource.ParseForHost("https://github.com/tutu-5456/LocalExile-GM-Bridge", ModSource.Gitee));
        Assert.Null(ModSource.ParseForHost("https://gitee.com/", ModSource.Gitee));
        Assert.Null(ModSource.ParseForHost("", ModSource.Gitee));
        Assert.Null(ModSource.ParseForHost("https://gitlab.com/tutu-5456/LocalExile-GM-Bridge", ModSource.Gitee));

        var github = ModSource.ParseForHost("tutu-5456/LocalExile-GM-Bridge", ModSource.GitHub);
        Assert.NotNull(github);
        Assert.Equal("github.com", github.Host);
        Assert.Equal("tutu-5456/LocalExile-GM-Bridge", github.Selection);
        Assert.Null(ModSource.ParseForHost("https://gitee.com/tutu-5456/LocalExile-GM-Bridge", ModSource.GitHub));
        Assert.Null(ModSource.ParseForHost("https://gitlab.com/tutu-5456/LocalExile-GM-Bridge", ModSource.GitHub));
    }

    [Fact]
    public async Task Gitee_release_download_urls_must_stay_on_its_own_download_path()
    {
        const string prefix = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/";
        const string path = "zoom-v1.0.0/zoom-1.0.0.zip";
        string[] badPairs =
        [
            """{"name":"zoom-1.0.0.zip","browser_download_url":"https://api.github.com/repos/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v1.0.0/zoom-1.0.0.zip"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"https://api.github.com/x.sha256"}""",
            $$"""{"name":"zoom-1.0.0.zip","browser_download_url":"http://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/{{path}}"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"http://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/{{path}}.sha256"}""",
            $$"""{"name":"zoom-1.0.0.zip","browser_download_url":"{{prefix}}{{path}}?download=1"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"{{prefix}}{{path}}.sha256"}""",
            $$"""{"name":"zoom-1.0.0.zip","browser_download_url":"https://gitee.com/other/LocalExile-GM-Bridge/releases/download/{{path}}"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"https://gitee.com/other/LocalExile-GM-Bridge/releases/download/{{path}}.sha256"}""",
            $$"""{"name":"zoom-1.0.0.zip","browser_download_url":"{{prefix}}zoom-v0.1.0/zoom-1.0.0.zip"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"{{prefix}}zoom-v0.1.0/zoom-1.0.0.zip.sha256"}""",
            $$"""{"name":"zoom-1.0.0.zip","browser_download_url":"{{prefix}}{{path}}"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"{{prefix}}{{path}}.sha256?token=1"}""",
        ];
        string releases = "[" + string.Join(",", badPairs.Select((assets, index) =>
            $$"""{"id":{{1000 + index}},"tag_name":"zoom-v1.0.0","assets":[{{assets}}]}""")) + "]";
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge" => Json(RepoMeta),
            "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/raw/main/mods.json" => new(HttpStatusCode.OK) { Content = new StringContent(IndexJson) },
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases?per_page=100" => Json(releases),
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, GiteeSource());
        Assert.True(view.HistoryComplete);
        Assert.Empty(view.History);
        Assert.DoesNotContain(stub.Requests, r => r.Url.Contains("/attach_files", StringComparison.Ordinal) || r.Url.Contains("api.github.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Gitee_release_and_attach_file_pages_follow_total_page()
    {
        const string zip1 = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v1.0.0/zoom-1.0.0.zip";
        const string zip2 = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v2.0.0/zoom-2.0.0.zip";
        string page1 = $$"""[{"id":111,"tag_name":"zoom-v1.0.0","assets":[{"name":"zoom-1.0.0.zip","browser_download_url":"{{zip1}}"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"{{zip1}}.sha256"}]}]""";
        string page2 = $$"""[{"id":222,"tag_name":"zoom-v2.0.0","assets":[{"name":"zoom-2.0.0.zip","browser_download_url":"{{zip2}}"},{"name":"zoom-2.0.0.zip.sha256","browser_download_url":"{{zip2}}.sha256"}]}]""";
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge" => Json(RepoMeta),
            "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/raw/main/mods.json" => new(HttpStatusCode.OK) { Content = new StringContent(IndexJson) },
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases?per_page=100" => Json(page1, ("total_page", "2")),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases?per_page=100&page=2" => Json(page2, ("total_page", "2")),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/111/attach_files?per_page=100" => Json("""[{"id":1,"name":"notes.txt"}]""", ("total_page", "2")),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/111/attach_files?per_page=100&page=2" => Json($$"""[{"id":8801,"name":"zoom-1.0.0.zip","size":10},{"id":8802,"name":"zoom-1.0.0.zip.sha256","size":64}]""", ("total_page", "2")),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/222/attach_files?per_page=100" => Json("""[{"id":9901,"name":"zoom-2.0.0.zip","size":20},{"id":9902,"name":"zoom-2.0.0.zip.sha256","size":64}]""", ("total_page", "1")),
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, GiteeSource());
        Assert.True(view.HistoryComplete);
        var history = Assert.Single(view.History).Value;
        Assert.Equal(["2.0.0", "1.0.0"], history.Select(r => r.Version.ToString()).ToArray());
        Assert.Contains(stub.Requests, r => r.Url.EndsWith("/releases?per_page=100&page=2", StringComparison.Ordinal));
        Assert.Contains(stub.Requests, r => r.Url.EndsWith("/releases/111/attach_files?per_page=100&page=2", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Gitee_attach_file_errors_are_surfaced_not_cached_as_complete(HttpStatusCode status)
    {
        const string zip = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v1.0.0/zoom-1.0.0.zip";
        string releases = $$"""[{"id":111,"tag_name":"zoom-v1.0.0","assets":[{"name":"zoom-1.0.0.zip","browser_download_url":"{{zip}}"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"{{zip}}.sha256"}]}]""";
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge" => Json(RepoMeta),
            "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/raw/main/mods.json" => new(HttpStatusCode.OK) { Content = new StringContent(IndexJson) },
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases?per_page=100" => Json(releases),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/111/attach_files?per_page=100" => new(status),
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, GiteeSource());
        Assert.NotNull(view.ReleasesError);
        Assert.False(view.HistoryComplete);
        Assert.Empty(view.History);
        var cache = new ModViewCache(Path.Combine(Data, "mod-cache"));
        cache.SaveView(view.Source, view);
        string cacheFolder = Path.Combine(Data, "mod-cache");
        Assert.True(!Directory.Exists(cacheFolder) || Directory.GetFiles(cacheFolder).Length == 0);
    }

    [Fact]
    public async Task Gitee_attach_files_404_is_absent_not_an_error()
    {
        const string zip = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v1.0.0/zoom-1.0.0.zip";
        string releases = $$"""[{"id":111,"tag_name":"zoom-v1.0.0","assets":[{"name":"zoom-1.0.0.zip","browser_download_url":"{{zip}}"},{"name":"zoom-1.0.0.zip.sha256","browser_download_url":"{{zip}}.sha256"}]}]""";
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge" => Json(RepoMeta),
            "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/raw/main/mods.json" => new(HttpStatusCode.OK) { Content = new StringContent(IndexJson) },
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases?per_page=100" => Json(releases),
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, GiteeSource());
        Assert.Null(view.ReleasesError);
        Assert.True(view.HistoryComplete);
        Assert.Empty(view.History);
    }

    [Fact]
    public async Task Gitee_refresh_skips_malformed_entries_and_duplicate_attach_names()
    {
        const string dupZip = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/dup-v1.0.0/dup-1.0.0.zip";
        const string goodZip = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/good-v1.0.0/good-1.0.0.zip";
        string releases = $$"""
            [null, 7, "text",
             {"id":101,"tag_name":"dup-v1.0.0","assets":[42,{"name":123},{"name":"other.zip","browser_download_url":[]},
               {"name":"dup-1.0.0.zip","browser_download_url":"{{dupZip}}"},{"name":"dup-1.0.0.zip.sha256","browser_download_url":"{{dupZip}}.sha256"}]},
             {"id":102,"tag_name":"good-v1.0.0","assets":[{"name":"good-1.0.0.zip","browser_download_url":"{{goodZip}}"},
               {"name":"good-1.0.0.zip.sha256","browser_download_url":"{{goodZip}}.sha256"}]},
             {"id":103,"tag_name":5,"assets":"not-an-array"}]
            """;
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge" => Json(RepoMeta),
            "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/raw/main/mods.json" => new(HttpStatusCode.OK) { Content = new StringContent(IndexJson) },
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases?per_page=100" => Json(releases),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/101/attach_files?per_page=100" => Json("""[{"id":1,"name":"dup-1.0.0.zip"},{"id":2,"name":"dup-1.0.0.zip"},{"id":3,"name":"dup-1.0.0.zip.sha256"}]"""),
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/102/attach_files?per_page=100" => Json("""[{"id":8801,"name":"good-1.0.0.zip","size":10},{"id":8802,"name":"good-1.0.0.zip.sha256","size":64}]"""),
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, GiteeSource());
        Assert.Null(view.ReleasesError);
        Assert.True(view.HistoryComplete);
        var release = Assert.Single(Assert.Single(view.History).Value);
        Assert.Equal("good", release.Id);
    }

    [Fact]
    public async Task Gitee_duplicate_json_properties_are_refused()
    {
        var stub = new Stub(request => request.RequestUri!.AbsoluteUri switch
        {
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge" => Json(RepoMeta),
            "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/raw/main/mods.json" => new(HttpStatusCode.OK) { Content = new StringContent(IndexJson) },
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases?per_page=100" => Json("""[{"id":1,"id":2,"tag_name":"zoom-v1.0.0","assets":[]}]"""),
            _ => new(HttpStatusCode.NotFound),
        });
        using var client = new HttpClient(stub);

        var view = await ModRepository.ReadAsync(client, GiteeSource());
        Assert.NotNull(view.ReleasesError);
        Assert.False(view.HistoryComplete);
    }

    [Theory]
    [InlineData("tutu-5456/..")]
    [InlineData("tutu-5456/.")]
    [InlineData("tutu-5456/.git")]
    [InlineData("tutu-5456/LocalExile-GM-Bridge.git")]
    [InlineData("tutu-5456/LocalExile-GM-Bridge?x=1")]
    [InlineData("tutu-5456/LocalExile-GM-Bridge#tag")]
    [InlineData("tutu-5456/LocalExile-GM-Bridge ")]
    [InlineData("tutu-5456/Other")]
    [InlineData("other/LocalExile-GM-Bridge")]
    [InlineData("tutu-5456/LocalExile-GM-Bridge/extra")]
    public async Task Gitee_publisher_rejects_malformed_full_names(string fullName)
    {
        string json = System.Text.Json.JsonSerializer.Serialize(new
        {
            id = 52460112,
            full_name = fullName,
            @private = false,
            owner = new { id = 18064321, login = "tutu-5456" },
        });
        var stub = new Stub(_ => Json(json));
        using var client = new HttpClient(stub);
        await Assert.ThrowsAsync<InvalidDataException>(() => ModRepository.PublisherAsync(client, GiteeSource(), default));
    }

    [Fact]
    public void Parse_normalizes_uppercase_host_and_ParseForHost_rejects_unknown_hosts()
    {
        var upper = ModSource.Parse("HTTPS://WWW.GITEE.COM/OwnerRepo/MyMod");
        Assert.NotNull(upper);
        Assert.Equal(ModSource.Gitee, upper.Host);
        Assert.Equal("OwnerRepo", upper.Owner);
        Assert.Equal("MyMod", upper.Name);
        Assert.Equal("gitee.com/OwnerRepo/MyMod", upper.Selection);
        Assert.Null(ModSource.Parse("https://github.com/owner/.git"));
        Assert.Null(ModSource.ParseForHost("owner/name", "gitlab.com"));
        Assert.Null(ModSource.ParseForHost("owner/name", ""));
        Assert.Equal("gitee.com/owner/name", ModSource.ParseForHost("owner/name", "GITEE.COM")!.Selection);
    }

    [Fact]
    public void Gitee_and_GitHub_origins_do_not_share_trust_or_icons()
    {
        var gitee = GiteeSource();
        var github = ModSource.Parse("https://github.com/tutu-5456/LocalExile-GM-Bridge")!;
        Assert.NotEqual(ModRepository.IconFile(github, "zoom"), ModRepository.IconFile(gitee, "zoom"));
        const string zip = "https://gitee.com/tutu-5456/LocalExile-GM-Bridge/releases/download/zoom-v1.0.0/zoom-1.0.0.zip";
        var release = new ModRelease("zoom", ReleaseVersion.Parse("1.0.0")!, "zoom-v1.0.0", gitee.Page + "/releases/tag/zoom-v1.0.0",
            "zoom-1.0.0.zip", zip, 10, new string('a', 64), null) { ReleaseId = 123001, AssetId = 8801 };
        var listing = new ModListing("zoom", "Zoom", "", "a", "1.0.0", "feature", true, "mods/zoom", [], false);
        var view = new ModRepositoryView(gitee, [listing],
            new Dictionary<string, IReadOnlyList<ModRelease>> { ["zoom"] = [release] }, DateTimeOffset.Now)
        {
            Publisher = new ModPublisher(52460112, 18064321, gitee),
        };
        var origin = new ModOrigin(1, ModOrigins.ServerKey(_root), "zoom", "1.0.0", "Binaries", "manual",
            new ModPublisher(52460112, 18064321, github), ReleaseEvidence.From(release));
        var entry = new ModEntry("zoom", "1.0.0", "feature", [], true, "", "",
            Path.Combine(_root, "Mods", "Binaries", "zoom"), "", "fp") { Origin = origin };
        Assert.Equal(ModTrust.Conflict, ModOrigins.Evaluate(view, entry, release));
    }
}
