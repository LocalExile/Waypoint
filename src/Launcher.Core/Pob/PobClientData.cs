using System.Collections;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Waypoint.Pob;

/// <summary>
/// Lightweight in-memory table loaded from <c>data/client.db</c> (rows ordered by <c>_row</c>).
/// Keeps no SQLite connection open after loading.
/// </summary>
internal sealed class PobClientTable : IReadOnlyList<PobClientRow>
{
    internal enum ColumnKind { Integer, Real, Text, Boolean, Json }

    internal sealed class Column(string name, ColumnKind kind, int rows)
    {
        public readonly string Name = name;
        public readonly ColumnKind Kind = kind;
        public readonly BitArray Nulls = new(rows);
        public readonly long[]? Ints = kind is ColumnKind.Integer or ColumnKind.Boolean ? new long[rows] : null;
        public readonly double[]? Reals = kind == ColumnKind.Real ? new double[rows] : null;
        public readonly string?[]? Texts = kind is ColumnKind.Text or ColumnKind.Json ? new string?[rows] : null;
    }

    readonly Column[] _columns;
    readonly Dictionary<string, Column> _byName;

    public string Name { get; }
    public int Count { get; }

    PobClientTable(string name, int count, Column[] columns)
    {
        Name = name;
        Count = count;
        _columns = columns;
        _byName = new Dictionary<string, Column>(columns.Length, StringComparer.Ordinal);
        foreach (var c in columns) _byName.TryAdd(c.Name, c);
    }

    public bool HasColumn(string column) => _byName.ContainsKey(column);

    internal Column? Find(string column) => _byName.GetValueOrDefault(column);

    internal Column Get(string column) =>
        _byName.TryGetValue(column, out var c)
            ? c : throw new KeyNotFoundException($"Client table '{Name}' has no column '{column}'.");

    public PobClientRow this[int index] =>
        (uint)index < (uint)Count
            ? new PobClientRow(this, index)
            : throw new ArgumentOutOfRangeException(nameof(index), $"{Name} has {Count} rows.");

