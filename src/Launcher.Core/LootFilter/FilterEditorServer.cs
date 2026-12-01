using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Launcher.Core.LootFilter;

/// <summary>
/// The loot filter editor: a page in the player's browser, served by Waypoint on localhost, the same on Windows and Linux.
/// The address carries a random token, so no other page can reach it. The page reads the option file's sections and rules
/// with the base filter's current state, sends back the player's changes, and asks for the filter to be written into the
/// game's filter folder. Nothing else on the machine is touched.
/// </summary>
public sealed partial class FilterEditorServer : IDisposable
{
    readonly HttpListener _listener = new();
    readonly HttpClient _http;
    readonly Func<string?> _checkout;
    readonly Func<string> _game;
    readonly string _dataFolder, _token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly Dictionary<string, FilterDocument> _bases = [];
    readonly FilterLibrary _library;
    (string? Checkout, ClientItemNames Names)? _names;
    IReadOnlyList<OptionChapter>? _chapters;
    ItemCatalog? _catalog;
    (string Key, FilterDocument Filter)? _applied;
    // The filter the request at hand names: requests run one at a time.
    string _id = "";
    FilterCustomization _customization = new();

    /// <param name="gameFolder">Where the game looks for .filter files (Documents\My Games\Path of Exile), asked each time.</param>
    /// <param name="dataFolder">Waypoint's own folder for the player's customization, the downloads and the decoded sounds.</param>
    /// <param name="checkout">The LocalExile checkout Waypoint runs, asked each time: its client's ItemFilter.bank has the
    /// sounds, and its mods' loot-filter.json files their rules and items (<see cref="ModFilters"/>).</param>
    public FilterEditorServer(Func<string> gameFolder, string dataFolder, HttpClient http, Func<string?> checkout)
    {
        (_game, _dataFolder, _http, _checkout) = (gameFolder, dataFolder, http, checkout);
        _library = new FilterLibrary(Path.Combine(dataFolder, "filters"));
        int port = FreePort();
        Url = $"http://localhost:{port}/{_token}/";
        _listener.Prefixes.Add(Url);
    }

    public string Url { get; }

    string GameFolder => _game();

    /// <summary>The file a customization is written to: named so the player tells it apart from retail's filters, which
    /// share the folder.</summary>
    public static string OutputName(string name)
    {
        var clean = new string(name.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').ToArray()).Trim();
        return $"LocalExile - {(clean.Length > 0 ? clean : "filter")}.filter";
    }

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(Serve);
    }

