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

    static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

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
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/123001/attach_files" => Json(attach),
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
        Assert.Equal(1, stub.Requests.Count(r => r.Url.EndsWith("/attach_files", StringComparison.Ordinal)));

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
            "https://gitee.com/api/v5/repos/tutu-5456/LocalExile-GM-Bridge/releases/123001/attach_files" => Json(attach),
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
}