    public IEnumerator<PobClientRow> GetEnumerator()
    {
        for (int i = 0; i < Count; i++) yield return new PobClientRow(this, i);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    internal static PobClientTable Read(SqliteConnection db, string name)
    {
        var schema = new List<(string Name, ColumnKind Kind)>();
        using (var pragma = db.CreateCommand())
        {
            pragma.CommandText = $"PRAGMA table_info({Quote(name)})";
            using var r = pragma.ExecuteReader();
            while (r.Read())
            {
                string colName = r.GetString(1);
                if (colName == "_row") continue;
                string decl = (r.IsDBNull(2) ? "" : r.GetString(2)).ToUpperInvariant();
                ColumnKind kind = decl switch
                {
                    "INTEGER" => ColumnKind.Integer,
                    "REAL" => ColumnKind.Real,
                    "TEXT" => ColumnKind.Text,
                    "BOOLEAN" => ColumnKind.Boolean,
                    _ => ColumnKind.Json,
                };
                schema.Add((colName, kind));
            }
        }

        int count;
        using (var cnt = db.CreateCommand())
        {
            cnt.CommandText = $"SELECT count(*) FROM {Quote(name)}";
            count = Convert.ToInt32(cnt.ExecuteScalar());
        }

        var columns = schema.Select(s => new Column(s.Name, s.Kind, count)).ToArray();
        if (columns.Length == 0 || count == 0)
            return new PobClientTable(name, 0, columns);

        string selectList = string.Join(", ", columns.Select(c => Quote(c.Name)));
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"SELECT {selectList} FROM {Quote(name)} ORDER BY \"_row\"";
        using var reader = cmd.ExecuteReader();
        int row = 0;
        while (row < count && reader.Read())
        {
            for (int k = 0; k < columns.Length; k++)
            {
                if (reader.IsDBNull(k))
                {
                    columns[k].Nulls[row] = true;
                    continue;
                }
                switch (columns[k].Kind)
                {
                    case ColumnKind.Integer or ColumnKind.Boolean:
                        columns[k].Ints![row] = reader.GetInt64(k);
                        break;
                    case ColumnKind.Real:
                        columns[k].Reals![row] = reader.GetDouble(k);
                        break;
                    default:
                        columns[k].Texts![row] = reader.GetString(k);
                        break;
                }
            }
            row++;
        }

        return new PobClientTable(name, row, columns);
    }

    internal static PobClientTable Empty(string name) => new(name, 0, []);
}

internal readonly struct PobClientRow(PobClientTable table, int index)
{
    public PobClientTable Table { get; } = table;
    public int Index { get; } = index;

    public bool Has(string column) => Table.HasColumn(column);
    public bool IsNull(string column) => Table.Find(column) is not { } c || c.Nulls[Index];

    PobClientTable.Column Value(string column)
    {
        var c = Table.Get(column);
        if (c.Nulls[Index]) throw new InvalidOperationException($"{Table.Name}[{Index}].{column} is null.");
        return c;
    }

    public string? Text(string column)
    {
        var c = Table.Get(column);
        return c.Nulls[Index] ? null : c.Texts![Index];
    }

    public string? TextOrNull(string column) => Table.HasColumn(column) ? Text(column) : null;

    public long Long(string column)
    {
        var c = Value(column);
        return c.Kind switch
        {
            PobClientTable.ColumnKind.Integer or PobClientTable.ColumnKind.Boolean => c.Ints![Index],
            PobClientTable.ColumnKind.Real => (long)c.Reals![Index],
            _ => throw new InvalidCastException($"{Table.Name}.{column} is not a number."),
        };
    }

    public int Int(string column) => checked((int)Long(column));
    public uint UInt(string column) => unchecked((uint)Long(column));
    public int? IntOrNull(string column) => IsNull(column) ? null : Int(column);
    public uint? UIntOrNull(string column) => IsNull(column) ? null : UInt(column);

    public bool Bool(string column)
    {
        var c = Value(column);
        return c.Kind is PobClientTable.ColumnKind.Boolean or PobClientTable.ColumnKind.Integer
            ? c.Ints![Index] != 0
            : throw new InvalidCastException($"{Table.Name}.{column} is not a boolean.");
    }

    public bool BoolOrFalse(string column) => !IsNull(column) && Bool(column);

    public int[] Ints(string column)
    {
        if (IsNull(column)) return [];
        string? raw = Table.Get(column).Texts?[Index];
        if (string.IsNullOrEmpty(raw)) return [];
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var list = new List<int>(doc.RootElement.GetArrayLength());
        foreach (var el in doc.RootElement.EnumerateArray())
            if (el.ValueKind == JsonValueKind.Number)
                list.Add(el.TryGetInt32(out int v) ? v : checked((int)el.GetDouble()));
        return [.. list];
    }

    public string[] Texts(string column)
    {
        if (IsNull(column)) return [];
        string? raw = Table.Get(column).Texts?[Index];
        if (string.IsNullOrEmpty(raw)) return [];
        using var doc = JsonDocument.Parse(raw);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>(doc.RootElement.GetArrayLength());
        foreach (var el in doc.RootElement.EnumerateArray())
            if (el.ValueKind == JsonValueKind.String)
                list.Add(el.GetString() ?? "");
        return [.. list];
    }

    public int ArrayLength(string column)
    {
        if (IsNull(column)) return 0;
        string? raw = Table.Get(column).Texts?[Index];
        if (string.IsNullOrEmpty(raw)) return 0;
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.GetArrayLength() : 0;
    }
}

/// <summary>
/// Parses English stat description templates from <c>client.db</c>'s <c>stat_descriptions</c> table
/// or fallback <c>data/stat-descriptions.txt</c>.
/// </summary>
internal sealed class StatDescriptions
{
    public sealed record Variant(
        IReadOnlyList<string> Conditions,
        string Text,
        IReadOnlyList<(string Name, int Stat)> Handlers);

    public sealed record Description(IReadOnlyList<string> Stats, IReadOnlyList<Variant> Variants);

    readonly Dictionary<string, Description> _byStat = new(StringComparer.Ordinal);
    public IReadOnlyList<Description> All { get; }

    StatDescriptions(List<Description> all)
    {
        All = all;
        foreach (var d in all)
            foreach (string stat in d.Stats)
                _byStat.TryAdd(stat, d);
    }

    public Description? For(string stat) => _byStat.GetValueOrDefault(stat);

    public static StatDescriptions Load(PobDataContext context)
    {
        if (context.HasTable("stat_descriptions"))
            return Parse(context.Table("stat_descriptions").SelectMany(r => Lines(r.Text("block") ?? "")));
        string file = Path.Combine(context.DataDirectory, "stat-descriptions.txt");
        if (File.Exists(file))
            return Parse(File.ReadLines(file, Encoding.UTF8));
        return new StatDescriptions([]);
    }