    async Task Serve()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException) { return; }
            _ = Task.Run(() => Handle(context));
        }
    }

    async Task Handle(HttpListenerContext context)
    {
        var (request, response) = (context.Request, context.Response);
        try
        {
            string path = request.Url!.AbsolutePath;
            string prefix = $"/{_token}/";
            if (!path.StartsWith(prefix, StringComparison.Ordinal)) { response.StatusCode = 404; return; }
            string route = path[prefix.Length..];
            await _gate.WaitAsync();
            try
            {
                if (route.StartsWith("api/", StringComparison.Ordinal)) Open(request.QueryString["filter"]);
                switch (request.HttpMethod, route)
                {
                    case ("GET", ""): await Send(response, "text/html; charset=utf-8", Page()); break;
                    case ("GET", "api/model"): await Send(response, "application/json", (await Model()).ToJsonString()); break;
                    case ("PUT", "api/customization"): await Send(response, "application/json", (await Save(await Body(request))).ToJsonString()); break;
                    case ("POST", "api/filters"): await Send(response, "application/json", Create(JsonNode.Parse(await Body(request)) as JsonObject ?? []).ToJsonString()); break;
                    case ("DELETE", "api/filters"): _library.Delete(_id); await Send(response, "application/json", "{}"); break;
                    case ("GET", "api/files"): await Send(response, "application/json", Files().ToJsonString()); break;
                    case ("POST", "api/import"): await Send(response, "application/json", (await Import(JsonNode.Parse(await Body(request)) as JsonObject ?? [])).ToJsonString()); break;
                    case ("GET", "api/items"): await Send(response, "application/json", (await Items()).ToJsonString()); break;
                    case ("POST", "api/simulate"): await Send(response, "application/json", (await Simulate(JsonNode.Parse(await Body(request)) as JsonObject ?? [])).ToJsonString()); break;
                    case ("POST", "api/identify"): await Send(response, "application/json", (await Identify(JsonNode.Parse(await Body(request)) as JsonObject ?? [])).ToJsonString()); break;
                    case ("GET", "api/sounds"): await Send(response, "application/json", (await Sounds()).ToJsonString()); break;
                    case ("GET", _) when route.StartsWith("sound/", StringComparison.Ordinal): await SendSound(response, route["sound/".Length..]); break;
                    case ("GET", "custom-sound"): await SendCustomSound(response, request.QueryString["file"]); break;
                    case ("POST", "api/write"): await Send(response, "application/json", (await Write()).ToJsonString()); break;
                    default: response.StatusCode = 404; break;
                }
            }
            finally { _gate.Release(); }
        }
        catch (Exception e)
        {
            response.StatusCode = 500;
            await Send(response, "application/json", new JsonObject { ["error"] = e.Message }.ToJsonString());
        }
        finally { response.Close(); }
    }

    async Task<FilterDocument> Base(string strictness)
    {
        if (!_bases.TryGetValue(strictness, out var doc))
            _bases[strictness] = doc = FilterDocument.Parse(await FilterSources.ReadAsync(_http, FilterSources.For(strictness)));
        return doc;
    }

    async Task<IReadOnlyList<OptionChapter>> Chapters() =>
        _chapters ??= OptionFile.Parse(await FilterSources.ReadAsync(_http, FilterSources.Options));

    /// <summary>The mods the checkout has on that have a loot-filter.json, and what is wrong with the others.</summary>
    (List<ModFilter> Mods, List<string> Problems) Mods()
    {
        var problems = new List<string>();
        return (ModFilters.Read(_checkout(), problems), problems);
    }

    /// <summary>The option file's chapters, and the Mods chapter when a mod has rules or items.</summary>
    async Task<IReadOnlyList<OptionChapter>> Chapters(IReadOnlyList<ModFilter> mods) =>
        ModFilters.Chapter(mods, L.Text("Mods")) is { } chapter ? [.. await Chapters(), chapter] : await Chapters();

    /// <summary>NeverSink's filter at the chosen strictness with the mods' rules and items: what the player's changes apply to.</summary>
    async Task<FilterDocument> Prepared(IReadOnlyList<ModFilter> mods, List<string> problems)
    {
        // Made for 3.29, the base fits its client as it is; for another client, what that lacks goes first.
        var filter = FilterDocument.Parse(FilterConverter.Convert((await Base(_customization.Strictness)).ToString(), await Names()).Text);
        ModFilters.Apply(filter, mods, problems);
        return filter;
    }

    /// <summary>The editor's model: the sections and rules, each rule with the base filter's state, and the player's changes.</summary>
    async Task<JsonObject> Model()
    {
        var (mods, problems) = Mods();
        Dictionary<string, FilterBlock> blocks = [];
        IReadOnlyList<OptionChapter> chapters = [];
        string? error = null;
        // Without the base filter the page still has its words and the player's filters, one of which may be at hand.
        try { (blocks, chapters) = ((await Prepared(mods, problems)).ByKey(), await Chapters(mods)); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
            error = L.Text("The base filter could not be downloaded; it is needed once. Check the connection and load the page again. ({0})", e.Message);
        }
        var modItems = mods.SelectMany(m => m.Items).GroupBy(i => i.Tier, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(i => i.BaseType).ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        JsonNode? Node(OptionNode node) => node switch
        {
            OptionChapter c => new JsonObject { ["kind"] = "chapter", ["title"] = c.Title, ["children"] = Nodes(c.Children) },
            OptionSection s => new JsonObject { ["kind"] = "section", ["title"] = s.Title, ["children"] = Nodes(s.Children) },
            OptionText t => new JsonObject { ["kind"] = t.Kind, ["text"] = t.Text, ["details"] = t.Details },
            OptionRule r when blocks.TryGetValue(r.Key, out var block) => Rule(r, block, modItems.GetValueOrDefault(r.Key) ?? []),
            OptionUnsupported u => new JsonObject { ["kind"] = "unsupported", ["name"] = u.Name },
            _ => null,
        };
        JsonArray Nodes(IReadOnlyList<OptionNode> nodes) => new(nodes.Select(Node).Where(n => n is not null).ToArray());
        return new JsonObject
        {
            ["version"] = FilterSources.Version,
            ["soundFiles"] = new JsonArray(CustomSounds.In(GameFolder).Select(s => (JsonNode)s).ToArray()),
            ["folder"] = GameFolder,
            ["filter"] = _id,
            ["filters"] = new JsonArray(_library.All().Select(e => (JsonNode)new JsonObject { ["id"] = e.Id, ["name"] = e.Filter.Name }).ToArray()),
            ["strictness"] = new JsonArray(FilterSources.Strictness.Select(s => (JsonNode)new JsonArray(s.Id, L.Text(s.Name), L.Text(s.About))).ToArray()),
            ["output"] = Path.Combine(GameFolder, OutputName(_customization.Name)),
            ["customization"] = JsonNode.Parse(_customization.ToJson()),
            ["chapters"] = Nodes(chapters),
            ["error"] = error,
            ["modProblems"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray()),
            ["texts"] = Texts(),
        };
    }

    static JsonObject Rule(OptionRule rule, FilterBlock block, HashSet<string> modItems)
    {
        var items = rule.TierList is null ? null : FilterSyntax.List(block.Find(rule.TierStat)?.Value ?? "").Values;
        return new()
        {
        ["kind"] = "rule",
        ["id"] = rule.Id,
        ["title"] = rule.Title,
        ["buttons"] = rule.Buttons,
        ["controls"] = new JsonArray(rule.Controls.Select(c => (JsonNode)c).ToArray()),
        ["tierList"] = rule.TierList,
        ["tierStat"] = rule.TierStat,
        ["description"] = rule.Description,
        ["action"] = block.Disabled ? "Disable" : block.Action,
        ["lines"] = new JsonArray(block.Lines.Where(l => !l.IsBlank).Select(l => (JsonNode)new JsonArray(l.Keyword, l.Value)).ToArray()),
        ["items"] = items is null ? null : new JsonArray(items.Select(v => (JsonNode)v).ToArray()),
        ["modItems"] = items is null ? null : new JsonArray(items.Where(modItems.Contains).Select(v => (JsonNode)v).ToArray()),
        };
    }

    /// <summary>Makes the named filter the one this request is about; without a name, the first, made if there is none.</summary>
    void Open(string? id)
    {
        var all = _library.All();
        var entry = id is null ? all.FirstOrDefault() : all.FirstOrDefault(e => e.Id == id) ?? throw new InvalidDataException(L.Text("This filter is gone. Load the page again."));
        _customization = entry?.Filter ?? new();
        _id = entry?.Id ?? _library.Save(null, _customization);
        if (!FilterSources.Strictness.Any(s => s.Id == _customization.Strictness)) _customization.Strictness = new FilterCustomization().Strictness;
    }

    bool Written(string file) => File.Exists(Path.Combine(GameFolder, file));

    async Task<JsonObject> Save(string json)
    {
        var customization = FilterCustomization.FromJson(json);
        foreach (var id in customization.Rules.Where(r => r.Value.IsEmpty).Select(r => r.Key).ToList()) customization.Rules.Remove(id);
        if (!FilterSources.Strictness.Any(s => s.Id == customization.Strictness)) throw new InvalidDataException("Unknown strictness.");
        if (customization.Strictness != _customization.Strictness) await Base(customization.Strictness);
        _library.Save(_id, customization, Written);
        return new JsonObject { ["name"] = customization.Name };
    }

    /// <summary>A new filter, or with "copy" a copy of the open one.</summary>
    JsonObject Create(JsonObject body)
    {
        var filter = (bool?)body["copy"] == true ? _customization : new FilterCustomization();
        return new JsonObject { ["id"] = _library.Save(null, filter, Written) };
    }

    /// <summary>The player's other filters, for Import: those in the game's folder and the ones synced to their account.</summary>
    List<FileInfo> Others()
    {
        var files = new List<FileInfo>();
        var folder = new DirectoryInfo(GameFolder);
        if (folder.Exists) files.AddRange(folder.EnumerateFiles("*.filter").Where(f => !f.Name.StartsWith("LocalExile - ", StringComparison.OrdinalIgnoreCase)));
        var online = new DirectoryInfo(Path.Combine(GameFolder, "OnlineFilters"));
        if (online.Exists) files.AddRange(online.EnumerateFiles());
        return [.. files.OrderByDescending(f => f.LastWriteTimeUtc)];
    }

    JsonArray Files() => new(Others().Select(f => (JsonNode)new JsonArray(f.FullName, SyncedName(f) ?? Path.GetFileNameWithoutExtension(f.Name))).ToArray());

    /// <summary>A synced filter's file has an id for a name; its own is in its "#name:" header line.</summary>
    static string? SyncedName(FileInfo file) =>
        file.Directory?.Name == "OnlineFilters" && File.ReadLines(file.FullName).Take(12).FirstOrDefault(l => l.StartsWith("#name:", StringComparison.Ordinal)) is { } line
            ? line[6..].Trim() : null;

    /// <summary>
    /// A filter made elsewhere ("file" from the list, or "name" and "text"). One with NeverSink's tags opens as a filter of the
    /// editor's own. With "convert", or without the tags, a copy the client loads goes straight into the game's folder.
    /// </summary>
    async Task<JsonObject> Import(JsonObject body)
    {
        string name = (string?)body["name"] ?? "", text = (string?)body["text"] ?? "";
        if ((string?)body["file"] is { } path)
        {
            var file = Others().FirstOrDefault(f => f.FullName == path) ?? throw new FileNotFoundException(path);
            (name, text) = (SyncedName(file) ?? Path.GetFileNameWithoutExtension(file.Name), await File.ReadAllTextAsync(path));
        }
        // A synced filter starts with its own "#key:value" lines, which would make the copy look synced too.
        if (text.StartsWith("#Online Item Filter", StringComparison.Ordinal))
            text = string.Join('\n', text.Split('\n').Skip(1).SkipWhile(l => SyncedHeader().IsMatch(l)));
        if (!FilterDocument.Parse(text).Blocks.Any()) throw new InvalidDataException(L.Text("This file is not a loot filter."));
        var names = await Names();
        if (!names.Read) throw new InvalidOperationException(L.Text("Waypoint has no LocalExile folder with the client's item names yet, so it cannot check another filter."));
        string strictness = FilterImport.Strictness(text);
        var theirs = FilterDocument.Parse(text);
        var @base = await Base(strictness);
        if ((bool?)body["convert"] != true && FilterImport.Opens(theirs, @base))
        {
            var filter = FilterImport.Read(theirs, @base, OptionFile.Rules(await Chapters()), names);
            (filter.Name, filter.Strictness) = (name.Length > 0 ? name : filter.Name, strictness);
            return new JsonObject { ["id"] = _library.Save(null, filter, Written), ["changes"] = filter.Rules.Count };
        }
        var converted = FilterConverter.Convert(text, names);
        if (converted.DisabledRules * 4 > theirs.Blocks.Count())
            throw new InvalidDataException(L.Text("Most of this filter is for things this client does not have. It may be a Path of Exile 2 filter."));
        string target = Path.Combine(GameFolder, OutputName(name));
        for (int n = 2; File.Exists(target); n++) target = Path.Combine(GameFolder, OutputName($"{name} {n}"));
        var document = FilterDocument.Parse(converted.Text);
        LegacyItems.KeepShown(document, names);
        var sounds = CustomSounds.MakeOptional(document, GameFolder);
        await WriteFile(target, document.ToString());
        return new JsonObject
        {
            ["sounds"] = new JsonArray(sounds.Select(s => (JsonNode)s).ToArray()),
            ["file"] = target, ["disabled"] = converted.DisabledRules,
            ["removed"] = new JsonArray(converted.Removed.Select(r => (JsonNode)r).ToArray()),
        };
    }

    async Task<ClientItemNames> Names()
    {
        string? checkout = _checkout();
        if (_names is null || _names.Value.Checkout != checkout) _names = (checkout, ClientItemNames.Load(checkout, [.. (await Catalog()).ByName.Keys]));
        return _names.Value.Names;
    }

    /// <summary>Takes items the client lacks out of the player's tiers, as after a move to another client, and names them.</summary>
    async Task<List<string>> LeaveOut(IReadOnlyList<ModFilter> mods)
    {
        var names = await Names();
        var modItems = mods.SelectMany(m => m.Items).Select(i => i.BaseType).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in OptionFile.Rules(await Chapters(mods)).Where(r => r.TierStat == "BaseType").DistinctBy(r => r.Id))
            if (_customization.Rules.TryGetValue(rule.Id, out var change) && change.Items is { } items)
                foreach (string item in items.Where(i => !modItems.Contains(i) && !names.Has(FilterNames.BaseType, i, rule.TierFlags.Contains('O'))).ToList())
                {
                    items.Remove(item);
                    gone.Add(item);
                }
        return [.. gone];
    }

    /// <summary>What in the player's own rules the client would refuse the whole filter over, in words; empty when it loads.</summary>
    async Task<List<string>> Problems()
    {
        var names = await Names();
        var problems = new List<string>();
        for (int n = 0; n < _customization.OwnRules.Count; n++)
        {
            string text = _customization.OwnRules[n].Text.Trim().Replace("\r", "");
            var converted = FilterConverter.Convert(text, names);
            string? bad = FilterConverter.Unreadable(text) ?? (converted.Removed.Count > 0 ? string.Join(", ", converted.Removed) : converted.Text != text ? text.Split('\n')[0] : null);
            if (bad is not null) problems.Add(L.Text("Your own rule {0} has something the game does not know: {1}", n + 1, bad));
        }
        return problems;
    }

    /// <summary>The base filter with the mods' parts and the player's changes: what Write puts in the game's folder.</summary>
    async Task<(FilterDocument Filter, List<string> Skipped)> Applied(IReadOnlyList<ModFilter> mods)
    {
        var filter = await Prepared(mods, []);
        var gone = await LeaveOut(mods);
        var skipped = _customization.ApplyTo(filter, OptionFile.Rules(await Chapters(mods)));
        ModFilters.Restore(filter, mods);
        LegacyItems.KeepShown(filter, await Names());
        return (filter, [.. skipped, .. gone]);
    }

    async Task<ItemCatalog> Catalog() => _catalog ??= ItemCatalog.Parse(await FilterSources.ReadAsync(_http, FilterSources.BaseTypes));

    /// <summary>Every base type's name and class, the mods' own included, for the page's item search.</summary>
    async Task<JsonArray> Items() =>
        new(ModFilters.Catalog(await Catalog(), Mods().Mods).With((await Names()).All(FilterNames.BaseType).Select(n => new CatalogItem("", n, 1, 1, 1, 0, 0, 0)))
            .ByName.Values.OrderBy(i => i.BaseType, StringComparer.OrdinalIgnoreCase).Select(i => (JsonNode)new JsonArray(i.BaseType, i.Class)).ToArray());

    /// <summary>
    /// Drops run through the player's filter as it is now: a preset's sample ({"preset":"currency","count":20}) or named
    /// base types ({"items":["Divine Orb"]}), at an area level. Each comes back with what the filter does and the rule that
    /// decides it.
    /// </summary>
    async Task<JsonObject> Simulate(JsonObject body)
    {
        int areaLevel = Math.Clamp((int?)body["areaLevel"] ?? 68, 1, 100);
        var mods = Mods().Mods;
        var filter = await Current(mods);
        var catalog = ModFilters.Catalog(await Catalog(), mods);
        var drops = body["items"] is JsonArray names
            ? DropSimulation.Named(names.Select(n => (string?)n).OfType<string>().Take(50), areaLevel, catalog)
            : DropSimulation.Generate((string?)body["preset"] ?? "mixed", Math.Clamp((int?)body["count"] ?? 20, 1, 100), areaLevel,
                (int?)body["seed"] ?? Environment.TickCount, await Prepared(mods, []), catalog);
        var rules = await RulesByKey(mods);
        return new JsonObject { ["drops"] = new JsonArray(drops.Select(item => (JsonNode)Drop(item, FilterMatcher.Match(filter, item, areaLevel), rules)).ToArray()) };
    }

    async Task<FilterDocument> Current(IReadOnlyList<ModFilter> mods)
    {
        string key = _customization.ToJson() + System.Text.Json.JsonSerializer.Serialize(mods);
        if (_applied?.Key != key) _applied = (key, (await Applied(mods)).Filter);
        return _applied.Value.Filter;
    }

    async Task<Dictionary<string, OptionRule>> RulesByKey(IReadOnlyList<ModFilter> mods) =>
        OptionFile.Rules(await Chapters(mods)).GroupBy(r => r.Key).ToDictionary(g => g.Key, g => g.First());

    /// <summary>An item and what the filter does with it, with the editor's rule that decides it (null when the deciding
    /// rule is one the option file does not show; "block" then names it by NeverSink's type and tier).</summary>
    static JsonObject Drop(SimItem item, FilterMatch match, Dictionary<string, OptionRule> rules)
    {
        var decider = match.Rules.LastOrDefault();
        var rule = decider?.Key is { } k && rules.TryGetValue(k, out var r) ? r : null;
        return new JsonObject
        {
            ["name"] = item.BaseType, ["class"] = item.Class, ["rarity"] = item.Rarity, ["stack"] = item.StackSize,
            ["visibility"] = match.Visibility,
            ["actions"] = new JsonObject(match.Actions.Select(a => KeyValuePair.Create(a.Key, (JsonNode?)a.Value))),
            ["rule"] = rule?.Id, ["ruleTitle"] = rule?.Title,
            ["block"] = Describe(decider),
        };
    }

    static string? Describe(FilterBlock? block) => block?.Key?.Replace(';', ' ') ?? block?.HeaderRest.TrimStart('#', ' ');

    /// <summary>An item the player copied in game (Ctrl+C): what the editor read from it and what the filter does with it,
    /// with every rule it passed through on the way (Continue rules first).</summary>
    async Task<JsonObject> Identify(JsonObject body)
    {
        string text = (string?)body["text"] ?? "";
        if (!ItemText.Looks(text)) throw new InvalidDataException(L.Text("An item copied in game starts with \"Item Class:\"; this text does not."));
        int areaLevel = Math.Clamp((int?)body["areaLevel"] ?? 68, 1, 100);
        var mods = Mods().Mods;
        var imported = ItemText.Parse(text, ModFilters.Catalog(await Catalog(), mods));
        var item = imported.Item;
        var match = FilterMatcher.Match(await Current(mods), item, areaLevel);
        var rules = await RulesByKey(mods);
        var drop = Drop(item, match, rules);
        if (imported.Name is { } name) drop["title"] = name;
        var facts = new List<string> { item.Class, item.Rarity };
        if (item.ItemLevel > 1) facts.Add(L.Text("Item level {0}", item.ItemLevel));
        if (item.StackSize > 1) facts.Add(L.Text("Stack {0}", item.StackSize));
        if (item.Quality > 0) facts.Add(L.Text("Quality {0}", item.Quality));
        if (item.MapTier > 0) facts.Add(L.Text("Map tier {0}", item.MapTier));
        if (item.GemLevel > 0) facts.Add(L.Text("Gem level {0}", item.GemLevel));
        if (item.SocketGroups.Count > 0) facts.Add(L.Text("Sockets {0}", string.Join(" ", item.SocketGroups)));
        if (!item.Identified) facts.Add(L.Text("Unidentified"));
        if (item.Corrupted) facts.Add(L.Text("Corrupted"));
        if (item.Mirrored) facts.Add(L.Text("Mirrored"));
        facts.AddRange(item.Influences);
        facts.AddRange(item.Flags);
        if (item.ExplicitMods.Count > 0) facts.Add(L.Text("Mods: {0}", string.Join(", ", item.ExplicitMods)));
        return new JsonObject
        {
            ["drop"] = drop,
            ["facts"] = new JsonArray(facts.Select(f => (JsonNode)f).ToArray()),
            ["notes"] = new JsonArray(imported.Notes.Select(n => (JsonNode)(n.Arg is null ? L.Text(n.Text) : L.Text(n.Text, n.Arg))).ToArray()),
            ["chain"] = new JsonArray(match.Rules.Select(b =>
            {
                var rule = b.Key is { } k && rules.TryGetValue(k, out var r) ? r : null;
                return (JsonNode)new JsonObject
                {
                    ["rule"] = rule?.Id, ["title"] = rule?.Title, ["block"] = Describe(b), ["action"] = b.Action,
                    ["continue"] = b.Find("Continue") is not null,
                };
            }).ToArray()),
            ["unsure"] = new JsonArray(match.Unsure.Select(b => b.Key is { } k && rules.TryGetValue(k, out var r) ? r : null).OfType<OptionRule>()
                .DistinctBy(r => r.Id).Select(r => (JsonNode)new JsonArray(r.Id, r.Title)).ToArray()),
        };
    }

    /// <summary>Which alert sounds the page can play: every id when the client's ItemFilter.bank decodes, else why not.</summary>
    async Task<JsonObject> Sounds()
    {
        try
        {
            await SoundFolder();
            return new JsonObject { ["ids"] = new JsonArray(FilterSounds.Ids.Select(i => (JsonNode)i).ToArray()) };
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or HttpRequestException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return new JsonObject { ["ids"] = new JsonArray(), ["error"] = e.Message };
        }
    }

    async Task<string> SoundFolder() => _checkout() is { Length: > 0 } checkout
        ? await FilterSounds.FolderAsync(_http, Path.Combine(checkout, "Client"), _dataFolder)
        : throw new InvalidOperationException(L.Text("Waypoint has no LocalExile checkout with a client yet."));

    async Task SendSound(HttpListenerResponse response, string id)
    {
        if (FilterSounds.Sample(Uri.UnescapeDataString(id)) is not { } sample) { response.StatusCode = 404; return; }
        string file = Path.Combine(await SoundFolder(), sample + ".wav");
        if (!File.Exists(file)) { response.StatusCode = 404; return; }
        await SendFile(response, "audio/wav", file);
    }

    /// <summary>A CustomAlertSound's file: only a sound file in the game's filter folder or below it.</summary>
    async Task SendCustomSound(HttpListenerResponse response, string? name)
    {
        string? file = name is { Length: > 0 } && CustomSounds.In(GameFolder).Contains(name.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase) ? Path.Combine(GameFolder, name) : null;
        string type = Path.GetExtension(name ?? "").ToLowerInvariant() switch { ".mp3" => "audio/mpeg", ".wav" => "audio/wav", ".ogg" => "audio/ogg", _ => "" };
        if (file is null || type.Length == 0 || !File.Exists(file)) { response.StatusCode = 404; return; }
        await SendFile(response, type, file);
    }

    static async Task SendFile(HttpListenerResponse response, string type, string file)
    {
        byte[] bytes = await File.ReadAllBytesAsync(file);
        response.ContentType = type;
        response.Headers["Cache-Control"] = "max-age=3600";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    /// <summary>Writes the player's filter into the game's folder: a fresh copy of the base filter with the mods' parts and
    /// the player's changes. The rules other mods wrote into the file themselves, between their marker lines, stay at its top.</summary>
    async Task<JsonObject> Write()
    {
        var (mods, problems) = Mods();
        if (await Problems() is { Count: > 0 } refused)
            throw new InvalidDataException(L.Text("Not saved to the game: it would refuse the filter. Fix this first.") + " " + string.Join(" ", refused));
        var (filter, skipped) = await Applied(mods);
        string file = Path.Combine(GameFolder, OutputName(_customization.Name));
        if (File.Exists(file))
            filter.Parts.InsertRange(0, ModFilters.Foreign(await File.ReadAllTextAsync(file), mods.Select(m => m.ModId)).Select(l => new FilterText(l)));
        var sounds = CustomSounds.MakeOptional(filter, GameFolder);
        await WriteFile(file, filter.ToString());
        return new JsonObject
        {
            ["sounds"] = new JsonArray(sounds.Select(s => (JsonNode)s).ToArray()),
            ["file"] = file, ["skipped"] = new JsonArray(skipped.Select(s => (JsonNode)s).ToArray()),
            ["modProblems"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray()),
        };
    }

    static async Task WriteFile(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        string temp = file + ".tmp";
        await File.WriteAllTextAsync(temp, text, new UTF8Encoding(false));
        File.Move(temp, file, overwrite: true);
    }

    static async Task<string> Body(HttpListenerRequest request)
    {
        using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    static async Task Send(HttpListenerResponse response, string type, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        response.ContentType = type;
        response.Headers["Cache-Control"] = "no-store";
        response.ContentLength64 = bytes.Length;
        await response.OutputStream.WriteAsync(bytes);
    }

    static string Page()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("LootFilter/editor.html")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>The page's own words, in the player's language. FilterBlade's section and rule titles stay in English.</summary>
    static JsonObject Texts() => new()
    {
        ["My filters"] = L.Text("My filters"),
        ["New"] = L.Text("New"),
        ["Duplicate"] = L.Text("Duplicate"),
        ["Delete"] = L.Text("Delete"),
        ["Import a filter"] = L.Text("Import a filter"),
        ["Check an item"] = L.Text("Check an item"),
        ["Save to game"] = L.Text("Save to game"),
        ["Saved to {0}."] = L.Text("Saved to {0}."),
        ["Open a filter made with FilterBlade or NeverSink's to keep editing it here. Any other filter is copied to the game with what this client does not know taken out."] = L.Text("Open a filter made with FilterBlade or NeverSink's to keep editing it here. Any other filter is copied to the game with what this client does not know taken out."),
        ["Open in the editor"] = L.Text("Open in the editor"),
        ["Convert and save to game"] = L.Text("Convert and save to game"),
        ["Or from a file:"] = L.Text("Or from a file:"),
        ["Your own rules"] = L.Text("Your own rules"),
        ["Imported; it runs before {0}"] = L.Text("Imported; it runs before {0}"),
        ["Rules in the game's own words, for what the tabs do not offer. New ones come first, before every other rule."] = L.Text("Rules in the game's own words, for what the tabs do not offer. New ones come first, before every other rule."),
        ["Add a rule"] = L.Text("Add a rule"),
        ["Not certain: the copied text does not say enough to tell whether these rules take it in game:"] = L.Text("Not certain: the copied text does not say enough to tell whether these rules take it in game:"),
        ["The game has no item called \"{0}\"."] = L.Text("The game has no item called \"{0}\"."),
        ["Did you mean {0}?"] = L.Text("Did you mean {0}?"),
        ["Delete \"{0}\" from Waypoint? A copy already saved to the game stays there."] = L.Text("Delete \"{0}\" from Waypoint? A copy already saved to the game stays there."),
        ["Opened with {0} changed rules."] = L.Text("Opened with {0} changed rules."),
        ["{0} rules turned off; names this client does not have: {1}"] = L.Text("{0} rules turned off; names this client does not have: {1}"),
        ["This editor is open in a newer tab. Load this page again to go on here."] = L.Text("This editor is open in a newer tab. Load this page again to go on here."),
        ["Your sound files"] = L.Text("Your sound files"),
        ["Your own sounds (.mp3, .wav or .ogg) go in {0}. Load this page again to see new ones."] = L.Text("Your own sounds (.mp3, .wav or .ogg) go in {0}. Load this page again to see new ones."),
        ["These sound files are not in the game's filter folder, so they stay silent: {0}"] = L.Text("These sound files are not in the game's filter folder, so they stay silent: {0}"),
        ["Left out, this game does not have them: {0}"] = L.Text("Left out, this game does not have them: {0}"),
        ["Loot filter"] = L.Text("Loot filter"),
        ["Strictness"] = L.Text("Strictness"),
        ["Filter name"] = L.Text("Filter name"),
        ["Temporary beams only"] = L.Text("Temporary beams only"),
        ["A beam that stays keeps a quiet looping sound near the item until it is picked up. A temporary beam shows only as the item drops, without the loop."] = L.Text("A beam that stays keeps a quiet looping sound near the item until it is picked up. A temporary beam shows only as the item drops, without the loop."),
        ["Search rules and items: a name, a tier, a class (press / to come back here)"] = L.Text("Search rules and items: a name, a tier, a class (press / to come back here)"),
        ["Drop preview"] = L.Text("Drop preview"),
        ["Area level"] = L.Text("Area level"),
        ["Items"] = L.Text("Items"),
        ["Show hidden"] = L.Text("Show hidden"),
        ["{0} rules"] = L.Text("{0} rules"),
        ["Where these items go, as a plain drop at area level {0}"] = L.Text("Where these items go, as a plain drop at area level {0}"),
        ["Decided by a rule the editor does not show: {0}"] = L.Text("Decided by a rule the editor does not show: {0}"),
        ["No rule matches it; the game shows it plainly."] = L.Text("No rule matches it; the game shows it plainly."),
        ["Currency"] = L.Text("Currency"),
        ["Valuable currency"] = L.Text("Valuable currency"),
        ["Uniques"] = L.Text("Uniques"),
        ["Divination cards"] = L.Text("Divination cards"),
        ["Map drop mix"] = L.Text("Map drop mix"),
        ["Sound {0}"] = L.Text("Sound {0}"),
        ["{0} hidden"] = L.Text("{0} hidden"),
        ["Show"] = L.Text("Show"),
        ["Hide"] = L.Text("Hide"),
        ["Disable"] = L.Text("Disable"),
        ["Changed"] = L.Text("Changed"),
        ["Reset"] = L.Text("Reset"),
        ["Font size"] = L.Text("Font size"),
        ["Text"] = L.Text("Text"),
        ["Border"] = L.Text("Border"),
        ["Background"] = L.Text("Background"),
        ["Sound"] = L.Text("Sound"),
        ["Volume"] = L.Text("Volume"),
        ["Minimap icon"] = L.Text("Minimap icon"),
        ["Beam"] = L.Text("Beam"),
        ["Temporary"] = L.Text("Temporary"),
        ["None"] = L.Text("None"),
        ["Move to"] = L.Text("Move to"),
        ["Add item"] = L.Text("Add item"),
        ["Remove"] = L.Text("Remove"),
        ["Any"] = L.Text("Any"),
        ["Conditions"] = L.Text("Conditions"),
        ["Changes saved"] = L.Text("Changes saved"),
        ["A mod's loot filter part was left out: {0}"] = L.Text("A mod's loot filter part was left out: {0}"),
        ["Put in this tier by a mod"] = L.Text("Put in this tier by a mod"),
        ["Play alert sounds"] = L.Text("Play alert sounds"),
        ["Each item is a plain drop: no mods, influence or sockets. Click a label to open the rule that decides it."] = L.Text("Each item is a plain drop: no mods, influence or sockets. Click a label to open the rule that decides it."),
        ["Alert sounds are not available: {0}"] = L.Text("Alert sounds are not available: {0}"),
        ["Play sound"] = L.Text("Play sound"),
        ["Paste an item copied in game with Ctrl+C (Ctrl+Alt+C adds the mod names), or press Ctrl+V anywhere on this page."] = L.Text("Paste an item copied in game with Ctrl+C (Ctrl+Alt+C adds the mod names), or press Ctrl+V anywhere on this page."),
        ["Find its rule"] = L.Text("Find its rule"),
        ["Close"] = L.Text("Close"),
        ["Rules it passes, in order:"] = L.Text("Rules it passes, in order:"),
        ["continues"] = L.Text("continues"),
        ["Choose it in the item filter list of the game options; if it is already chosen, reload it there."] = L.Text("Choose it in the item filter list of the game options; if it is already chosen, reload it there."),
        ["FilterBlade has more options here that this editor does not."] = L.Text("FilterBlade has more options here that this editor does not."),
        ["Waypoint closed this editor. Open it again from Tools."] = L.Text("Waypoint closed this editor. Open it again from Tools."),
    };

    [GeneratedRegex("^#[A-Za-z]+:")] private static partial Regex SyncedHeader();

    public void Dispose()
    {
        if (_listener.IsListening) _listener.Stop();
        _listener.Close();
        _gate.Dispose();
    }
}