    static IEnumerable<string> Lines(string block)
    {
        using var reader = new StringReader(block);
        for (string? line; (line = reader.ReadLine()) is not null;)
            yield return line;
    }

    public static StatDescriptions Parse(IEnumerable<string> lines)
    {
        var all = new List<Description>();
        using var e = lines.GetEnumerator();
        bool more = e.MoveNext();
        while (more)
        {
            if (e.Current.Trim() != "description" && !e.Current.StartsWith("description ", StringComparison.Ordinal))
            {
                more = e.MoveNext();
                continue;
            }
            if (!(more = e.MoveNext())) break;
            string[] head = e.Current.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (head.Length < 2 || !int.TryParse(head[0], out int statCount)) continue;
            var stats = head.Skip(1).Take(statCount).ToList();
            if (!(more = e.MoveNext())) break;
            if (!int.TryParse(e.Current.Trim(), out int count)) continue;
            var variants = new List<Variant>();
            for (int i = 0; i < count && (more = e.MoveNext()); i++)
                if (ParseVariant(e.Current, stats.Count) is { } v) variants.Add(v);
            all.Add(new(stats, variants));
            more = e.MoveNext();
        }
        return new(all);
    }

    static Variant? ParseVariant(string line, int stats)
    {
        int open = line.IndexOf('"'), close = line.LastIndexOf('"');
        if (open < 0 || close <= open) return null;
        var conditions = line[..open].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(stats).ToList();
        while (conditions.Count < stats) conditions.Add("#");
        var handlers = new List<(string, int)>();
        string[] tail = line[(close + 1)..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tail.Length; i++)
        {
            if (tail[i] == "reminderstring") { i++; continue; }
            if (i + 1 < tail.Length && int.TryParse(tail[i + 1], out int index))
            {
                handlers.Add((tail[i], index));
                i++;
            }
        }
        return new(conditions, StripMarkup(line[(open + 1)..close]), handlers);
    }

    static string StripMarkup(string text) =>
        Regex.Replace(text, @"\[([^\]|]*)(?:\|([^\]]*))?\]", m => m.Groups[2].Success ? m.Groups[2].Value : m.Groups[1].Value);
}

/// <summary>
/// Immutable, cache-isolated data context for a single LocalExile repository checkout.
/// Opens read-only SQLite connections with <c>Pooling=false</c> and closes them immediately so files are never locked.
/// </summary>
internal sealed class PobDataContext
{
    sealed record CacheStamp(string DataDir, DateTime ClientWriteUtc, long ClientLength, DateTime WorldWriteUtc, long WorldLength);

    static readonly ConcurrentDictionary<string, (CacheStamp Stamp, PobDataContext Context)> ContextCache =
        new(StringComparer.OrdinalIgnoreCase);

    public string RepoRoot { get; }
    public string DataDirectory { get; }
    public string ClientDbPath { get; }
    public string WorldDbPath { get; }
    public IReadOnlySet<string> TableNames { get; }

    readonly ConcurrentDictionary<string, PobClientTable> _tables = new(StringComparer.Ordinal);
    readonly ConcurrentDictionary<string, object> _derived = new(StringComparer.Ordinal);

    PobDataContext(string repoRoot, string dataDir, string clientDbPath, string worldDbPath, HashSet<string> tableNames)
    {
        RepoRoot = repoRoot;
        DataDirectory = dataDir;
        ClientDbPath = clientDbPath;
        WorldDbPath = worldDbPath;
        TableNames = tableNames;
    }

    public static bool IsDataAvailable(string repoRoot, out string? missingReason)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
        {
            missingReason = "The LocalExile repository folder does not exist.";
            return false;
        }
        string dataDir = Path.Combine(Path.GetFullPath(repoRoot), "data");
        string clientDb = Path.Combine(dataDir, "client.db");
        if (!File.Exists(clientDb))
        {
            missingReason = "Game data database 'data/client.db' is missing. Start the LocalExile server once or run game data extraction first.";
            return false;
        }
        try
        {
            var names = ReadTableNames(clientDb);
            string[] required = ["BaseItemTypes", "Mods", "Stats", "PassiveSkills", "Characters", "ExperienceLevels", "Ascendancy"];
            var missing = required.Where(t => !names.Contains(t)).ToArray();
            if (missing.Length > 0)
            {
                missingReason = $"Game data database 'data/client.db' is incomplete (missing tables: {string.Join(", ", missing)}).";
                return false;
            }
            if (!names.Contains("stat_descriptions") && !File.Exists(Path.Combine(dataDir, "stat-descriptions.txt")))
            {
                missingReason = "Missing stat descriptions ('stat_descriptions' in data/client.db or data/stat-descriptions.txt).";
                return false;
            }
            if (!names.Contains("item_types") && !File.Exists(Path.Combine(dataDir, "item-types.json")))
            {
                missingReason = "Missing item type definitions ('item_types' in data/client.db or data/item-types.json).";
                return false;
            }
            missingReason = null;
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            missingReason = $"Unable to read 'data/client.db': {ex.Message}";
            return false;
        }
    }

    public static PobDataContext ForRepo(string repoRoot)
    {
        string fullRoot = Path.GetFullPath(repoRoot);
        string dataDir = Path.Combine(fullRoot, "data");
        string clientDb = Path.Combine(dataDir, "client.db");
        string worldDb = Path.Combine(dataDir, "world.db");
        if (!File.Exists(clientDb))
            throw new InvalidOperationException("Game data database 'data/client.db' is missing. Start the LocalExile server once or extract game data first.");

        var clientInfo = new FileInfo(clientDb);
        var worldInfo = File.Exists(worldDb) ? new FileInfo(worldDb) : null;
        var stamp = new CacheStamp(
            dataDir,
            clientInfo.LastWriteTimeUtc,
            clientInfo.Length,
            worldInfo?.LastWriteTimeUtc ?? DateTime.MinValue,
            worldInfo?.Length ?? -1L);

        if (ContextCache.TryGetValue(dataDir, out var cached) && cached.Stamp == stamp)
            return cached.Context;

        var tableNames = ReadTableNames(clientDb);
        var created = new PobDataContext(fullRoot, dataDir, clientDb, worldDb, tableNames);
        ContextCache[dataDir] = (stamp, created);
        return created;
    }

    internal static SqliteConnection OpenReadOnly(string dbPath)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 5,
        }.ToString());
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout = 5000";
        pragma.ExecuteNonQuery();
        return conn;
    }

    static HashSet<string> ReadTableNames(string clientDbPath)
    {
        using var db = OpenReadOnly(clientDbPath);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT m.name FROM sqlite_master m WHERE m.type = 'table' " +
            "AND EXISTS (SELECT 1 FROM pragma_table_info(m.name) WHERE name = '_row')";
        using var reader = cmd.ExecuteReader();
        var names = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    public bool HasTable(string name) => TableNames.Contains(name);

    public PobClientTable Table(string name) =>
        _tables.GetOrAdd(name, static (tableName, ctx) =>
        {
            if (!ctx.TableNames.Contains(tableName))
                throw new FileNotFoundException($"Client table '{tableName}' is missing from '{ctx.ClientDbPath}'.", tableName);
            using var db = OpenReadOnly(ctx.ClientDbPath);
            return PobClientTable.Read(db, tableName);
        }, this);

    public PobClientTable? TableOrNull(string name) => HasTable(name) ? Table(name) : null;

    public PobClientTable TableOrEmpty(string name) => TableOrNull(name) ?? PobClientTable.Empty(name);

    public T Shared<T>(string key, Func<PobDataContext, T> create) where T : class =>
        (T)_derived.GetOrAdd(key, static (_, state) => state.Create(state.Ctx), (Ctx: this, Create: create));

    public ItemCatalog Items => Shared("item-catalog", static ctx => new ItemCatalog(ctx));
    public ModCatalog Mods => Items.Mods;
    public PassiveTree PassiveTree => Shared("passive-tree", static ctx => new PassiveTree(ctx));
    public JewelCells JewelCells => Shared("jewel-cells", static ctx => JewelCells.Load(ctx));
    public Dictionary<int, ClusterTemplates.Template> ClusterTemplatesMap =>
        Shared("cluster-templates", static ctx => ClusterTemplates.Load(ctx));
    public ModText ReflectedModText => Shared("reflected-mod-text", static ctx => new ModText(NativeModText.Build(ctx, reflected: true), ctx));
    public ModText ModText => Shared("mod-text", static ctx => new ModText(NativeModText.Build(ctx), ctx));
    public UniqueCatalog Uniques => Shared("unique-catalog", static ctx => UniqueCatalog.Load(ctx));
}
