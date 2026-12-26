using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Launcher.Core;

public sealed class AccountStoreException(string message) : Exception(message);

/// <summary>
/// Native .NET offline LocalExile account-data store. Replaces <c>scripts/AccountData.py</c>
/// when running inside Waypoint so reading, creating, renaming, duplicating, deleting and changing
/// passwords work without Python installed.
///
/// Storage contract: legacy single-file <c>saves.db</c>, split JSON <c>characters.db</c> + <c>auth.db</c>,
/// and relational <c>characters.db</c> + <c>auth.db</c> (including <c>village_*</c> Kingsmarch tables and
/// dynamically discovered single-FK child tables of <c>character_saves(id)</c>, <c>stash_saves(id)</c> or
/// <c>items(id)</c>). Never initializes or migrates schemas.
/// </summary>
public static class AccountStore
{
    static readonly Dictionary<string, string[]> Schema = new(StringComparer.Ordinal)
    {
        ["accounts"] = ["id", "name", "account"],
        ["account_characters"] = ["id", "account_id", "name", "created_utc", "character"],
        ["characters"] = ["name", "save"],
        ["stashes"] = ["account", "save"],
        ["stash_tabs"] = ["account", "tab", "items"],
        ["deleted_characters"] = ["name", "deleted_utc", "save"],
        ["meta"] = ["key", "value"],
    };

    static readonly string[] UpdatesCols = ["name", "hash", "state", "applied_utc", "speed_ms"];

    // The servers' cache of the SQL files they have already hashed; a database has it only once a server that keeps one has started.
    static readonly string[] UpdatesVerifiedCols = ["name", "path", "size", "mtime_ticks", "hash", "verified_utc"];

    static readonly Dictionary<string, Dictionary<string, int>> Keys = new(StringComparer.Ordinal)
    {
        ["accounts"] = new(StringComparer.Ordinal) { ["id"] = 1 },
        ["account_characters"] = new(StringComparer.Ordinal) { ["id"] = 1 },
        ["characters"] = new(StringComparer.Ordinal) { ["name"] = 1 },
        ["stashes"] = new(StringComparer.Ordinal) { ["account"] = 1 },
        ["stash_tabs"] = new(StringComparer.Ordinal) { ["account"] = 1, ["tab"] = 2 },
        ["meta"] = new(StringComparer.Ordinal) { ["key"] = 1 },
        ["account_friends"] = new(StringComparer.Ordinal) { ["owner"] = 1, ["friend"] = 2 },
        ["updates"] = new(StringComparer.Ordinal) { ["name"] = 1 },
        ["updates_verified"] = new(StringComparer.Ordinal) { ["name"] = 1 },
    };

    static readonly HashSet<string> IntegerCols = new(StringComparer.Ordinal) { "tab", "speed_ms", "size", "mtime_ticks", "verified_utc" };

    static readonly string[] RelationalAccountCharacters =
    [
        "id", "account_id", "name", "class", "level", "league", "area_id", "created_utc", "last_played_utc",
        "last_town", "portrait", "portrait_frame", "hardcore_death_league", "hardcore_death_utc", "hardcore_death_permanent",
    ];

    static readonly string[] RelationalCharacterChildren =
    [
        "character_ascendancies", "character_cosmetics", "character_hideout_placements", "character_inventories",
        "character_masteries", "character_module_data", "character_monster_statues", "character_skill_bar",
        "character_skill_cosmetics", "character_tattoo_keystones", "character_tattoos", "character_tutorials",
    ];

    static readonly string[] RelationalStashChildren = ["stash_tab_headers", "stash_module_data"];

    static readonly (string Table, string FkCol)[] RelationalItemChildren =
    [
        ("item_mods", "item"),
        ("item_skin_transfers", "target"),
    ];

    static readonly string[] RelationalAccountLeagueTables =
    [
        "village_towns", "village_resources", "village_farm_plots", "village_workers", "village_recruits",
        "village_ships", "village_port_quotas", "village_map_devices", "village_reward_items", "village_disenchant_queue",
    ];

    static readonly HashSet<string> RelationalBrowseAccountCharacters = new(StringComparer.Ordinal)
    {
        "id", "account_id", "name", "class", "level", "league", "created_utc", "last_played_utc",
    };

    static readonly HashSet<string> RelationalBrowseCharacterSaves = new(StringComparer.Ordinal)
    {
        "id", "name", "deleted_utc",
    };

    static readonly string[] RelationalLegacyTables = ["characters", "deleted_characters", "stashes", "stash_tabs"];

    static readonly Dictionary<string, (string[] RequiredCols, Dictionary<string, int> PkMap)> RelationalRequired = new(StringComparer.Ordinal)
    {
        ["account_characters"] = (RelationalAccountCharacters, new(StringComparer.Ordinal) { ["id"] = 1 }),
        ["character_saves"] = (["id", "name", "deleted_utc", "vitals_character", "vitals_session", "vitals_retired"], new(StringComparer.Ordinal) { ["id"] = 1 }),
        ["character_ascendancies"] = (["save", "family", "ascendancy"], new(StringComparer.Ordinal) { ["save"] = 1 }),
        ["stash_saves"] = (["id", "account"], new(StringComparer.Ordinal) { ["id"] = 1 }),
        ["stash_tab_headers"] = (["stash", "tab"], new(StringComparer.Ordinal) { ["stash"] = 1, ["tab"] = 2 }),
        ["items"] = (["id", "character", "stash", "parent"], new(StringComparer.Ordinal) { ["id"] = 1 }),
        ["item_mods"] = (["item", "ord"], new(StringComparer.Ordinal) { ["item"] = 1, ["ord"] = 2 }),
    };

    static readonly HashSet<string> RelationalKnownMain = BuildRelationalKnownMain();

    static readonly HashSet<string> AccountFields = new(StringComparer.Ordinal)
    {
        "Id", "Name", "PasswordHash", "PasswordSalt", "CreatedUtc", "ClientDigestHash", "ScionUnlocked",
    };

    static readonly HashSet<string> CharacterFields = new(StringComparer.Ordinal)
    {
        "Id", "AccountId", "Name", "Class", "Level", "League", "AreaId", "CreatedUtc",
        "LastPlayedUtc", "LastTown", "Portrait", "HardcoreDeath", "PortraitFrame",
    };

    static readonly string[] Classes = ["Scion", "Marauder", "Ranger", "Witch", "Duelist", "Templar", "Shadow"];

    static readonly JsonSerializerOptions CompactAsciiJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Default,
    };

    static HashSet<string> BuildRelationalKnownMain()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        set.UnionWith(RelationalRequired.Keys);
        set.UnionWith(RelationalCharacterChildren);
        set.UnionWith(RelationalStashChildren);
        foreach (var (t, _) in RelationalItemChildren) set.Add(t);
        set.UnionWith(RelationalAccountLeagueTables);
        set.UnionWith(["account_characters_json", "account_friends", "characters", "deleted_characters", "stashes", "stash_tabs", "meta", "updates", "updates_verified"]);
        return set;
    }

    internal sealed record ColumnInfo(int Cid, string Name, string Type, int NotNull, object? DefaultValue, int Pk);
    internal sealed record ForeignKeyInfo(int Id, int Seq, string Table, string From, string? To, string OnUpdate, string OnDelete);
    internal sealed record IndexInfo(int Seq, string Name, int Unique, string Origin, int Partial);
    internal sealed record ChildTableSpec(string Table, string FkCol, string? SurrogatePk);
    internal sealed record AccountLeagueSpec(string Table, string? SurrogatePk);
    internal sealed record RelationalLayout(
        List<ChildTableSpec> CharChildren,
        List<ChildTableSpec> StashChildren,
        List<ChildTableSpec> ItemChildren,
        List<AccountLeagueSpec> AccountLeague,
        HashSet<string> Unknown);

    internal sealed class LoadedCharacter
    {
        public required string Id { get; init; }
        public required string AccountId { get; init; }
        public required string Name { get; init; }
        public required string CreatedUtc { get; init; }
        public string? RawCharacterJson { get; init; }
        public Dictionary<string, object?> Row { get; init; } = new(StringComparer.Ordinal);
        public required JsonObject Data { get; init; }
        public long? SaveId { get; set; }
        public Dictionary<string, object?>? SaveRow { get; set; }
        public string? RawSaveJson { get; set; }
        public JsonObject Progress { get; set; } = new();
        public long ItemCount { get; set; }
    }

    internal sealed class LoadedAccount
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string RawAccountJson { get; init; }
        public required JsonObject Data { get; init; }
        public List<LoadedCharacter> Characters { get; } = [];
        public List<Dictionary<string, object?>> Stashes { get; } = [];
        public List<Dictionary<string, object?>> Tabs { get; } = [];
        public Dictionary<string, bool> StashModes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, List<Dictionary<string, object?>>> Village { get; } = new(StringComparer.Ordinal);
        public string Revision { get; set; } = "";
    }

    /// <summary>Executes an account listing or mutation request against <paramref name="databasePath"/> (and optional split <paramref name="authPath"/>).</summary>
    public static AccountInventory Run(string databasePath, string root, AccountDataRequest request, string? authPath = null)
    {
        string path = AssertPhysical(databasePath);
        string? auth = string.IsNullOrEmpty(authPath) ? null : AssertPhysical(authPath);
        string action = request.Action ?? "";

        bool mainExists = File.Exists(path) || Directory.Exists(path);
        bool authExists = auth is not null && (File.Exists(auth) || Directory.Exists(auth));
        if (!mainExists && !authExists)
        {
            Require(action == "List", "No save database exists. Create an account through LocalExile first.");
            return new AccountInventory(
                Exists: false,
                Writable: false,
                Notice: "No save database exists yet. Create your first account to initialize LocalExile.",
                Accounts: [],
                CanRegister: true);
        }

        Require(File.Exists(path) && (auth is null || File.Exists(auth)), "The selected save database is not a file.");

        bool write = action != "List";
        using var db = OpenSaves(path, auth, write);
        Execute(db, "PRAGMA foreign_keys=ON");
        Execute(db, write ? "BEGIN IMMEDIATE" : "BEGIN");
        try
        {
            var (accounts, writable, schemaInfo) = Snapshot(db);
            if (write)
            {
                Require(writable, "Account changes are disabled for this unfamiliar storage layout or pending account import.");
                Require(string.Equals(Scalar(db, "PRAGMA quick_check")?.ToString(), "ok", StringComparison.Ordinal), "The database integrity check failed.");
                ApplyChange(db, accounts, request, root, schemaInfo);
                Require(string.Equals(Scalar(db, "PRAGMA quick_check")?.ToString(), "ok", StringComparison.Ordinal), "The changed database failed its integrity check.");
                (accounts, writable, schemaInfo) = Snapshot(db);
                Require(writable, "The requested change would create conflicting or unsupported account data.");
            }
            bool canRegister = CanRegisterAccounts(db, accounts, writable, schemaInfo);
            var result = BuildCatalog(accounts, writable, root, canRegister);
            Execute(db, "COMMIT");
            return result;
        }
        catch
        {
            try { Execute(db, "ROLLBACK"); } catch (SqliteException) { }
            throw;
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new AccountStoreException(message);
    }

    // Match SQLite's built-in NOCASE, which folds ASCII rather than Unicode.
    static string Fold(string value)
    {
        return string.Create(value.Length, value, static (span, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                char c = src[i];
                span[i] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            }
        });
    }

    internal static string AssertPhysical(string path)
    {
        string full = Path.GetFullPath(path);
        string? current = full;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attrs = File.GetAttributes(current);
                bool reparse = (attrs & FileAttributes.ReparsePoint) != 0;
                bool linkTarget = false;
                try
                {
                    FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                    linkTarget = info.LinkTarget is not null;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Require(!reparse && !linkTarget, "Redirected database/data paths are not supported.");
            }
            string? parent = Path.GetDirectoryName(current);
            if (parent == current) break;
            current = parent;
        }
        return full;
    }

    static JsonObject ParseRecord(string? raw)
    {
        Require(raw is not null && raw.Length <= 16 * 1024 * 1024, "An account or save record is too large.");
        JsonNode? node;
        try { node = JsonNode.Parse(raw!); }
        catch (JsonException) { throw new AccountStoreException("An account or save record is unreadable."); }
        Require(node is JsonObject, "An account or save record is not an object.");
        return (JsonObject)node!;
    }

    static string RequireIdentity(string? value)
    {
        Require(value is not null && Guid.TryParseExact(value, "D", out var g) && string.Equals(g.ToString("D"), value, StringComparison.Ordinal),
            "An account identity is not canonical.");
        return value!;
    }

    static string RequireTargetName(string? value, int maximum = 32)
    {
        Require(value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{3," + maximum.ToString(CultureInfo.InvariantCulture) + @"}\z", RegexOptions.CultureInvariant),
            "Use 3-" + maximum.ToString(CultureInfo.InvariantCulture) + " letters, digits, underscores or hyphens for the new name.");
        return value!;
    }

    static readonly string[] StashPrefixes = ["guild:", "trade:"];

    static (string Prefix, string Plain) SplitStashPrefix(string key)
    {
        string fk = Fold(key);
        foreach (string prefix in StashPrefixes)
            if (fk.StartsWith(prefix, StringComparison.Ordinal))
                return (key[..prefix.Length], key[prefix.Length..]);
        return ("", key);
    }

    static bool IsReservedServerStashKey(string key)
    {
        string trimmed = key.TrimEnd(' ');
        string fk = Fold(trimmed);
        if (fk == "__guilds__" || (fk.StartsWith("__guilds__ (", StringComparison.Ordinal) && trimmed.EndsWith(')')))
            return true;
        if (fk.StartsWith("guild-hideout:", StringComparison.Ordinal) || fk.StartsWith("league:", StringComparison.Ordinal))
            return true;
        if (fk.StartsWith("guild:g:", StringComparison.Ordinal))
        {
            string rest = trimmed["guild:g:".Length..];
            if (AccountTools.IsCanonicalGuildId(rest))
                return true;
            if (rest.EndsWith(')'))
            {
                int sp = rest.IndexOf(" (", StringComparison.Ordinal);
                if (sp > 0 && AccountTools.IsCanonicalGuildId(rest[..sp]))
                    return true;
            }
        }
        return false;
    }

    static bool IsReservedAccountName(string name) =>
        IsReservedServerStashKey(name)
        || IsReservedServerStashKey("guild:" + name)
        || IsReservedServerStashKey(name + " (x)")
        || IsReservedServerStashKey("guild:" + name + " (x)");

    static string StashTargetResolved(string key, string oldName, string newName, bool isLiteral)
    {
        if (isLiteral)
            return newName + key[oldName.Length..];
        var (prefix, plain) = SplitStashPrefix(key);
        return prefix + newName + plain[oldName.Length..];
    }

    static string Ident(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    internal static SqliteConnection OpenSaves(string path, string? authPath, bool write)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = SqliteSaveBackup.FileUri(path, write),
            Pooling = false,
            DefaultTimeout = 2,
        }.ToString());
        db.Open();
        try
        {
            if (authPath is not null)
            {
                using var attach = db.CreateCommand();
                attach.CommandText = "ATTACH DATABASE $uri AS auth";
                attach.Parameters.AddWithValue("$uri", SqliteSaveBackup.FileUri(authPath, write));
                attach.ExecuteNonQuery();
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    static bool IsSplit(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA database_list";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (string.Equals(r.GetString(1), "auth", StringComparison.Ordinal)) return true;
        return false;
    }

    sealed record SchemaCatalog(
        HashSet<string> Tables,
        HashSet<string> Relations,
        HashSet<string> WithoutRowId,
        HashSet<string> StrictTables,
        bool HasTriggersOrViews,
        Dictionary<string, string> TableSql,
        HashSet<string> VirtualTables,
        HashSet<string> TriggerTables);

    static SchemaCatalog ReadSchemaCatalog(SqliteConnection db, string schema)
    {
        var tables = new HashSet<string>(StringComparer.Ordinal);
        var relations = new HashSet<string>(StringComparer.Ordinal);
        var tableSql = new Dictionary<string, string>(StringComparer.Ordinal);
        var triggerTables = new HashSet<string>(StringComparer.Ordinal);
        var withoutRowId = new HashSet<string>(StringComparer.Ordinal);
        var strictTables = new HashSet<string>(StringComparer.Ordinal);
        var virtualTables = new HashSet<string>(StringComparer.Ordinal);
        bool hasTriggersOrViews = false;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"SELECT type, name, tbl_name, sql FROM {Ident(schema)}.sqlite_master WHERE type IN ('table','view','trigger')";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string objType = r.GetString(0);
                string name = r.GetString(1);
                if (objType is "trigger" or "view") hasTriggersOrViews = true;
                if (objType == "trigger" && !r.IsDBNull(2)) triggerTables.Add(Fold(r.GetString(2)));
                if (name.StartsWith("sqlite_", StringComparison.Ordinal)) continue;
                if (objType == "table")
                {
                    tables.Add(name);
                    relations.Add(name);
                    if (!r.IsDBNull(3)) tableSql[name] = r.GetString(3);
                }
                else if (objType == "view")
                {
                    relations.Add(name);
                }
            }
        }
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA {Ident(schema)}.table_list";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!string.Equals(r.GetString(0), schema, StringComparison.Ordinal)) continue;
                string tbl = r.GetString(1);
                if (string.Equals(r.GetString(2), "virtual", StringComparison.Ordinal)) virtualTables.Add(tbl);
                if (r.GetInt32(4) == 1) withoutRowId.Add(tbl);
                if (r.FieldCount > 5 && r.GetInt32(5) == 1) strictTables.Add(tbl);
            }
        }
        return new(tables, relations, withoutRowId, strictTables, hasTriggersOrViews, tableSql, virtualTables, triggerTables);
    }

    internal sealed record ColumnXInfo(int Cid, string Name, string Type, int NotNull, object? DefaultValue, int Pk, int Hidden);

    static List<ColumnXInfo> TableXInfo(
        SqliteConnection db,
        string schema,
        string table,
        Dictionary<(string Schema, string Table), List<ColumnXInfo>>? cache = null)
    {
        if (cache is not null && cache.TryGetValue((schema, table), out var cached))
            return cached;
        var list = new List<ColumnXInfo>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA {Ident(schema)}.table_xinfo({Ident(table)})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetValue(4), r.GetInt32(5), r.GetInt32(6)));
        if (cache is not null) cache[(schema, table)] = list;
        return list;
    }

    static List<ColumnInfo> TableColumns(
        SqliteConnection db,
        string schema,
        string table,
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? cache = null)
    {
        if (cache is not null && cache.TryGetValue((schema, table), out var cached))
            return cached;
        var list = new List<ColumnInfo>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA {Ident(schema)}.table_info({Ident(table)})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetValue(4), r.GetInt32(5)));
        if (cache is not null) cache[(schema, table)] = list;
        return list;
    }

    static List<ForeignKeyInfo> ForeignKeys(
        SqliteConnection db,
        string schema,
        string table,
        Dictionary<(string Schema, string Table), List<ForeignKeyInfo>>? cache = null)
    {
        if (cache is not null && cache.TryGetValue((schema, table), out var cached))
            return cached;
        var fks = new List<ForeignKeyInfo>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA {Ident(schema)}.foreign_key_list({Ident(table)})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            fks.Add(new(
                r.GetInt32(0),
                r.GetInt32(1),
                r.GetString(2),
                r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? "" : r.GetString(5),
                r.IsDBNull(6) ? "" : r.GetString(6)));
        if (cache is not null) cache[(schema, table)] = fks;
        return fks;
    }

    static List<IndexInfo> IndexList(
        SqliteConnection db,
        string schema,
        string table,
        Dictionary<(string Schema, string Table), List<IndexInfo>>? cache = null)
    {
        if (cache is not null && cache.TryGetValue((schema, table), out var cached))
            return cached;
        var list = new List<IndexInfo>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA {Ident(schema)}.index_list({Ident(table)})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new(r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetString(3), r.GetInt32(4)));
        if (cache is not null) cache[(schema, table)] = list;
        return list;
    }

    static List<string?> ReadIndexInfo(
        SqliteConnection db,
        string schema,
        string idxName,
        Dictionary<(string Schema, string Index), List<string?>>? cache = null)
    {
        if (cache is not null && cache.TryGetValue((schema, idxName), out var cached))
            return cached;
        var cols = new List<string?>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA {Ident(schema)}.index_info({Ident(idxName)})";
        using var r = cmd.ExecuteReader();
        while (r.Read()) cols.Add(r.IsDBNull(2) ? null : r.GetString(2));
        if (cache is not null) cache[(schema, idxName)] = cols;
        return cols;
    }

    static List<(string? Name, string Coll, int Key)> IndexXInfo(
        SqliteConnection db,
        string schema,
        string idxName,
        Dictionary<(string Schema, string Index), List<(string? Name, string Coll, int Key)>>? cache = null)
    {
        if (cache is not null && cache.TryGetValue((schema, idxName), out var cached))
            return cached;
        var rows = new List<(string? Name, string Coll, int Key)>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA {Ident(schema)}.index_xinfo({Ident(idxName)})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            rows.Add((r.IsDBNull(2) ? null : r.GetString(2), r.IsDBNull(4) ? "" : r.GetString(4), r.GetInt32(5)));
        if (cache is not null) cache[(schema, idxName)] = rows;
        return rows;
    }

    static HashSet<string> TableNames(SqliteConnection db, string schema, bool excludeSqliteInternal = true)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.CommandText = excludeSqliteInternal
            ? $"SELECT name FROM {Ident(schema)}.sqlite_master WHERE type='table' AND substr(name,1,7) != 'sqlite_'"
            : $"SELECT name FROM {Ident(schema)}.sqlite_master WHERE type='table'";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    static string ResolveCoreTableSchema(
        string[] schemas,
        Dictionary<string, HashSet<string>> tables,
        Dictionary<string, HashSet<string>> relations,
        string table)
    {
        var matches = new List<(string Schema, string Name)>();
        foreach (string s in schemas)
            foreach (string n in relations[s])
                if (Fold(n) == table) matches.Add((s, n));
        Require(matches.Count == 1 && matches[0].Name == table && tables[matches[0].Schema].Contains(table),
            "The account storage layout is not supported.");
        return matches[0].Schema;
    }

    static bool IsRelational(
        SqliteConnection db,
        HashSet<string>? mainTables = null,
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? colCache = null)
    {
        mainTables ??= TableNames(db, "main", excludeSqliteInternal: false);
        if (!mainTables.Contains("character_saves") || !mainTables.Contains("account_characters"))
            return false;
        var cols = TableColumns(db, "main", "account_characters", colCache).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return !cols.Contains("character") && cols.Contains("league");
    }

    static bool HasTextAffinity(string? declaredType)
    {
        string t = Fold(declaredType ?? "");
        if (t.Contains("int", StringComparison.Ordinal)) return false;
        return t.Contains("char", StringComparison.Ordinal)
            || t.Contains("clob", StringComparison.Ordinal)
            || t.Contains("text", StringComparison.Ordinal);
    }

    static bool HasIntegerOrNumericAffinity(string? declaredType, bool isStrict = false)
    {
        string t = Fold(declaredType ?? "");
        if (isStrict && t == "any") return false;
        if (t.Contains("int", StringComparison.Ordinal)) return true;
        if (t.Contains("char", StringComparison.Ordinal) || t.Contains("clob", StringComparison.Ordinal) || t.Contains("text", StringComparison.Ordinal))
            return false;
        if (t.Contains("blob", StringComparison.Ordinal) || t.Length == 0)
            return false;
        if (t.Contains("real", StringComparison.Ordinal) || t.Contains("floa", StringComparison.Ordinal) || t.Contains("doub", StringComparison.Ordinal))
            return false;
        return true;
    }

    static bool UniqueIndexesCover(
        SqliteConnection db,
        string table,
        string requiredCol,
        string? surrogatePk,
        Dictionary<(string Schema, string Table), List<IndexInfo>>? idxCache = null,
        Dictionary<(string Schema, string Index), List<string?>>? idxInfoCache = null)
    {
        foreach (var idx in IndexList(db, "main", table, idxCache))
        {
            if (idx.Unique != 1) continue;
            var idxCols = ReadIndexInfo(db, "main", idx.Name, idxInfoCache);
            if (idxCols.Count == 0 || idxCols.Any(c => c is null)) return false;
            var colSet = idxCols.OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (surrogatePk is not null && colSet.Count == 1 && colSet.Contains(surrogatePk)) continue;
            if (!colSet.Contains(requiredCol)) return false;
        }
        return true;
    }

    static RelationalLayout DiscoverRelationalTables(
        SqliteConnection db,
        HashSet<string> mainTables,
        bool isSplit,
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? colCache = null,
        Dictionary<(string Schema, string Table), List<ForeignKeyInfo>>? fkCache = null,
        HashSet<string>? withoutRowId = null,
        Dictionary<(string Schema, string Table), List<IndexInfo>>? idxCache = null,
        Dictionary<(string Schema, string Index), List<string?>>? idxInfoCache = null,
        HashSet<string>? strictTables = null)
    {
        idxCache ??= new Dictionary<(string Schema, string Table), List<IndexInfo>>();
        if (withoutRowId is null || strictTables is null)
        {
            withoutRowId ??= new HashSet<string>(StringComparer.Ordinal);
            strictTables ??= new HashSet<string>(StringComparer.Ordinal);
            using var wrCmd = db.CreateCommand();
            wrCmd.CommandText = "PRAGMA \"main\".table_list";
            using var wr = wrCmd.ExecuteReader();
            while (wr.Read())
            {
                if (!string.Equals(wr.GetString(0), "main", StringComparison.Ordinal)) continue;
                if (wr.GetInt32(4) == 1) withoutRowId.Add(wr.GetString(1));
                if (wr.GetInt32(5) == 1) strictTables.Add(wr.GetString(1));
            }
        }
        var fksByTable = new Dictionary<string, List<ForeignKeyInfo>>(StringComparer.Ordinal);
        foreach (string t in mainTables)
            fksByTable[t] = ForeignKeys(db, "main", t, fkCache);
        var referencedTargets = fksByTable.Values.SelectMany(list => list).Select(fk => fk.Table).ToHashSet(StringComparer.Ordinal);
        var charChildren = new List<ChildTableSpec>();
        var stashChildren = new List<ChildTableSpec>();
        var itemChildren = new List<ChildTableSpec>();
        var accountLeague = new List<AccountLeagueSpec>();
        var unknown = new HashSet<string>(StringComparer.Ordinal);

        static bool IsSafeChildFks(List<ForeignKeyInfo> fks, string fkCol, string refTable)
        {
            bool allowCascade = string.Equals(Fold(refTable), "character_saves", StringComparison.Ordinal);
            var fkIdCounts = new Dictionary<int, int>();
            foreach (var fk in fks)
                fkIdCounts[fk.Id] = fkIdCounts.GetValueOrDefault(fk.Id) + 1;
            foreach (var fk in fks)
            {
                string onDel = Fold(fk.OnDelete);
                if (fk.Seq != 0 || fkIdCounts[fk.Id] != 1
                    || !string.Equals(Fold(fk.From), Fold(fkCol), StringComparison.Ordinal)
                    || !string.Equals(Fold(fk.Table), Fold(refTable), StringComparison.Ordinal)
                    || (fk.To is not null && !string.Equals(Fold(fk.To), "id", StringComparison.Ordinal))
                    || Fold(fk.OnUpdate) is not ("no action" or "restrict")
                    || (onDel is not ("no action" or "restrict") && !(allowCascade && onDel == "cascade")))
                    return false;
            }
            return true;
        }

        foreach (string t in RelationalCharacterChildren)
        {
            if (!mainTables.Contains(t)) continue;
            var colTypes = TableColumns(db, "main", t, colCache).ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
            if (colTypes.TryGetValue("save", out string? fkType) && HasIntegerOrNumericAffinity(fkType, strictTables.Contains(t))
                && IsSafeChildFks(fksByTable[t], "save", "character_saves"))
                charChildren.Add(new(t, "save", null));
            else unknown.Add(t);
        }
        foreach (string t in RelationalStashChildren)
        {
            if (!mainTables.Contains(t)) continue;
            var colTypes = TableColumns(db, "main", t, colCache).ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
            if (colTypes.TryGetValue("stash", out string? fkType) && HasIntegerOrNumericAffinity(fkType, strictTables.Contains(t))
                && IsSafeChildFks(fksByTable[t], "stash", "stash_saves"))
                stashChildren.Add(new(t, "stash", null));
            else unknown.Add(t);
        }
        foreach (var (t, fkCol) in RelationalItemChildren)
        {
            if (!mainTables.Contains(t)) continue;
            var colTypes = TableColumns(db, "main", t, colCache).ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
            if (colTypes.TryGetValue(fkCol, out string? fkType) && HasIntegerOrNumericAffinity(fkType, strictTables.Contains(t))
                && IsSafeChildFks(fksByTable[t], fkCol, "items"))
                itemChildren.Add(new(t, fkCol, null));
            else unknown.Add(t);
        }
        foreach (string t in RelationalAccountLeagueTables)
        {
            if (!mainTables.Contains(t)) continue;
            var info = TableColumns(db, "main", t, colCache);
            var colTypes = info.ToDictionary(c => c.Name, c => c.Type.ToUpperInvariant(), StringComparer.Ordinal);
            var pkCols = info.Where(c => c.Pk > 0).ToList();
            if (!colTypes.TryGetValue("account", out string? acctType) || acctType != "TEXT"
                || !colTypes.TryGetValue("league", out string? leagueType) || leagueType != "TEXT"
                || fksByTable[t].Count > 0 || referencedTargets.Contains(t))
            {
                unknown.Add(t);
                continue;
            }
            string? surrogatePk;
            if (pkCols.Any(c => c.Name == "account"))
                surrogatePk = null;
            else if (pkCols.Count == 1 && pkCols[0].Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase) && !withoutRowId.Contains(t)
                && !IndexList(db, "main", t, idxCache).Any(idx => string.Equals(idx.Origin, "pk", StringComparison.Ordinal)))
                surrogatePk = pkCols[0].Name;
            else
            {
                unknown.Add(t);
                continue;
            }
            if (UniqueIndexesCover(db, t, "account", surrogatePk, idxCache, idxInfoCache))
                accountLeague.Add(new(t, surrogatePk));
            else unknown.Add(t);
        }

        var knownMain = new HashSet<string>(RelationalKnownMain, StringComparer.Ordinal);
        if (!isSplit) knownMain.Add("accounts");
        foreach (string t in mainTables.Except(knownMain).Order(StringComparer.Ordinal))
        {
            var fks = fksByTable[t];
            if (fks.Count != 1 || referencedTargets.Contains(t)) { unknown.Add(t); continue; }
            var fk = fks[0];
            bool allowCascade = fk.Table == "character_saves";
            string onDel = Fold(fk.OnDelete);
            if (fk.Seq != 0 || fk.Table is not ("character_saves" or "stash_saves" or "items")
                || fk.To is not (null or "id")
                || Fold(fk.OnUpdate) is not ("no action" or "restrict")
                || (onDel is not ("no action" or "restrict") && !(allowCascade && onDel == "cascade")))
            {
                unknown.Add(t);
                continue;
            }
            var info = TableColumns(db, "main", t, colCache);
            var fkColInfo = info.FirstOrDefault(c => string.Equals(c.Name, fk.From, StringComparison.Ordinal));
            if (fkColInfo is null || !HasIntegerOrNumericAffinity(fkColInfo.Type, strictTables.Contains(t)))
            {
                unknown.Add(t);
                continue;
            }
            var pkCols = info.Where(c => c.Pk > 0).ToList();
            string? surrogatePk;
            if (pkCols.Any(c => c.Name == fk.From))
                surrogatePk = null;
            else if (pkCols.Count == 1 && pkCols[0].Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase) && !withoutRowId.Contains(t)
                && !IndexList(db, "main", t, idxCache).Any(idx => string.Equals(idx.Origin, "pk", StringComparison.Ordinal)))
                surrogatePk = pkCols[0].Name;
            else { unknown.Add(t); continue; }

            if (!UniqueIndexesCover(db, t, fk.From, surrogatePk, idxCache, idxInfoCache)) { unknown.Add(t); continue; }
            var spec = new ChildTableSpec(t, fk.From, surrogatePk);
            if (fk.Table == "character_saves") charChildren.Add(spec);
            else if (fk.Table == "stash_saves") stashChildren.Add(spec);
            else itemChildren.Add(spec);
        }

        return new(charChildren, stashChildren, itemChildren, accountLeague, unknown);
    }

    /// <summary>The table has exactly these columns, in this order, with the types and key the servers give them.</summary>
    static bool KnownShape(List<ColumnInfo> info, string table, string[] columns) =>
        info.Select(c => c.Name).SequenceEqual(columns, StringComparer.Ordinal)
            && info.All(c => c.Type.Equals(IntegerCols.Contains(c.Name) ? "INTEGER" : "TEXT", StringComparison.OrdinalIgnoreCase)
                && c.Pk == (Keys.GetValueOrDefault(table)?.GetValueOrDefault(c.Name, 0) ?? 0));

    /// <summary>The database has no updates_verified, or the servers' own: nothing generated in it, no foreign key.</summary>
    static bool KnownUpdatesVerified(
        SqliteConnection db,
        string schema,
        HashSet<string> tables,
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? colCache = null,
        Dictionary<(string Schema, string Table), List<ForeignKeyInfo>>? fkCache = null) =>
        !tables.Contains("updates_verified")
        || KnownShape(TableColumns(db, schema, "updates_verified", colCache), "updates_verified", UpdatesVerifiedCols)
            && ReadRows(db, $"PRAGMA {Ident(schema)}.table_xinfo(updates_verified)").Count == UpdatesVerifiedCols.Length
            && ForeignKeys(db, schema, "updates_verified", fkCache).Count == 0;

    static bool InspectAuthSchema(
        SqliteConnection db,
        bool? isSplitArg = null,
        Dictionary<string, HashSet<string>>? tables = null,
        Dictionary<string, HashSet<string>>? relations = null,
        Dictionary<string, bool>? hasTriggersOrViews = null,
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? colCache = null,
        Dictionary<(string Schema, string Table), List<ForeignKeyInfo>>? fkCache = null)
    {
        bool isSplit = isSplitArg ?? IsSplit(db);
        string authSchema = isSplit ? "auth" : "main";
        HashSet<string> authTables;
        HashSet<string> authRelations;
        bool authHasTv;
        HashSet<string> mainRelations;
        if (tables is not null && relations is not null && hasTriggersOrViews is not null)
        {
            authTables = tables[authSchema];
            authRelations = relations[authSchema];
            authHasTv = hasTriggersOrViews[authSchema];
            mainRelations = isSplit ? relations["main"] : [];
        }
        else
        {
            var authCat = ReadSchemaCatalog(db, authSchema);
            authTables = authCat.Tables;
            authRelations = authCat.Relations;
            authHasTv = authCat.HasTriggersOrViews;
            mainRelations = isSplit ? ReadSchemaCatalog(db, "main").Relations : [];
        }
        Require(authTables.Contains("accounts"),
            "This database has no supported account tables. Use Create account to initialize LocalExile's account store.");
        Require(!authRelations.Any(n => Fold(n) == "accounts" && n != "accounts"), "The account storage layout is not supported.");
        if (isSplit)
            Require(!mainRelations.Any(n => Fold(n) == "accounts"), "The account storage layout is not supported.");
        var info = TableColumns(db, authSchema, "accounts", colCache);
        Require(Schema["accounts"].All(c => info.Any(i => i.Name == c)), "The account storage layout is not supported.");
        bool compatible = KnownShape(info, "accounts", Schema["accounts"])
            && ForeignKeys(db, authSchema, "accounts", fkCache).Count == 0
            && !authTables.Any(t => ForeignKeys(db, authSchema, t, fkCache).Any(fk => Fold(fk.Table) == "accounts"))
            && KnownUpdatesVerified(db, authSchema, authTables, colCache, fkCache);
        if (isSplit)
        {
            compatible &= authTables.All(t => t is "accounts" or "updates" or "updates_verified")
                && KnownShape(TableColumns(db, "auth", "updates", colCache), "updates", UpdatesCols)
                && ForeignKeys(db, "auth", "updates", fkCache).Count == 0;
        }
        compatible &= !authHasTv;
        return compatible;
    }

    static readonly HashSet<string> BuiltinCollations = new(StringComparer.Ordinal) { "binary", "nocase", "rtrim" };
    static readonly string[] MetaProbeErrorKeywords =
    [
        "no such collation", "no query solution", "on conflict", "constraint", "generated",
        "cannot store", "datatype mismatch", "virtual table", "foreign key mismatch",
        "no such table", "no such column", "unknown function", "no such function",
        "wrong number of arguments", "no such module", "may not be modified",
        "cannot insert", "cannot upsert",
    ];

    static bool IsSqliteWhitespace(char ch) => ch is ' ' or '\t' or '\n' or '\r' or '\f' or '\ufeff';
    static readonly Regex NumericTextRegex = new(@"\A[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\z", RegexOptions.CultureInvariant);
    static readonly Regex IntTextRegex = new(@"\A([+-]?)([0-9]+)\z", RegexOptions.CultureInvariant);
    static readonly Regex SciNumRegex = new(@"\A([+-]?)(?:([0-9]+)(?:\.([0-9]*))?|\.([0-9]+))(?:[eE]([+-]?[0-9]+))?\z", RegexOptions.CultureInvariant);
    static bool IsSqliteWordStart(char ch) => char.IsAsciiLetter(ch) || ch == '_' || ch >= 0x80;
    static bool IsSqliteWordCont(char ch) => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '$' || ch >= 0x80;

    static List<(string Kind, string Value)> SqlTokens(string sql)
    {
        var tokens = new List<(string, string)>();
        int i = 0, n = sql.Length;
        while (i < n)
        {
            char ch = sql[i];
            if (IsSqliteWhitespace(ch))
            {
                i++;
            }
            else if (ch == '-' && i + 1 < n && sql[i + 1] == '-')
            {
                i += 2;
                while (i < n && sql[i] != '\n') i++;
            }
            else if (ch == '/' && i + 1 < n && sql[i + 1] == '*')
            {
                int end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? n : end + 2;
            }
            else if (ch is 'x' or 'X' && i + 1 < n && sql[i + 1] == '\'')
            {
                int end = sql.IndexOf('\'', i + 2);
                string val = end < 0 ? sql[(i + 2)..] : sql[(i + 2)..end];
                i = end < 0 ? n : end + 1;
                tokens.Add(("blob", val));
            }
            else if (ch is '\'' or '"' or '`')
            {
                char quote = ch;
                i++;
                var sb = new StringBuilder();
                while (i < n)
                {
                    if (sql[i] == quote)
                    {
                        if (i + 1 < n && sql[i + 1] == quote)
                        {
                            sb.Append(quote);
                            i += 2;
                        }
                        else
                        {
                            i++;
                            break;
                        }
                    }
                    else
                    {
                        sb.Append(sql[i]);
                        i++;
                    }
                }
                tokens.Add((quote == '\'' ? "string" : "quoted", sb.ToString()));
            }
            else if (ch == '[')
            {
                int end = sql.IndexOf(']', i + 1);
                if (end < 0)
                {
                    tokens.Add(("quoted", sql[(i + 1)..]));
                    i = n;
                }
                else
                {
                    tokens.Add(("quoted", sql[(i + 1)..end]));
                    i = end + 1;
                }
            }
            else if (char.IsAsciiDigit(ch) || (ch == '.' && i + 1 < n && char.IsAsciiDigit(sql[i + 1])))
            {
                int start = i;
                if (ch == '0' && i + 1 < n && sql[i + 1] is 'x' or 'X')
                {
                    i += 2;
                    while (i < n && char.IsAsciiHexDigit(sql[i])) i++;
                }
                else
                {
                    while (i < n && char.IsAsciiDigit(sql[i])) i++;
                    if (i < n && sql[i] == '.')
                    {
                        i++;
                        while (i < n && char.IsAsciiDigit(sql[i])) i++;
                    }
                    if (i < n && sql[i] is 'e' or 'E')
                    {
                        int j = i + 1;
                        if (j < n && sql[j] is '+' or '-') j++;
                        if (j < n && char.IsAsciiDigit(sql[j]))
                        {
                            i = j + 1;
                            while (i < n && char.IsAsciiDigit(sql[i])) i++;
                        }
                    }
                }
                tokens.Add(("number", sql[start..i]));
            }
            else if (IsSqliteWordStart(ch))
            {
                int start = i;
                i++;
                while (i < n && IsSqliteWordCont(sql[i])) i++;
                tokens.Add(("word", sql[start..i]));
            }
            else
            {
                tokens.Add(("sym", ch.ToString()));
                i++;
            }
        }
        return tokens;
    }

    static string ClassifyDecimalNumber(string sign, string fv)
    {
        if (fv.Contains('.') || fv.Contains('e')) return "real";
        string digits = fv.TrimStart('0');
        if (digits.Length == 0) digits = "0";
        if (digits.Length > 19) return "real";
        return long.TryParse(sign + digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) ? "int" : "real";
    }

    static bool StrictIntFromFloat(string text)
    {
        var m = SciNumRegex.Match(text);
        if (!m.Success) return false;
        string sign = m.Groups[1].Value;
        string intPart = m.Groups[2].Success ? m.Groups[2].Value : "";
        string fracPart = m.Groups[3].Success ? m.Groups[3].Value : (m.Groups[4].Success ? m.Groups[4].Value : "");
        string rawDigits = intPart + fracPart;
        string mantissa = rawDigits.TrimStart('0');
        if (mantissa.Length == 0)
            return sign != "-";
        string sig = mantissa.TrimEnd('0');
        int trailing = mantissa.Length - sig.Length;
        int exp = 0;
        if (m.Groups[5].Success)
        {
            string expStr = m.Groups[5].Value;
            string expAbs = expStr.TrimStart('+', '-', '0');
            if (expAbs.Length > 9) return false;
            if (!int.TryParse(expStr, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exp))
                return false;
        }
        int scale = -fracPart.Length + trailing + exp;
        if (scale < 0 || sig.Length + scale > 19) return false;
        string intText = sign + sig + new string('0', scale);
        if (!long.TryParse(intText, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long iv))
            return false;
        if (iv <= long.MinValue || iv >= long.MaxValue) return false;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double f))
            return false;
        if (!double.IsFinite(f) || (f == 0.0 && double.IsNegative(f))) return false;
        return f > -9223372036854775808.0 && f < 9223372036854775808.0;
    }

    static bool StrictDefaultCompatible(string colType, string litKind, string? rawVal, string? numericText)
    {
        string ct = Fold(colType);
        if (ct == "any") return true;
        if (ct == "text") return litKind is "text" or "int" or "real";
        if (ct == "blob") return litKind == "blob";
        if (ct == "real")
        {
            if (litKind is "int" or "real") return true;
            if (litKind == "text" && rawVal is not null)
            {
                string s = rawVal.Trim(' ', '\t', '\n', '\r', '\f');
                if (!NumericTextRegex.IsMatch(s)) return false;
                return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double f) && double.IsFinite(f);
            }
            return false;
        }
        if (ct is "int" or "integer")
        {
            if (litKind == "int") return true;
            if (litKind == "real" && numericText is not null) return StrictIntFromFloat(numericText);
            if (litKind == "text" && rawVal is not null)
            {
                string s = rawVal.Trim(' ', '\t', '\n', '\r', '\f');
                var m = IntTextRegex.Match(s);
                if (m.Success)
                    return ClassifyDecimalNumber(m.Groups[1].Value, m.Groups[2].Value) == "int";
                if (NumericTextRegex.IsMatch(s))
                    return StrictIntFromFloat(s);
            }
            return false;
        }
        return false;
    }

    static bool IsSafeMetaDefault(object? dflt, string colType, bool isStrict, bool allowNull = false)
    {
        if (dflt is not string raw) return false;
        var toks = SqlTokens(raw);
        while (toks.Count >= 2 && toks[0] == ("sym", "(") && toks[^1] == ("sym", ")"))
        {
            int depth = 0;
            bool wraps = true;
            for (int i = 0; i < toks.Count - 1; i++)
            {
                if (toks[i].Kind == "sym" && toks[i].Value == "(") depth++;
                else if (toks[i].Kind == "sym" && toks[i].Value == ")")
                {
                    depth--;
                    if (depth == 0)
                    {
                        wraps = false;
                        break;
                    }
                }
            }
            if (!wraps) break;
            toks = toks.GetRange(1, toks.Count - 2);
        }
        if (toks.Count == 0) return false;
        string litKind;
        string? rawVal = null;
        string? numericText = null;
        if (toks.Count == 1)
        {
            var (kind, val) = toks[0];
            if (allowNull && kind == "word" && string.Equals(Fold(val), "null", StringComparison.Ordinal)) return true;
            if (kind == "string") { litKind = "text"; rawVal = val; }
            else if (kind == "blob") litKind = "blob";
            else if (kind == "word" && Fold(val) is "current_time" or "current_date" or "current_timestamp") litKind = "text";
            else if (kind == "number")
            {
                string fv = Fold(val);
                if (fv.StartsWith("0x", StringComparison.Ordinal))
                {
                    string digits = fv[2..].TrimStart('0');
                    if (digits.Length == 0) digits = "0";
                    if (digits.Length > 16) return false;
                    litKind = "int";
                }
                else
                {
                    litKind = ClassifyDecimalNumber("", fv);
                    numericText = fv;
                }
            }
            else return false;
        }
        else if (toks.Count == 2 && toks[0] is { Kind: "sym", Value: "+" or "-" } && toks[1].Kind == "number")
        {
            string sign = toks[0].Value;
            string fv = Fold(toks[1].Value);
            if (fv.StartsWith("0x", StringComparison.Ordinal))
            {
                string digits = fv[2..].TrimStart('0');
                if (digits.Length == 0) digits = "0";
                if (digits.Length > 16 || (sign == "-" && digits.Length == 16 && string.Equals(digits, "8000000000000000", StringComparison.Ordinal)))
                    return false;
                litKind = "int";
            }
            else
            {
                litKind = ClassifyDecimalNumber(sign, fv);
                numericText = sign + fv;
            }
        }
        else
        {
            return false;
        }
        if (!isStrict) return true;
        return StrictDefaultCompatible(colType, litKind, rawVal, numericText);
    }

    static (bool HasCustomCollation, bool HasCheck) MetaDdlFlags(string? sql)
    {
        if (string.IsNullOrEmpty(sql)) return (false, false);
        var tokens = SqlTokens(sql);
        bool hasCustom = false;
        bool hasCheck = false;
        for (int i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind != "word") continue;
            string fw = Fold(tokens[i].Value);
            if (fw == "collate")
            {
                if (i + 1 >= tokens.Count)
                {
                    hasCustom = true;
                }
                else
                {
                    var next = tokens[i + 1];
                    if (next.Kind is not ("word" or "quoted" or "string") || !BuiltinCollations.Contains(Fold(next.Value)))
                        hasCustom = true;
                }
            }
            else if (fw == "check")
            {
                hasCheck = true;
            }
        }
        return (hasCustom, hasCheck);
    }

    static List<List<(string Kind, string Value)>>? MetaClauseList(List<(string Kind, string Value)> tokens)
    {
        int lp = tokens.FindIndex(t => t == ("sym", "("));
        if (lp < 0) return null;
        int depth = 0, rp = -1;
        for (int i = lp; i < tokens.Count; i++)
        {
            if (tokens[i] == ("sym", "(")) depth++;
            else if (tokens[i] == ("sym", ")"))
            {
                depth--;
                if (depth == 0) { rp = i; break; }
            }
        }
        if (rp < 0) return null;
        var clauses = new List<List<(string Kind, string Value)>>();
        var cur = new List<(string Kind, string Value)>();
        depth = 0;
        for (int i = lp + 1; i < rp; i++)
        {
            var tok = tokens[i];
            if (tok == ("sym", "(")) { depth++; cur.Add(tok); }
            else if (tok == ("sym", ")")) { depth--; cur.Add(tok); }
            else if (tok == ("sym", ",") && depth == 0)
            {
                if (cur.Count > 0) { clauses.Add(cur); cur = []; }
            }
            else cur.Add(tok);
        }
        if (cur.Count > 0) clauses.Add(cur);
        return clauses;
    }

    static bool IsMetaIdentToken((string Kind, string Value) tok) =>
        tok.Kind is "word" or "quoted" or "string";

    static bool MetaHasUnsafeReplace(string? sql, string keyCol, HashSet<string> nullableExtraCols)
    {
        if (string.IsNullOrEmpty(sql)) return false;
        var tokens = SqlTokens(sql);
        if (!tokens.Any(t => t.Kind == "word" && string.Equals(Fold(t.Value), "replace", StringComparison.Ordinal)))
            return false;
        var clauses = MetaClauseList(tokens);
        if (clauses is null) return true;
        string keyFold = Fold(keyCol);
        foreach (var clause in clauses)
        {
            if (!clause.Any(t => t.Kind == "word" && string.Equals(Fold(t.Value), "replace", StringComparison.Ordinal)))
                continue;
            int i = 0;
            if (clause.Count >= 2 && clause[0].Kind == "word" && string.Equals(Fold(clause[0].Value), "constraint", StringComparison.Ordinal))
            {
                if (!IsMetaIdentToken(clause[1])) return true;
                i = 2;
            }
            if (i >= clause.Count) return true;
            string fw = clause[i].Kind == "word" ? Fold(clause[i].Value) : "";
            if (fw is "primary" or "unique" or "check" or "foreign")
            {
                // SQLite permits adjacent table constraints with no comma separator.
                while (i < clause.Count)
                {
                    if (clause[i].Kind == "word" && string.Equals(Fold(clause[i].Value), "constraint", StringComparison.Ordinal))
                    {
                        if (i + 1 >= clause.Count || !IsMetaIdentToken(clause[i + 1])) return true;
                        i += 2;
                        if (i >= clause.Count) return true;
                    }
                    if (clause[i].Kind != "word") return true;
                    string kw = Fold(clause[i].Value);
                    if (kw is "primary" or "unique")
                    {
                        int j = i + 1;
                        if (kw == "primary")
                        {
                            if (j >= clause.Count || clause[j].Kind != "word" || !string.Equals(Fold(clause[j].Value), "key", StringComparison.Ordinal))
                                return true;
                            j++;
                        }
                        if (j >= clause.Count || clause[j] != ("sym", "(")) return true;
                        int depth = 0, end = -1;
                        for (int k = j; k < clause.Count; k++)
                        {
                            if (clause[k] == ("sym", "(")) depth++;
                            else if (clause[k] == ("sym", ")"))
                            {
                                depth--;
                                if (depth == 0) { end = k; break; }
                            }
                        }
                        if (end < 0) return true;
                        var inner = clause.GetRange(j + 1, end - j - 1);
                        bool singleOk = inner.Count > 0 && IsMetaIdentToken(inner[0]) && !inner.Any(t => t == ("sym", ","));
                        string? cf = singleOk ? Fold(inner[0].Value) : null;
                        i = end + 1;
                        if (i < clause.Count && clause[i].Kind == "word" && string.Equals(Fold(clause[i].Value), "on", StringComparison.Ordinal))
                        {
                            if (i + 2 >= clause.Count
                                || clause[i + 1].Kind != "word"
                                || !string.Equals(Fold(clause[i + 1].Value), "conflict", StringComparison.Ordinal)
                                || clause[i + 2].Kind != "word")
                                return true;
                            if (string.Equals(Fold(clause[i + 2].Value), "replace", StringComparison.Ordinal))
                            {
                                if (cf is null || (cf != keyFold && !nullableExtraCols.Contains(cf)))
                                    return true;
                            }
                            i += 3;
                        }
                        continue;
                    }
                    return true;
                }
                continue;
            }
            if (!IsMetaIdentToken(clause[0])) return true;
            string colFold = Fold(clause[0].Value);
            string? lastConstraint = null;
            int cDepth = 0;
            for (int idx = 1; idx < clause.Count; idx++)
            {
                var tok = clause[idx];
                if (tok == ("sym", "(")) cDepth++;
                else if (tok == ("sym", ")")) cDepth--;
                else if (cDepth == 0 && tok.Kind == "word")
                {
                    string w = Fold(tok.Value);
                    if (w == "constraint" && idx + 1 < clause.Count && IsMetaIdentToken(clause[idx + 1]))
                    {
                        idx++;
                    }
                    else if (w is "primary" or "unique" or "null" or "check" or "references" or "default" or "collate")
                    {
                        lastConstraint = w;
                    }
                    else if (w == "conflict" && idx + 1 < clause.Count && clause[idx + 1].Kind == "word"
                        && string.Equals(Fold(clause[idx + 1].Value), "replace", StringComparison.Ordinal))
                    {
                        if (lastConstraint == "null") { }
                        else if (lastConstraint is "primary" or "unique")
                        {
                            if (colFold != keyFold && !nullableExtraCols.Contains(colFold)) return true;
                        }
                        else return true;
                        idx++;
                    }
                }
            }
        }
        return false;
    }

    static bool IsNullDefault(object? dflt)
    {
        if (dflt is not string raw) return false;
        var toks = SqlTokens(raw);
        while (toks.Count >= 2 && toks[0] == ("sym", "(") && toks[^1] == ("sym", ")"))
        {
            int depth = 0;
            bool wraps = true;
            for (int i = 0; i < toks.Count - 1; i++)
            {
                if (toks[i].Kind == "sym" && toks[i].Value == "(") depth++;
                else if (toks[i].Kind == "sym" && toks[i].Value == ")")
                {
                    depth--;
                    if (depth == 0)
                    {
                        wraps = false;
                        break;
                    }
                }
            }
            if (!wraps) break;
            toks = toks.GetRange(1, toks.Count - 2);
        }
        return toks.Count == 1 && toks[0].Kind == "word" && string.Equals(Fold(toks[0].Value), "null", StringComparison.Ordinal);
    }

    static (bool Ok, List<string> KeyUniqueColls) MetaHasUniqueKey(
        SqliteConnection db,
        string metaTable,
        List<ColumnXInfo> xcols,
        string keyCol,
        string valCol,
        bool isStrict,
        bool isWithoutRowId,
        Dictionary<(string Schema, string Table), List<IndexInfo>>? idxCache,
        Dictionary<(string Schema, string Index), List<(string? Name, string Coll, int Key)>>? idxXInfoCache,
        string? metaSql = null)
    {
        var indexes = IndexList(db, "main", metaTable, idxCache);
        bool hasPkIndex = indexes.Any(idx => string.Equals(idx.Origin, "pk", StringComparison.Ordinal));
        string keyFold = Fold(keyCol);
        string valFold = Fold(valCol);
        int pkCount = xcols.Count(c => c.Pk > 0);
        var nullableExtraCols = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in xcols)
        {
            string nf = Fold(c.Name);
            string ct = Fold(c.Type);
            if (nf == keyFold)
            {
                if (c.Pk == 1 && pkCount == 1 && ct == "integer" && !isWithoutRowId && !hasPkIndex) return (false, []);
                if (isStrict && ct is not ("text" or "any")) return (false, []);
            }
            else if (nf == valFold)
            {
                if (c.Pk == 1 && pkCount == 1 && ct == "integer" && !isWithoutRowId && !hasPkIndex) return (false, []);
                if (isStrict && ct is not ("text" or "any")) return (false, []);
            }
            else if (c.Hidden is 2 or 3)
            {
                return (false, []);
            }
            else if (c.NotNull == 1)
            {
                if (!IsSafeMetaDefault(c.DefaultValue, ct, isStrict, allowNull: false)) return (false, []);
            }
            else
            {
                if (c.DefaultValue is not null && !IsSafeMetaDefault(c.DefaultValue, ct, isStrict, allowNull: true))
                    return (false, []);
                if (c.DefaultValue is null || IsNullDefault(c.DefaultValue))
                    nullableExtraCols.Add(nf);
            }
        }
        if (MetaHasUnsafeReplace(metaSql, keyCol, nullableExtraCols))
            return (false, []);
        bool foundUnique = false;
        var keyUniqueColls = new List<string>();
        foreach (var idx in indexes)
        {
            var xinfo = IndexXInfo(db, "main", idx.Name, idxXInfoCache);
            var keyEntries = xinfo.Where(r => r.Key == 1).ToList();
            if (keyEntries.Any(r => !BuiltinCollations.Contains(Fold(r.Coll)))) return (false, []);
            if (idx.Unique == 1)
            {
                string? singleCol = keyEntries.Count == 1 ? keyEntries[0].Name : null;
                string? singleFold = singleCol is not null ? Fold(singleCol) : null;
                if (string.Equals(singleFold, keyFold, StringComparison.Ordinal))
                {
                    if (idx.Partial != 0) return (false, []);
                    foundUnique = true;
                    keyUniqueColls.Add(Fold(keyEntries[0].Coll));
                }
                else if (string.Equals(idx.Origin, "pk", StringComparison.Ordinal)
                    && idx.Partial == 0
                    && keyEntries.Count > 0
                    && keyEntries.All(ke => ke.Name is string kc && (string.Equals(Fold(kc), keyFold, StringComparison.Ordinal) || string.Equals(Fold(kc), valFold, StringComparison.Ordinal))))
                {
                    continue;
                }
                else if (idx.Partial == 0
                    && idx.Origin is "u" or "c"
                    && singleFold is not null
                    && nullableExtraCols.Contains(singleFold))
                {
                    continue;
                }
                else
                {
                    return (false, []);
                }
            }
        }
        if (keyUniqueColls.Distinct(StringComparer.Ordinal).Count() > 1) return (false, []);
        return (foundUnique, keyUniqueColls);
    }

    /// <summary>Read migration markers from main.meta without decoding arbitrary values.
    /// A marker is satisfied iff SQLite finds exactly one matching row and its value storage class is 'text'.
    /// Ambiguous relational_saves is reported separately so direct writes stay disabled even when legacy tables
    /// are empty, while registration remains available when accounts_imported is valid.
    /// MetaInitOk reflects SetMeta compatibility on unimported stores (outgoing FKs, triggers, custom CHECK/index
    /// collations, unique key, extra NOT NULL/generated columns, and EXPLAIN upsert probe); already-imported valid
    /// markers keep registration enabled per docs/runtime-contract.md.</summary>
    static (bool AccountsImported, bool RelationalSaves, bool MetaUnreadable, bool RelAmbiguous, bool MetaInitOk) ReadMetaMarkers(
        SqliteConnection db,
        HashSet<string> mainTables,
        HashSet<string> mainRelations,
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? colCache,
        bool includeRelational,
        Dictionary<(string Schema, string Table), List<IndexInfo>>? idxCache = null,
        Dictionary<(string Schema, string Table), List<ForeignKeyInfo>>? fkCache = null,
        HashSet<string>? withoutRowId = null,
        HashSet<string>? strictTables = null,
        Dictionary<(string Schema, string Index), List<(string? Name, string Coll, int Key)>>? idxXInfoCache = null,
        Dictionary<(string Schema, string Table), List<ColumnXInfo>>? xcolCache = null,
        Dictionary<string, string>? tableSqlMap = null,
        HashSet<string>? virtualTables = null,
        HashSet<string>? triggerTables = null)
    {
        var matches = mainRelations.Where(n => Fold(n) == "meta").ToList();
        if (matches.Count == 0)
            return (false, false, false, false, true);
        if (matches.Count != 1 || !mainTables.Contains(matches[0]))
            return (false, false, true, false, false);
        string metaTable = matches[0];
        if (virtualTables is not null && virtualTables.Contains(metaTable))
            return (false, false, true, false, false);
        bool metaHasFk = ForeignKeys(db, "main", metaTable, fkCache).Count > 0;
        bool metaHasTrigger = triggerTables is not null && triggerTables.Contains(Fold(metaTable));
        var cols = TableColumns(db, "main", metaTable, colCache);
        var keyCols = cols.Where(c => Fold(c.Name) == "key").Select(c => c.Name).ToList();
        var valCols = cols.Where(c => Fold(c.Name) == "value").Select(c => c.Name).ToList();
        if (keyCols.Count != 1 || valCols.Count != 1)
            return (false, false, true, false, false);
        string keyCol = keyCols[0];
        string valCol = valCols[0];
        string metaSql;
        if (tableSqlMap is not null)
            metaSql = tableSqlMap.GetValueOrDefault(metaTable, "");
        else
            metaSql = Scalar(db, "SELECT sql FROM main.sqlite_master WHERE type='table' AND name=$n", ("$n", metaTable)) as string ?? "";
        var (metaHasCustomColl, metaHasCheck) = MetaDdlFlags(metaSql);
        bool isWr = withoutRowId is not null && withoutRowId.Contains(metaTable);
        bool isStrict = strictTables is not null && strictTables.Contains(metaTable);
        var xcols = TableXInfo(db, "main", metaTable, xcolCache);
        var (metaUniqueOk, keyUniqueColls) = MetaHasUniqueKey(db, metaTable, xcols, keyCol, valCol, isStrict, isWr, idxCache, idxXInfoCache, metaSql);
        bool metaInitOk = !metaHasFk && !metaHasTrigger && !metaHasCustomColl && !metaHasCheck && metaUniqueOk;
        string tSql = Ident(metaTable);
        string kSql = Ident(keyCol);
        string vSql = Ident(valCol);
        string sql = includeRelational
            ? "SELECT "
                + $"(SELECT COUNT(*) FROM main.{tSql} WHERE {kSql} = 'accounts_imported'), "
                + $"(SELECT typeof({vSql}) FROM main.{tSql} WHERE {kSql} = 'accounts_imported' LIMIT 1), "
                + $"(SELECT COUNT(*) FROM main.{tSql} WHERE {kSql} = 'relational_saves'), "
                + $"(SELECT typeof({vSql}) FROM main.{tSql} WHERE {kSql} = 'relational_saves' LIMIT 1)"
            : "SELECT "
                + $"(SELECT COUNT(*) FROM main.{tSql} WHERE {kSql} = 'accounts_imported'), "
                + $"(SELECT typeof({vSql}) FROM main.{tSql} WHERE {kSql} = 'accounts_imported' LIMIT 1)";
        long impCount;
        string? impType;
        long relCount = 0;
        string? relType = null;
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return (false, false, true, false, false);
            impCount = r.IsDBNull(0) ? 0 : r.GetInt64(0);
            impType = r.IsDBNull(1) ? null : r.GetString(1);
            if (includeRelational)
            {
                relCount = r.IsDBNull(2) ? 0 : r.GetInt64(2);
                relType = r.IsDBNull(3) ? null : r.GetString(3);
            }
        }
        catch (SqliteException ex) when (
            ex.Message.Contains("no such collation", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("no query solution", StringComparison.OrdinalIgnoreCase))
        {
            return (false, false, true, false, false);
        }
        if (impCount > 1) return (false, false, true, false, false);
        if (metaInitOk)
        {
            try
            {
                var colColls = new HashSet<string>(StringComparer.Ordinal);
                using (var eqCmd = db.CreateCommand())
                {
                    eqCmd.CommandText = $"EXPLAIN SELECT {kSql} = '' FROM main.{tSql}";
                    using var eqR = eqCmd.ExecuteReader();
                    while (eqR.Read())
                    {
                        if (!eqR.IsDBNull(1) && string.Equals(eqR.GetString(1), "Eq", StringComparison.Ordinal)
                            && !eqR.IsDBNull(5) && eqR.GetValue(5) is string p4)
                        {
                            int dash = p4.IndexOf('-');
                            colColls.Add(Fold(dash >= 0 ? p4[..dash] : p4));
                        }
                    }
                }
                if (colColls.Count != 1)
                {
                    metaInitOk = false;
                }
                else
                {
                    string colColl = colColls.First();
                    if (!BuiltinCollations.Contains(colColl) || keyUniqueColls.Any(c => !string.Equals(c, colColl, StringComparison.Ordinal)))
                        metaInitOk = false;
                }
                if (metaInitOk)
                {
                    using var probe = db.CreateCommand();
                    probe.CommandText = $"EXPLAIN INSERT INTO main.{tSql}({kSql},{vSql}) VALUES('','') ON CONFLICT({kSql}) DO UPDATE SET {vSql}=excluded.{vSql}";
                    using var pr = probe.ExecuteReader();
                    while (pr.Read()) { }
                }
            }
            catch (SqliteException ex) when (
                ex.SqliteErrorCode == 1
                || MetaProbeErrorKeywords.Any(k => ex.Message.Contains(k, StringComparison.OrdinalIgnoreCase)))
            {
                metaInitOk = false;
            }
        }
        bool imported = impCount == 1 && string.Equals(impType, "text", StringComparison.Ordinal);
        bool relAmbiguous = includeRelational && relCount > 1;
        bool relSaves = includeRelational && relCount == 1 && string.Equals(relType, "text", StringComparison.Ordinal);
        return (imported, relSaves, false, relAmbiguous, metaInitOk);
    }

    internal static bool CanRegisterAccounts(SqliteConnection db, List<LoadedAccount> accounts, bool writable, SchemaInfo? schemaInfo = null)
    {
        if (writable) return true;
        HashSet<string> mainTables;
        HashSet<string> mainRelations;
        HashSet<string>? withoutRowIdMain;
        HashSet<string>? strictMain;
        Dictionary<string, string>? tableSqlMain;
        HashSet<string>? virtualMain;
        HashSet<string>? triggerMain;
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? colCache;
        Dictionary<(string Schema, string Table), List<ColumnXInfo>>? xcolCache;
        Dictionary<(string Schema, string Table), List<ForeignKeyInfo>>? fkCache;
        Dictionary<(string Schema, string Table), List<IndexInfo>>? idxCache;
        Dictionary<(string Schema, string Index), List<(string? Name, string Coll, int Key)>>? idxXInfoCache;
        bool relFlag;
        if (schemaInfo is not null)
        {
            if (!schemaInfo.AuthCompatible || schemaInfo.MetaUnreadable) return false;
            if (schemaInfo.AccountsImported is { } cachedImported)
                return cachedImported || (accounts.Count == 0 && schemaInfo.MetaInitOk);
            mainTables = schemaInfo.Tables["main"];
            mainRelations = schemaInfo.Relations["main"];
            withoutRowIdMain = schemaInfo.WithoutRowId.GetValueOrDefault("main");
            strictMain = schemaInfo.StrictTables.GetValueOrDefault("main");
            tableSqlMain = schemaInfo.TableSql.GetValueOrDefault("main");
            virtualMain = schemaInfo.VirtualTables.GetValueOrDefault("main");
            triggerMain = schemaInfo.TriggerTables.GetValueOrDefault("main");
            colCache = schemaInfo.ColCache;
            xcolCache = schemaInfo.XColCache;
            fkCache = schemaInfo.FkCache;
            idxCache = schemaInfo.IdxCache;
            idxXInfoCache = schemaInfo.IdxXInfoCache;
            relFlag = schemaInfo.IsRelational;
        }
        else
        {
            if (!InspectAuthSchema(db)) return false;
            var cat = ReadSchemaCatalog(db, "main");
            mainTables = cat.Tables;
            mainRelations = cat.Relations;
            withoutRowIdMain = cat.WithoutRowId;
            strictMain = cat.StrictTables;
            tableSqlMain = cat.TableSql;
            virtualMain = cat.VirtualTables;
            triggerMain = cat.TriggerTables;
            colCache = null;
            xcolCache = null;
            fkCache = null;
            idxCache = null;
            idxXInfoCache = null;
            relFlag = IsRelational(db, mainTables, colCache);
        }
        var (imported, _, metaUnreadable, _, metaInitOk) = ReadMetaMarkers(
            db, mainTables, mainRelations, colCache, includeRelational: relFlag, idxCache, fkCache,
            withoutRowIdMain, strictMain, idxXInfoCache, xcolCache, tableSqlMain, virtualMain, triggerMain);
        if (metaUnreadable) return false;
        return imported || (accounts.Count == 0 && metaInitOk);
    }

    internal sealed record SchemaInfo(
        bool IsSplit,
        string[] Schemas,
        Dictionary<string, HashSet<string>> Tables,
        Dictionary<string, HashSet<string>> Relations,
        Dictionary<string, HashSet<string>> WithoutRowId,
        Dictionary<string, HashSet<string>> StrictTables,
        Dictionary<string, Dictionary<string, string>> TableSql,
        Dictionary<string, HashSet<string>> VirtualTables,
        Dictionary<string, HashSet<string>> TriggerTables,
        Dictionary<string, bool> HasTriggersOrViews,
        Dictionary<(string Schema, string Table), List<ColumnInfo>> ColCache,
        Dictionary<(string Schema, string Table), List<ColumnXInfo>> XColCache,
        Dictionary<(string Schema, string Table), List<ForeignKeyInfo>> FkCache,
        Dictionary<(string Schema, string Table), List<IndexInfo>> IdxCache,
        Dictionary<(string Schema, string Index), List<string?>> IdxInfoCache,
        Dictionary<(string Schema, string Index), List<(string? Name, string Coll, int Key)>> IdxXInfoCache,
        Dictionary<string, string> CoreSchemas,
        bool IsRelational,
        RelationalLayout? RelLayout,
        bool AuthCompatible,
        bool? AccountsImported,
        bool MetaUnreadable,
        bool RelAmbiguous,
        bool MetaInitOk);

    internal static (bool Compatible, SchemaInfo Info) InspectSchema(SqliteConnection db, bool checkImport = true)
    {
        bool isSplit = IsSplit(db);
        string[] schemas = isSplit ? ["main", "auth"] : ["main"];
        var tables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var relations = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var withoutRowId = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var strictTables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var tableSql = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var virtualTables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var triggerTables = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var hasTv = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (string schema in schemas)
        {
            var cat = ReadSchemaCatalog(db, schema);
            tables[schema] = cat.Tables;
            relations[schema] = cat.Relations;
            withoutRowId[schema] = cat.WithoutRowId;
            strictTables[schema] = cat.StrictTables;
            tableSql[schema] = cat.TableSql;
            virtualTables[schema] = cat.VirtualTables;
            triggerTables[schema] = cat.TriggerTables;
            hasTv[schema] = cat.HasTriggersOrViews;
        }
        var colCache = new Dictionary<(string Schema, string Table), List<ColumnInfo>>();
        var xcolCache = new Dictionary<(string Schema, string Table), List<ColumnXInfo>>();
        var fkCache = new Dictionary<(string Schema, string Table), List<ForeignKeyInfo>>();
        var idxCache = new Dictionary<(string Schema, string Table), List<IndexInfo>>();
        var idxInfoCache = new Dictionary<(string Schema, string Index), List<string?>>();
        var idxXInfoCache = new Dictionary<(string Schema, string Index), List<(string? Name, string Coll, int Key)>>();
        var allTables = tables.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);

        if (IsRelational(db, tables["main"], colCache))
        {
            Require(allTables.IsSupersetOf(["accounts", "account_characters", "character_saves"]),
                "This database has no supported account tables. Use Create account to initialize LocalExile's account store.");
            bool authCompatible = InspectAuthSchema(db, isSplit, tables, relations, hasTv, colCache, fkCache);
            bool compatible = authCompatible;
            var relCoreSchemas = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string coreTable in new[] { "accounts", "account_characters", "character_saves" })
                relCoreSchemas[coreTable] = ResolveCoreTableSchema(schemas, tables, relations, coreTable);
            var relLayout = DiscoverRelationalTables(db, tables["main"], isSplit, colCache, fkCache, withoutRowId["main"], idxCache, idxInfoCache, strictTables["main"]);
            compatible &= relLayout.Unknown.Count == 0;
            // Reject any unexpected FK targeting accounts (stock schema has none).
            foreach (string schema in schemas)
                foreach (string t in tables[schema])
                    if (ForeignKeys(db, schema, t, fkCache).Any(fk => Fold(fk.Table) == "accounts"))
                        compatible = false;
            // In a single database InspectAuthSchema has checked it.
            if (isSplit) compatible &= KnownUpdatesVerified(db, "main", tables["main"], colCache, fkCache);
            var allowedItemFks = new HashSet<(string From, string Table, string To)>
            {
                ("character", "character_saves", "id"),
                ("stash", "stash_saves", "id"),
                ("parent", "items", "id"),
            };
            foreach (var (table, (requiredCols, pkMap)) in RelationalRequired)
            {
                if (!tables["main"].Contains(table))
                {
                    Require(table is not ("account_characters" or "character_saves"), "The account storage layout is not supported.");
                    compatible = false;
                    continue;
                }
                var info = TableColumns(db, "main", table, colCache);
                var cols = info.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                if (table == "account_characters")
                    Require(cols.IsSupersetOf(RelationalBrowseAccountCharacters), "The account storage layout is not supported.");
                else if (table == "character_saves")
                    Require(cols.IsSupersetOf(RelationalBrowseCharacterSaves), "The account storage layout is not supported.");
                compatible &= cols.IsSupersetOf(requiredCols);
                compatible &= info.All(c => (!pkMap.ContainsKey(c.Name) && c.Pk == 0) || c.Pk == pkMap.GetValueOrDefault(c.Name, 0));
                if (table is "character_saves" or "stash_saves" or "items")
                {
                    compatible &= !withoutRowId["main"].Contains(table)
                        && info.Any(c => c.Name == "id" && string.Equals(Fold(c.Type), "integer", StringComparison.Ordinal) && c.Pk == 1)
                        && !IndexList(db, "main", table, idxCache).Any(idx => string.Equals(idx.Origin, "pk", StringComparison.Ordinal));
                }
                var colTypes = info.ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
                if (table == "account_characters")
                    compatible &= HasTextAffinity(colTypes.GetValueOrDefault("id"))
                        && HasTextAffinity(colTypes.GetValueOrDefault("account_id"))
                        && HasTextAffinity(colTypes.GetValueOrDefault("name"));
                else if (table == "character_saves")
                    compatible &= HasTextAffinity(colTypes.GetValueOrDefault("name"));
                else if (table == "stash_saves")
                    compatible &= HasTextAffinity(colTypes.GetValueOrDefault("account"));
                if (table is "character_saves" or "stash_saves" or "account_characters")
                    compatible &= ForeignKeys(db, "main", table, fkCache).Count == 0;
                else if (table == "items")
                {
                    bool itemsStrict = strictTables["main"].Contains(table);
                    foreach (string ownerCol in new[] { "character", "stash", "parent" })
                        if (colTypes.TryGetValue(ownerCol, out string? ocType) && !HasIntegerOrNumericAffinity(ocType, itemsStrict))
                            compatible = false;
                    var itemFks = ForeignKeys(db, "main", table, fkCache);
                    var fkIdCounts = new Dictionary<int, int>();
                    foreach (var fk in itemFks)
                        fkIdCounts[fk.Id] = fkIdCounts.GetValueOrDefault(fk.Id) + 1;
                    foreach (var fk in itemFks)
                    {
                        var target = (Fold(fk.From), Fold(fk.Table), fk.To is null ? "id" : Fold(fk.To));
                        if (fk.Seq != 0 || fkIdCounts[fk.Id] != 1
                            || !allowedItemFks.Contains(target)
                            || !string.Equals(Fold(fk.OnUpdate), "no action", StringComparison.Ordinal)
                            || Fold(fk.OnDelete) is not ("no action" or "restrict"))
                            compatible = false;
                    }
                }
            }
            foreach (string knownNoFk in new[] { "account_friends", "updates", "account_characters_json", "characters", "deleted_characters", "stashes", "stash_tabs" })
                if (tables["main"].Contains(knownNoFk))
                    compatible &= ForeignKeys(db, "main", knownNoFk, fkCache).Count == 0;
            if (tables["main"].Contains("account_friends"))
            {
                var afTypes = TableColumns(db, "main", "account_friends", colCache).ToDictionary(c => c.Name, c => c.Type, StringComparer.Ordinal);
                compatible &= HasTextAffinity(afTypes.GetValueOrDefault("owner")) && HasTextAffinity(afTypes.GetValueOrDefault("friend"));
            }
            foreach (string s in schemas) compatible &= !hasTv[s];
            bool? accountsImported = null;
            bool metaUnreadable = false;
            bool relAmbiguous = false;
            bool metaInitOk = true;
            if (checkImport)
            {
                var (hasImported, hasRelationalSaves, unreadable, ambiguous, initOk) = ReadMetaMarkers(
                    db, tables["main"], relations["main"], colCache, includeRelational: true, idxCache, fkCache,
                    withoutRowId["main"], strictTables["main"], idxXInfoCache, xcolCache, tableSql["main"],
                    virtualTables["main"], triggerTables["main"]);
                metaUnreadable = unreadable;
                relAmbiguous = ambiguous;
                metaInitOk = initOk;
                bool hasLegacyRows = !metaUnreadable && !relAmbiguous && !hasRelationalSaves && RelationalLegacyTables.Any(t =>
                    tables["main"].Contains(t) && Scalar(db, $"SELECT 1 FROM main.{Ident(t)} LIMIT 1") is not null);
                accountsImported = hasImported;
                compatible &= !metaUnreadable && !relAmbiguous && metaInitOk && hasImported && (hasRelationalSaves || !hasLegacyRows);
            }
            return (compatible, new SchemaInfo(isSplit, schemas, tables, relations, withoutRowId, strictTables, tableSql, virtualTables, triggerTables, hasTv, colCache, xcolCache, fkCache, idxCache, idxInfoCache, idxXInfoCache, relCoreSchemas, IsRelational: true, relLayout, authCompatible, accountsImported, metaUnreadable, relAmbiguous, metaInitOk));
        }

        var expectedLayout = isSplit
            ? new Dictionary<string, Dictionary<string, string[]>>(StringComparer.Ordinal)
            {
                ["main"] = new Dictionary<string, string[]>(Schema.Where(kv => kv.Key != "accounts"), StringComparer.Ordinal)
                {
                    ["account_friends"] = ["owner", "friend"],
                    ["updates"] = UpdatesCols,
                },
                ["auth"] = new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["accounts"] = Schema["accounts"],
                    ["updates"] = UpdatesCols,
                },
            }
            : new Dictionary<string, Dictionary<string, string[]>>(StringComparer.Ordinal)
            {
                ["main"] = Schema,
            };

        Require(allTables.IsSupersetOf(["accounts", "account_characters", "characters"]),
            "This database has no supported account tables. Use Create account to initialize LocalExile's account store.");
        Require(!expectedLayout.ContainsKey("auth") || (tables["auth"].Contains("accounts") && !relations["main"].Any(n => Fold(n) == "accounts")),
            "The account storage layout is not supported.");
        var coreSchemas = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string coreTable in new[] { "accounts", "account_characters", "characters" })
            coreSchemas[coreTable] = ResolveCoreTableSchema(schemas, tables, relations, coreTable);
        if (expectedLayout.ContainsKey("auth"))
            Require(coreSchemas["accounts"] == "auth", "The account storage layout is not supported.");

        var updatesVerifiedOk = schemas.ToDictionary(s => s, s => KnownUpdatesVerified(db, s, tables[s], colCache, fkCache), StringComparer.Ordinal);
        bool ok = updatesVerifiedOk.Values.All(x => x);
        // Only from the database split on: a single JSON saves.db never had it.
        ok &= expectedLayout.All(kv =>
            (isSplit ? tables[kv.Key].Where(t => t != "updates_verified") : tables[kv.Key]).ToHashSet(StringComparer.Ordinal).SetEquals(kv.Value.Keys));
        foreach (var (schemaName, expectedTables) in expectedLayout)
        {
            foreach (var (table, expectedCols) in expectedTables)
            {
                if (!tables[schemaName].Contains(table))
                {
                    ok = false;
                    if (table is "account_characters" or "characters")
                    {
                        var actualInfo = TableColumns(db, coreSchemas[table], table, colCache);
                        Require(expectedCols.All(c => actualInfo.Any(i => i.Name == c)), "The account storage layout is not supported.");
                    }
                    continue;
                }
                var info = TableColumns(db, schemaName, table, colCache);
                if (table is "accounts" or "account_characters" or "characters")
                    Require(expectedCols.All(c => info.Any(i => i.Name == c)), "The account storage layout is not supported.");
                ok &= KnownShape(info, table, expectedCols);
                if (table is "accounts" or "account_characters" or "characters" or "deleted_characters" or "stashes" or "stash_tabs" or "account_friends" or "updates")
                    ok &= ForeignKeys(db, schemaName, table, fkCache).Count == 0;
            }
            ok &= !hasTv[schemaName];
        }
        string authSchemaName = isSplit ? "auth" : "main";
        bool authHasIncomingFk = false;
        // Reject any unexpected FK targeting accounts across all tables (stock schema has none).
        foreach (string schema in schemas)
            foreach (string t in tables[schema])
                if (ForeignKeys(db, schema, t, fkCache).Any(fk => Fold(fk.Table) == "accounts"))
                {
                    ok = false;
                    if (schema == authSchemaName) authHasIncomingFk = true;
                }
        bool authOk = ok || (
            tables[authSchemaName].Contains("accounts")
            && KnownShape(TableColumns(db, authSchemaName, "accounts", colCache), "accounts", Schema["accounts"])
            && ForeignKeys(db, authSchemaName, "accounts", fkCache).Count == 0
            && !authHasIncomingFk
            && updatesVerifiedOk[authSchemaName]
            && (!isSplit || (
                tables["auth"].Where(t => t != "updates_verified").ToHashSet(StringComparer.Ordinal).SetEquals(["accounts", "updates"])
                && KnownShape(TableColumns(db, "auth", "updates", colCache), "updates", UpdatesCols)
                && ForeignKeys(db, "auth", "updates", fkCache).Count == 0))
            && !hasTv[authSchemaName]);
        var (imported, _, metaUnreadableNonRel, _, metaInitOkNonRel) = ReadMetaMarkers(
            db, tables["main"], relations["main"], colCache, includeRelational: false, idxCache, fkCache,
            withoutRowId["main"], strictTables["main"], idxXInfoCache, xcolCache, tableSql["main"],
            virtualTables["main"], triggerTables["main"]);
        if (checkImport) ok &= !metaUnreadableNonRel && metaInitOkNonRel && imported;
        return (ok, new SchemaInfo(isSplit, schemas, tables, relations, withoutRowId, strictTables, tableSql, virtualTables, triggerTables, hasTv, colCache, xcolCache, fkCache, idxCache, idxInfoCache, idxXInfoCache, coreSchemas, IsRelational: false, null, authOk, imported, metaUnreadableNonRel, RelAmbiguous: false, metaInitOkNonRel));
    }

    internal static (List<LoadedAccount> Accounts, bool Writable, SchemaInfo Info) Snapshot(SqliteConnection db)
    {
        var (writable, schemaInfo) = InspectSchema(db);
        string accountsSchema = schemaInfo.CoreSchemas["accounts"];
        var mainTables = schemaInfo.Tables["main"];
        var colCache = schemaInfo.ColCache;
        var accounts = new List<LoadedAccount>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"SELECT id,name,account FROM {Ident(accountsSchema)}.\"accounts\" ORDER BY name COLLATE NOCASE,id LIMIT 2001";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string? id = r.GetValue(0) as string;
                string? name = r.GetValue(1) as string;
                string? raw = r.GetValue(2) as string;
                Require(id is not null && name is not null && raw is not null, "An account or save record is not text.");
                var data = ParseRecord(raw);
                accounts.Add(new LoadedAccount { Id = id!, Name = name!, RawAccountJson = raw!, Data = data });
            }
        }
        Require(accounts.Count <= 2000, "Too many accounts for this version of the account manager.");
        var owners = new Dictionary<string, LoadedAccount>(StringComparer.Ordinal);
        var byName = new Dictionary<string, LoadedAccount>(StringComparer.Ordinal);
        foreach (var a in accounts)
        {
            RequireIdentity(a.Id);
            Require(owners.TryAdd(a.Id, a) && byName.TryAdd(Fold(a.Name), a), "Account identities or names are not unique.");
            Require(string.Equals(a.Data["Id"]?.GetValue<string>(), a.Id, StringComparison.Ordinal)
                && string.Equals(a.Data["Name"]?.GetValue<string>(), a.Name, StringComparison.Ordinal),
                "Account identity columns and JSON disagree.");
            writable &= a.Data.All(kv => AccountFields.Contains(kv.Key));
        }
        if (schemaInfo.IsRelational)
        {
            var (relAccounts, relWritable) = SnapshotRelational(db, accounts, owners, byName, writable, schemaInfo);
            return (relAccounts, relWritable, schemaInfo);
        }

        string accountCharsSchema = schemaInfo.CoreSchemas["account_characters"];
        string charsSchema = schemaInfo.CoreSchemas["characters"];
        var chars = ReadRows(db, $"SELECT id,account_id,name,created_utc,character FROM {Ident(accountCharsSchema)}.\"account_characters\" ORDER BY created_utc,id LIMIT 48001");
        Require(chars.Count <= 48000, "Too many characters for this version of the account manager.");
        var charSaveOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in chars)
        {
            string? idVal = row["id"] as string;
            string? accountIdVal = row["account_id"] as string;
            string? charNameVal = row["name"] as string;
            string? createdUtcVal = row["created_utc"] as string;
            string? rawCharVal = row["character"] as string;
            Require(idVal is not null && accountIdVal is not null && charNameVal is not null
                && createdUtcVal is not null && rawCharVal is not null,
                "An account or save record is not text.");
            string id = RequireIdentity(idVal);
            string accountId = accountIdVal!;
            Require(owners.TryGetValue(accountId, out var owner), "A character points to an account that is missing.");
            string charName = charNameVal!;
            string createdUtc = createdUtcVal!;
            string rawChar = rawCharVal!;
            var data = ParseRecord(rawChar);
            Require(string.Equals(data["Id"]?.GetValue<string>(), id, StringComparison.Ordinal)
                && string.Equals(data["AccountId"]?.GetValue<string>(), accountId, StringComparison.Ordinal)
                && string.Equals(data["Name"]?.GetValue<string>(), charName, StringComparison.Ordinal),
                "Character identity columns and JSON disagree.");
            writable &= data.All(kv => CharacterFields.Contains(kv.Key));
            object? rawSave;
            if (!writable)
            {
                rawSave = Scalar(db, $"SELECT save FROM {Ident(charsSchema)}.\"characters\" WHERE name=$n LIMIT 1", ("$n", charName));
            }
            else
            {
                var savedDecl = ReadRows(db, $"SELECT name, save FROM {Ident(charsSchema)}.\"characters\" WHERE name=$n LIMIT 2", ("$n", charName));
                var savedNoCase = ReadRows(db, $"SELECT name FROM {Ident(charsSchema)}.\"characters\" WHERE name=$n COLLATE NOCASE LIMIT 2", ("$n", charName));
                if (savedDecl.Count > 1 || savedNoCase.Count > 1)
                    writable = false;
                var declNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in savedDecl)
                {
                    if (r.GetValueOrDefault("name") is string nm) declNames.Add(nm);
                    else writable = false;
                }
                var nocaseNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (var r in savedNoCase)
                {
                    if (r.GetValueOrDefault("name") is string nm) nocaseNames.Add(nm);
                    else writable = false;
                }
                if (!declNames.SetEquals(nocaseNames))
                    writable = false;
                foreach (string nm in declNames.Union(nocaseNames))
                    if (!charSaveOwners.TryAdd(nm, accountId))
                        writable = false;
                rawSave = savedDecl.Count > 0 ? savedDecl[0]["save"] : null;
            }
            Require(rawSave is null or DBNull or string, "An account or save record is not text.");
            string? saveJson = rawSave as string;
            var progress = saveJson is not null ? ParseRecord(saveJson) : new JsonObject();
            owner!.Characters.Add(new LoadedCharacter
            {
                Id = id,
                AccountId = accountId,
                Name = charName,
                CreatedUtc = createdUtc,
                RawCharacterJson = rawChar,
                Row = row,
                Data = data,
                RawSaveJson = saveJson,
                Progress = progress,
            });
        }

        var byNameTrimmed = BuildTrimmedAccountMap(accounts);
        var validLengths = byName.Keys.Select(k => k.Length).ToHashSet();
        var mainTableSql = schemaInfo.TableSql.GetValueOrDefault("main") ?? [];
        foreach (var a in accounts)
            if (IsReservedAccountName(a.Name)) writable = false;
        var stashOwners = new Dictionary<string, string?>(StringComparer.Ordinal);
        var tabOwners = new Dictionary<string, string?>(StringComparer.Ordinal);
        var badTabKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (table, isTabs) in new[] { ("stashes", false), ("stash_tabs", true) })
        {
            if (!mainTables.Contains(table)) continue;
            var aliasCache = new Dictionary<(string, string?), bool>();
            var cols = TableColumns(db, "main", table, colCache).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            string[] requiredCols = isTabs ? ["account", "tab", "items"] : ["account", "save"];
            Require(cols.IsSupersetOf(requiredCols), "The account storage layout is not supported.");
            string sql = $"SELECT * FROM \"main\".{Ident(table)} ORDER BY account" + (isTabs ? ",tab" : "");
            foreach (var row in ReadRows(db, sql))
            {
                string? key = row["account"] as string;
                Require(key is not null, "An account or save record is not text.");
                if (key!.Contains('\0')) writable = false;
                var (match, isLiteral) = ResolveStashOwner(key!, byName, validLengths);
                string? ownerId = match?.Id;
                if (!isTabs)
                    stashOwners[key!] = ownerId;
                else
                    tabOwners[key!] = ownerId;
                if (match is not null)
                {
                    if (!isTabs)
                    {
                        string? saveText = row["save"] as string;
                        Require(saveText is not null, "An account or save record is not text.");
                        ParseRecord(saveText);
                        match.Stashes.Add(row);
                    }
                    else
                    {
                        Require(row["tab"] is long tabId && tabId is >= int.MinValue and <= int.MaxValue,
                            "A character or stash identifier is not an integer.");
                        string? items = row["items"] as string;
                        Require(items is not null && items.Length <= 16 * 1024 * 1024, "A stash tab is unreadable.");
                        JsonNode? parsed;
                        try { parsed = JsonNode.Parse(items!); }
                        catch (JsonException) { throw new AccountStoreException("A stash tab is unreadable."); }
                        Require(parsed is JsonArray, "A stash tab is unreadable.");
                        match.Tabs.Add(row);
                    }
                    match.StashModes[key!] = isLiteral;
                }
                else
                {
                    if (isTabs && !(row["tab"] is long tabId && tabId is >= int.MinValue and <= int.MaxValue))
                        badTabKeys.Add(key!);
                }
                if (writable && HasRtrimOwnerAlias(db, table, key!, byName, byNameTrimmed, aliasCache, match?.Name, validLengths))
                    writable = false;
            }
        }

        if (mainTables.Contains("stashes") && mainTables.Contains("stash_tabs") && badTabKeys.Count > 0)
        {
            string? tabsColl = ColumnCollation(mainTableSql.GetValueOrDefault("stash_tabs"), "account");
            if (tabsColl is not null)
            {
                var headerNorm = stashOwners.Keys.Select(k => CollationNormKey(tabsColl, k)!.Value).ToHashSet();
                foreach (string badKey in badTabKeys)
                    if (headerNorm.Contains(CollationNormKey(tabsColl, badKey)!.Value))
                        throw new AccountStoreException("A character or stash identifier is not an integer.");
            }
            else
            {
                var headerBuckets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (string hKey in stashOwners.Keys)
                {
                    string g = Fold(hKey.TrimEnd(' '));
                    if (!headerBuckets.TryGetValue(g, out var list))
                        headerBuckets[g] = list = [];
                    list.Add(hKey);
                }
                foreach (string badKey in badTabKeys)
                {
                    if (stashOwners.ContainsKey(badKey))
                        throw new AccountStoreException("A character or stash identifier is not an integer.");
                    foreach (string hKey in headerBuckets.GetValueOrDefault(Fold(badKey.TrimEnd(' ')), []))
                        if (CollationMatches(db, "stash_tabs", hKey, badKey))
                            throw new AccountStoreException("A character or stash identifier is not an integer.");
                }
            }
        }

        if (writable && mainTables.Contains("stashes")
            && HasGroupOwnerConflict(db, "stashes", stashOwners, "stashes", stashOwners, ColumnCollation(mainTableSql.GetValueOrDefault("stashes"), "account")))
            writable = false;
        if (writable && mainTables.Contains("stashes") && mainTables.Contains("stash_tabs"))
        {
            string? stColl = ColumnCollation(mainTableSql.GetValueOrDefault("stashes"), "account");
            string? ttColl = ColumnCollation(mainTableSql.GetValueOrDefault("stash_tabs"), "account");
            if (HasGroupOwnerConflict(db, "stashes", stashOwners, "stash_tabs", tabOwners, stColl)
                || HasGroupOwnerConflict(db, "stash_tabs", tabOwners, "stash_tabs", tabOwners, ttColl)
                || HasGroupOwnerConflict(db, "stash_tabs", tabOwners, "stashes", stashOwners, ttColl))
                writable = false;
        }

        foreach (var a in accounts)
        {
            var rev = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["account"] = a.RawAccountJson,
                ["characters"] = a.Characters.Select(ch => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["account_id"] = ch.AccountId,
                    ["character"] = ch.RawCharacterJson,
                    ["created_utc"] = ch.CreatedUtc,
                    ["id"] = ch.Id,
                    ["name"] = ch.Name,
                    ["save"] = ch.RawSaveJson,
                }).ToList(),
                ["stashes"] = a.Stashes.Cast<object?>().ToList(),
                ["tabs"] = a.Tabs.Cast<object?>().ToList(),
            };
            a.Revision = HashCanonical(rev);
        }
        return (accounts, writable, schemaInfo);
    }

    static (List<LoadedAccount> Accounts, bool Writable) SnapshotRelational(
        SqliteConnection db,
        List<LoadedAccount> accounts,
        Dictionary<string, LoadedAccount> owners,
        Dictionary<string, LoadedAccount> byName,
        bool writable,
        SchemaInfo schemaInfo)
    {
        var tables = schemaInfo.Tables["main"];
        var colCache = schemaInfo.ColCache;
        var layout = schemaInfo.RelLayout!;
        bool hasAsc = tables.Contains("character_ascendancies");
        if (hasAsc)
        {
            var ascCols = TableColumns(db, "main", "character_ascendancies", colCache).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            Require(ascCols.IsSupersetOf(["save", "family", "ascendancy"]), "The account storage layout is not supported.");
        }
        bool hasItems = tables.Contains("items");
        HashSet<string> itemCols = [];
        if (hasItems)
        {
            itemCols = TableColumns(db, "main", "items", colCache).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            Require(itemCols.Contains("character"), "The account storage layout is not supported.");
        }
        bool hasStashSaves = tables.Contains("stash_saves");
        bool hasHeaders = hasStashSaves && tables.Contains("stash_tab_headers");
        if (hasStashSaves)
        {
            var ssCols = TableColumns(db, "main", "stash_saves", colCache).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            Require(ssCols.IsSupersetOf(["id", "account"]), "The account storage layout is not supported.");
        }
        if (hasHeaders)
        {
            var shCols = TableColumns(db, "main", "stash_tab_headers", colCache).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            Require(shCols.IsSupersetOf(["stash", "tab"]), "The account storage layout is not supported.");
        }
        var chars = ReadRows(db, "SELECT * FROM \"main\".\"account_characters\" ORDER BY created_utc,id LIMIT 48001");
        Require(chars.Count <= 48000, "Too many characters for this version of the account manager.");
        var saveOwners = new Dictionary<long, string>();
        foreach (var row in chars)
        {
            string? idVal = row["id"] as string;
            string? accountIdVal = row["account_id"] as string;
            string? charNameVal = row["name"] as string;
            string? leagueVal = row["league"] as string;
            string? createdUtcVal = row["created_utc"] as string;
            string? lastPlayedUtcVal = row["last_played_utc"] as string;
            Require(idVal is not null && accountIdVal is not null && charNameVal is not null
                && leagueVal is not null && createdUtcVal is not null && lastPlayedUtcVal is not null,
                "An account or save record is not text.");
            string areaIdVal = "";
            if (row.TryGetValue("area_id", out object? rawAreaId))
            {
                Require(rawAreaId is string, "An account or save record is not text.");
                areaIdVal = (string)rawAreaId!;
            }
            foreach (string col in new[] { "last_town", "hardcore_death_league", "hardcore_death_utc" })
            {
                if (row.TryGetValue(col, out object? val) && val is not null)
                    Require(val is string, "An account or save record is not text.");
            }
            string id = RequireIdentity(idVal);
            string accountId = accountIdVal!;
            Require(owners.TryGetValue(accountId, out var owner), "A character points to an account that is missing.");
            string charName = charNameVal!;
            string createdUtc = createdUtcVal!;
            var data = new JsonObject
            {
                ["Id"] = id,
                ["AccountId"] = accountId,
                ["Name"] = charName,
                ["Class"] = ToJsonNode(row.GetValueOrDefault("class")),
                ["Level"] = ToJsonNode(row.GetValueOrDefault("level")),
                ["League"] = leagueVal!,
                ["AreaId"] = areaIdVal,
                ["CreatedUtc"] = createdUtc,
                ["LastPlayedUtc"] = lastPlayedUtcVal!,
                ["LastTown"] = ToJsonNode(row.GetValueOrDefault("last_town")),
                ["Portrait"] = ToJsonNode(row.GetValueOrDefault("portrait") ?? 0L),
                ["PortraitFrame"] = ToJsonNode(row.GetValueOrDefault("portrait_frame") ?? 0L),
            };

            var saveRowsDecl = ReadRows(db, "SELECT * FROM \"main\".\"character_saves\" WHERE name=$n AND deleted_utc IS NULL LIMIT 2", ("$n", charName));
            var saveRowsNoCase = ReadRows(db, "SELECT id FROM \"main\".\"character_saves\" WHERE name=$n COLLATE NOCASE AND deleted_utc IS NULL LIMIT 2", ("$n", charName));
            Require(saveRowsNoCase.Count <= 1 && saveRowsDecl.Count <= 1, "Multiple active character saves match the same character name.");
            var declRow = saveRowsDecl.Count > 0 ? saveRowsDecl[0] : null;
            var nocaseRow = saveRowsNoCase.Count > 0 ? saveRowsNoCase[0] : null;
            long? declId = null;
            if (declRow is not null)
            {
                Require(declRow.TryGetValue("id", out object? rawDid) && rawDid is long, "A character or stash identifier is not an integer.");
                declId = (long)rawDid!;
            }
            long? nocaseId = null;
            if (nocaseRow is not null)
            {
                Require(nocaseRow.TryGetValue("id", out object? rawNid) && rawNid is long, "A character or stash identifier is not an integer.");
                nocaseId = (long)rawNid!;
            }
            if (nocaseId != declId) writable = false;
            if (declId is { } did && !saveOwners.TryAdd(did, accountId)) writable = false;
            if (nocaseId is { } nid && nid != declId && !saveOwners.TryAdd(nid, accountId)) writable = false;
            var saveRow = declRow;
            long? saveId = declId;

            var progress = new JsonObject();
            if (hasAsc && saveId is { } sid)
            {
                var ascRows = ReadRows(db, "SELECT family, ascendancy FROM \"main\".\"character_ascendancies\" WHERE save=$s", ("$s", sid));
                if (ascRows.Count > 0 && ascRows[0]["family"] is string family && ascRows[0]["ascendancy"] is string ascId && ascId.Length > 0)
                {
                    progress["MainAscendancy"] = new JsonObject
                    {
                        ["Selection"] = new JsonObject
                        {
                            ["Family"] = family,
                            ["Id"] = ascId,
                        },
                    };
                }
            }

            long itemCount = hasItems && saveId is { } itemSid
                ? Convert.ToInt64(Scalar(db, "SELECT count(*) FROM \"main\".\"items\" WHERE character=$s", ("$s", itemSid)) ?? 0L, CultureInfo.InvariantCulture)
                : 0L;

            owner!.Characters.Add(new LoadedCharacter
            {
                Id = id,
                AccountId = accountId,
                Name = charName,
                CreatedUtc = createdUtc,
                Row = row,
                Data = data,
                SaveId = saveId,
                SaveRow = saveRow,
                Progress = progress,
                ItemCount = itemCount,
            });
        }

        var byNameTrimmed = BuildTrimmedAccountMap(accounts);
        var validLengths = byName.Keys.Select(k => k.Length).ToHashSet();
        var mainTableSql = schemaInfo.TableSql.GetValueOrDefault("main") ?? [];
        foreach (var a in accounts)
            if (IsReservedAccountName(a.Name)) writable = false;
        var stashChildSpecs = layout.StashChildren
            .Select(c => (c.Table, c.FkCol))
            .Where(p => p.Table != "stash_tab_headers")
            .OrderBy(p => p.Table, StringComparer.Ordinal)
            .ThenBy(p => p.FkCol, StringComparer.Ordinal)
            .ToList();
        var itemChildSpecs = layout.ItemChildren
            .Select(c => (c.Table, c.FkCol))
            .OrderBy(p => p.Table, StringComparer.Ordinal)
            .ThenBy(p => p.FkCol, StringComparer.Ordinal)
            .ToList();
        bool hasItemStashRev = hasItems && itemCols.Contains("id") && itemCols.Contains("stash");
        var ownedStashes = new List<(long StashId, LoadedAccount Owner)>();
        var tradeStashes = new Dictionary<long, List<string>>();
        var tradeEntries = new Dictionary<long, Dictionary<string, object?>>();
        if (hasStashSaves)
        {
            var stashSaveOwners = new Dictionary<string, string?>(StringComparer.Ordinal);
            var stashSaveAliasCache = new Dictionary<(string, string?), bool>();
            foreach (var row in ReadRows(db, "SELECT * FROM \"main\".\"stash_saves\" ORDER BY account"))
            {
                string? key = row["account"] as string;
                Require(key is not null, "An account or save record is not text.");
                Require(row.TryGetValue("id", out object? rawStashId) && rawStashId is long,
                    "A character or stash identifier is not an integer.");
                long stashId = (long)rawStashId!;
                if (key!.Contains('\0')) writable = false;
                var (match, isLiteral) = ResolveStashOwner(key!, byName, validLengths);
                stashSaveOwners[key!] = match?.Id;
                if (match is not null)
                {
                    match.Stashes.Add(row);
                    match.StashModes[key!] = isLiteral;
                    ownedStashes.Add((stashId, match));
                    if (Fold(key!).StartsWith("trade:", StringComparison.Ordinal))
                    {
                        if (!tradeStashes.TryGetValue(stashId, out var ownersForSid))
                            tradeStashes[stashId] = ownersForSid = [];
                        if (!ownersForSid.Contains(match.Id, StringComparer.Ordinal))
                            ownersForSid.Add(match.Id);
                        if (!tradeEntries.ContainsKey(stashId))
                        {
                            tradeEntries[stashId] = new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["stash"] = stashId,
                                ["stash_children"] = stashChildSpecs.ToDictionary(s => s.Table, _ => (object?)new List<object?>(), StringComparer.Ordinal),
                                ["items"] = new List<object?>(),
                                ["item_children"] = itemChildSpecs.ToDictionary(s => s.Table, _ => (object?)new List<object?>(), StringComparer.Ordinal),
                            };
                        }
                    }
                }
                if (writable && HasRtrimOwnerAlias(db, "stash_saves", key!, byName, byNameTrimmed, stashSaveAliasCache, match?.Name, validLengths))
                    writable = false;
            }
            if (writable && HasGroupOwnerConflict(db, "stash_saves", stashSaveOwners, "stash_saves", stashSaveOwners, ColumnCollation(mainTableSql.GetValueOrDefault("stash_saves"), "account")))
                writable = false;
        }
        if (hasHeaders && ownedStashes.Count > 0)
        {
            var hCols = TableXInfo(db, "main", "stash_tab_headers", schemaInfo.XColCache)
                .Where(c => c.Hidden is 0 or 2 or 3)
                .Select(c => c.Name)
                .ToList();
            string? hiddenCol = hCols.FirstOrDefault(col => Fold(col) == "hidden");
            string hColList = string.Join(",", hCols.Select(col => "c." + Ident(col)));
            var ownedIds = ownedStashes.Select(x => x.StashId).Distinct().Order().ToList();
            var headersByStash = ownedIds.ToDictionary(id => id, _ => new List<Dictionary<string, object?>>());
            foreach (var batch in Chunks(ownedIds, 500))
            {
                string ph = string.Join(",", batch.Select((_, idx) => "$p" + idx.ToString(CultureInfo.InvariantCulture)));
                var parms = batch.Select((id, idx) => ("$p" + idx.ToString(CultureInfo.InvariantCulture), (object)id)).ToArray();
                string sql = $"SELECT p.\"id\",{hColList} FROM \"main\".\"stash_tab_headers\" AS c JOIN (SELECT DISTINCT \"id\" FROM \"main\".\"stash_saves\" WHERE \"id\" IN ({ph})) AS p ON c.\"stash\" = p.\"id\" ORDER BY p.\"id\", c.\"tab\"";
                foreach (var (pid, hrow) in ReadJoinedRows(db, sql, hCols, parms))
                {
                    if (hiddenCol is not null && (!hrow.TryGetValue(hiddenCol, out object? hval) || hval is not (0L or 1L)))
                        writable = false;
                    headersByStash[pid].Add(hrow);
                }
            }
            var seenOwnerStashes = new HashSet<(string OwnerId, long StashId)>();
            foreach (var (sid, owner) in ownedStashes)
                if (seenOwnerStashes.Add((owner.Id, sid)))
                    owner.Tabs.AddRange(headersByStash[sid]);
        }
        var tradeData = accounts.ToDictionary(a => a.Id, _ => new List<object?>(), StringComparer.Ordinal);
        if (tradeStashes.Count > 0)
        {
            var tradeIds = tradeStashes.Keys.Order().ToList();
            foreach (var (childTbl, fkCol) in stashChildSpecs)
            {
                if (!tables.Contains(childTbl)) continue;
                var cCols = TableColumns(db, "main", childTbl, colCache).Select(c => c.Name).ToList();
                if (!cCols.Contains(fkCol, StringComparer.Ordinal)) continue;
                var rowsByStash = tradeIds.ToDictionary(id => id, _ => new List<Dictionary<string, object?>>());
                string colList = string.Join(",", cCols.Select(col => "c." + Ident(col)));
                foreach (var batch in Chunks(tradeIds, 500))
                {
                    string ph = string.Join(",", batch.Select((_, idx) => "$p" + idx.ToString(CultureInfo.InvariantCulture)));
                    var parms = batch.Select((id, idx) => ("$p" + idx.ToString(CultureInfo.InvariantCulture), (object)id)).ToArray();
                    string sql = $"SELECT p.\"id\",{colList} FROM \"main\".{Ident(childTbl)} AS c JOIN (SELECT DISTINCT \"id\" FROM \"main\".\"stash_saves\" WHERE \"id\" IN ({ph})) AS p ON c.{Ident(fkCol)} = p.\"id\"";
                    foreach (var (pid, crow) in ReadJoinedRows(db, sql, cCols, parms))
                        rowsByStash[pid].Add(crow);
                }
                foreach (long sid in tradeIds)
                {
                    var sorted = rowsByStash[sid].OrderBy(CanonicalBytes, ByteArrayComparer.Instance).Cast<object?>().ToList();
                    ((Dictionary<string, object?>)tradeEntries[sid]["stash_children"]!)[childTbl] = sorted;
                }
            }
            if (hasItemStashRev)
            {
                var itemColsOrdered = TableColumns(db, "main", "items", colCache).Select(c => c.Name).ToList();
                string itemColList = string.Join(",", itemColsOrdered.Select(col => "c." + Ident(col)));
                var itemsByStash = tradeIds.ToDictionary(id => id, _ => new List<Dictionary<string, object?>>());
                foreach (var batch in Chunks(tradeIds, 500))
                {
                    string ph = string.Join(",", batch.Select((_, idx) => "$p" + idx.ToString(CultureInfo.InvariantCulture)));
                    var parms = batch.Select((id, idx) => ("$p" + idx.ToString(CultureInfo.InvariantCulture), (object)id)).ToArray();
                    string sql = $"SELECT p.\"id\",{itemColList} FROM \"main\".\"items\" AS c JOIN (SELECT DISTINCT \"id\" FROM \"main\".\"stash_saves\" WHERE \"id\" IN ({ph})) AS p ON c.\"stash\" = p.\"id\" ORDER BY c.\"id\"";
                    foreach (var (pid, irow) in ReadJoinedRows(db, sql, itemColsOrdered, parms))
                        itemsByStash[pid].Add(irow);
                }
                foreach (long sid in tradeIds)
                    tradeEntries[sid]["items"] = itemsByStash[sid].OrderBy(CanonicalBytes, ByteArrayComparer.Instance).Cast<object?>().ToList();
                foreach (var (childTbl, fkCol) in itemChildSpecs)
                {
                    if (!tables.Contains(childTbl)) continue;
                    var cCols = TableColumns(db, "main", childTbl, colCache).Select(c => c.Name).ToList();
                    if (!cCols.Contains(fkCol, StringComparer.Ordinal)) continue;
                    var rowsByStash = tradeIds.ToDictionary(id => id, _ => new List<Dictionary<string, object?>>());
                    string colList = string.Join(",", cCols.Select(col => "c." + Ident(col)));
                    foreach (var batch in Chunks(tradeIds, 500))
                    {
                        string ph = string.Join(",", batch.Select((_, idx) => "$p" + idx.ToString(CultureInfo.InvariantCulture)));
                        var parms = batch.Select((id, idx) => ("$p" + idx.ToString(CultureInfo.InvariantCulture), (object)id)).ToArray();
                        string sql = $"SELECT s.\"id\",{colList} FROM (SELECT DISTINCT \"id\" FROM \"main\".\"stash_saves\" WHERE \"id\" IN ({ph})) AS s JOIN \"main\".\"items\" AS p ON p.\"stash\" = s.\"id\" CROSS JOIN \"main\".{Ident(childTbl)} AS c ON c.{Ident(fkCol)} = p.\"id\"";
                        foreach (var (pid, crow) in ReadJoinedRows(db, sql, cCols, parms))
                            rowsByStash[pid].Add(crow);
                    }
                    foreach (long sid in tradeIds)
                    {
                        var sorted = rowsByStash[sid].OrderBy(CanonicalBytes, ByteArrayComparer.Instance).Cast<object?>().ToList();
                        ((Dictionary<string, object?>)tradeEntries[sid]["item_children"]!)[childTbl] = sorted;
                    }
                }
            }
            foreach (long sid in tradeIds)
                foreach (string ownerId in tradeStashes[sid])
                    tradeData[ownerId].Add(tradeEntries[sid]);
        }

        foreach (var spec in layout.AccountLeague)
        {
            var villageOwners = new Dictionary<string, string?>(StringComparer.Ordinal);
            var villageAliasCache = new Dictionary<(string, string?), bool>();
            foreach (var row in ReadRows(db, $"SELECT * FROM \"main\".{Ident(spec.Table)}"))
            {
                if (row.GetValueOrDefault("account") is not string acctName) continue;
                if (acctName.Contains('\0')) writable = false;
                var owner = byName.GetValueOrDefault(Fold(acctName));
                villageOwners[acctName] = owner?.Id;
                if (owner is not null)
                {
                    if (!owner.Village.TryGetValue(spec.Table, out var list))
                        owner.Village[spec.Table] = list = [];
                    list.Add(row);
                }
                if (writable && HasRtrimVillageAlias(db, spec.Table, acctName, byNameTrimmed, villageAliasCache, owner?.Name))
                    writable = false;
            }
            if (writable && HasGroupOwnerConflict(db, spec.Table, villageOwners, spec.Table, villageOwners, ColumnCollation(mainTableSql.GetValueOrDefault(spec.Table), "account")))
                writable = false;
        }

        foreach (var a in accounts)
        {
            var villageObj = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (string t in a.Village.Keys.Order(StringComparer.Ordinal))
                villageObj[t] = a.Village[t].OrderBy(CanonicalBytes, ByteArrayComparer.Instance).Cast<object?>().ToList();
            var rev = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["account"] = a.RawAccountJson,
                ["characters"] = a.Characters.Select(ch => (object?)new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["items"] = ch.ItemCount,
                    ["progress"] = ch.Progress,
                    ["row"] = ch.Row,
                    ["save"] = ch.SaveRow,
                }).ToList(),
                ["stashes"] = a.Stashes.Cast<object?>().ToList(),
                ["tabs"] = a.Tabs.Cast<object?>().ToList(),
                ["trade_data"] = tradeData[a.Id],
                ["village"] = villageObj,
            };
            a.Revision = HashCanonical(rev);
        }

        return (accounts, writable);
    }

    static IEnumerable<string> DelimPrefixes(string text, HashSet<int> validLengths)
    {
        if (!text.EndsWith(')')) yield break;
        int maxLen = text.Length - 2;
        foreach (int length in validLengths)
            if (length >= 0 && length < maxLen && text[length] == ' ' && text[length + 1] == '(')
                yield return text[..length];
    }

    static string? ColumnCollation(string? tableSql, string colName)
    {
        if (string.IsNullOrEmpty(tableSql)) return null;
        var clauses = MetaClauseList(SqlTokens(tableSql));
        if (clauses is null) return null;
        string target = Fold(colName);
        foreach (var clause in clauses)
        {
            if (clause.Count == 0 || !IsMetaIdentToken(clause[0])) continue;
            string first = Fold(clause[0].Value);
            if (first is "constraint" or "primary" or "unique" or "check" or "foreign") continue;
            if (first != target) continue;
            int depth = 0;
            string coll = "binary";
            for (int idx = 1; idx < clause.Count; idx++)
            {
                var tok = clause[idx];
                if (tok == ("sym", "(")) depth++;
                else if (tok == ("sym", ")")) depth--;
                else if (depth == 0 && tok.Kind == "word" && string.Equals(Fold(tok.Value), "collate", StringComparison.Ordinal))
                {
                    if (idx + 1 < clause.Count && IsMetaIdentToken(clause[idx + 1]))
                    {
                        coll = Fold(clause[idx + 1].Value);
                        idx++;
                    }
                }
            }
            return coll is "binary" or "rtrim" or "nocase" ? coll : null;
        }
        return null;
    }

    static (string Key, int ByteLen)? CollationNormKey(string collation, string text)
    {
        if (collation == "binary") return (text, -1);
        if (collation == "rtrim") return (text.TrimEnd(' '), -1);
        if (collation == "nocase")
        {
            int nulIdx = text.IndexOf('\0');
            if (nulIdx >= 0)
                return (Fold(text[..nulIdx]), Encoding.UTF8.GetByteCount(text));
            return (Fold(text), -1);
        }
        return null;
    }

    static IEnumerable<List<long>> Chunks(List<long> seq, int size = 500)
    {
        for (int i = 0; i < seq.Count; i += size)
            yield return seq.GetRange(i, Math.Min(size, seq.Count - i));
    }

    static List<(long ParentId, Dictionary<string, object?> Row)> ReadJoinedRows(
        SqliteConnection db,
        string sql,
        List<string> cols,
        params (string Name, object Value)[] parameters)
    {
        var list = new List<(long, Dictionary<string, object?>)>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long parentId = r.GetInt64(0);
            var row = new Dictionary<string, object?>(cols.Count, StringComparer.Ordinal);
            for (int i = 0; i < cols.Count; i++)
                row[cols[i]] = r.IsDBNull(i + 1) ? null : r.GetValue(i + 1);
            list.Add((parentId, row));
        }
        return list;
    }

    static (LoadedAccount? Owner, bool IsLiteral) ResolveStashOwner(string key, Dictionary<string, LoadedAccount> byName, HashSet<int>? validLengths = null)
    {
        if (IsReservedServerStashKey(key)) return (null, false);
        validLengths ??= byName.Keys.Select(k => k.Length).ToHashSet();
        var matches = new Dictionary<string, (LoadedAccount Account, bool IsLiteral)>(StringComparer.Ordinal);
        if (validLengths.Contains(key.Length) && byName.TryGetValue(Fold(key), out var litExact)) matches[litExact.Id] = (litExact, true);
        foreach (string c in DelimPrefixes(key, validLengths))
            if (byName.TryGetValue(Fold(c), out var litPref)) matches[litPref.Id] = (litPref, true);
        var (prefix, plain) = SplitStashPrefix(key);
        if (prefix.Length > 0)
        {
            if (validLengths.Contains(plain.Length) && byName.TryGetValue(Fold(plain), out var pExact)) matches[pExact.Id] = (pExact, false);
            foreach (string c in DelimPrefixes(plain, validLengths))
                if (byName.TryGetValue(Fold(c), out var pPref)) matches[pPref.Id] = (pPref, false);
        }
        Require(matches.Count <= 1, "A stash key has ambiguous account ownership.");
        return matches.Count == 1 ? matches.Values.First() : (null, false);
    }

    sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y.AsSpan());
    }

    static void WriteAscii(MemoryStream ms, string s) => ms.Write(Encoding.ASCII.GetBytes(s));

    static void WriteCanonicalString(MemoryStream ms, byte tag, byte[] utf8)
    {
        ms.WriteByte(tag);
        WriteAscii(ms, utf8.Length.ToString(CultureInfo.InvariantCulture));
        ms.WriteByte((byte)':');
        ms.Write(utf8);
    }

    static void WriteCanonical(MemoryStream ms, object? value)
    {
        switch (value)
        {
            case null or DBNull:
                ms.WriteByte((byte)'N');
                break;
            case bool b:
                WriteAscii(ms, b ? "I1;" : "I0;");
                break;
            case long l:
                ms.WriteByte((byte)'I');
                WriteAscii(ms, l.ToString(CultureInfo.InvariantCulture));
                ms.WriteByte((byte)';');
                break;
            case int i:
                ms.WriteByte((byte)'I');
                WriteAscii(ms, i.ToString(CultureInfo.InvariantCulture));
                ms.WriteByte((byte)';');
                break;
            case double d:
                ms.WriteByte((byte)'F');
                if (double.IsNaN(d))
                {
                    WriteAscii(ms, "7ff8000000000000");
                }
                else
                {
                    Span<byte> buf = stackalloc byte[8];
                    BinaryPrimitives.WriteDoubleBigEndian(buf, d);
                    WriteAscii(ms, Convert.ToHexStringLower(buf));
                }
                ms.WriteByte((byte)';');
                break;
            case byte[] bytes:
                WriteCanonicalString(ms, (byte)'B', bytes);
                break;
            case string s:
                WriteCanonicalString(ms, (byte)'S', Encoding.UTF8.GetBytes(s));
                break;
            case JsonValue jv:
                if (jv.TryGetValue(out string? js)) WriteCanonical(ms, js);
                else if (jv.TryGetValue(out bool jb)) WriteCanonical(ms, jb);
                else if (jv.TryGetValue(out long jl)) WriteCanonical(ms, jl);
                else if (jv.TryGetValue(out double jd)) WriteCanonical(ms, jd);
                else WriteCanonical(ms, jv.ToJsonString());
                break;
            case JsonArray ja:
                ms.WriteByte((byte)'L');
                WriteAscii(ms, ja.Count.ToString(CultureInfo.InvariantCulture));
                ms.WriteByte((byte)':');
                foreach (var item in ja) WriteCanonical(ms, item);
                break;
            case IList<object?> list:
                ms.WriteByte((byte)'L');
                WriteAscii(ms, list.Count.ToString(CultureInfo.InvariantCulture));
                ms.WriteByte((byte)':');
                foreach (var item in list) WriteCanonical(ms, item);
                break;
            case JsonObject jo:
                var jItems = jo.Select(kv => (Key: Encoding.UTF8.GetBytes(kv.Key), kv.Value))
                    .OrderBy(p => p.Key, ByteArrayComparer.Instance)
                    .ToList();
                ms.WriteByte((byte)'D');
                WriteAscii(ms, jItems.Count.ToString(CultureInfo.InvariantCulture));
                ms.WriteByte((byte)':');
                foreach (var (kb, v) in jItems)
                {
                    WriteCanonicalString(ms, (byte)'S', kb);
                    WriteCanonical(ms, v);
                }
                break;
            case Dictionary<string, object?> dict:
                var dItems = dict.Select(kv => (Key: Encoding.UTF8.GetBytes(kv.Key), kv.Value))
                    .OrderBy(p => p.Key, ByteArrayComparer.Instance)
                    .ToList();
                ms.WriteByte((byte)'D');
                WriteAscii(ms, dItems.Count.ToString(CultureInfo.InvariantCulture));
                ms.WriteByte((byte)':');
                foreach (var (kb, v) in dItems)
                {
                    WriteCanonicalString(ms, (byte)'S', kb);
                    WriteCanonical(ms, v);
                }
                break;
            default:
                WriteCanonicalString(ms, (byte)'S', Encoding.UTF8.GetBytes(value.ToString() ?? ""));
                break;
        }
    }

    static byte[] CanonicalBytes(object? value)
    {
        using var ms = new MemoryStream();
        WriteCanonical(ms, value);
        return ms.ToArray();
    }

    static string HashCanonical(object? value) =>
        Convert.ToHexStringLower(SHA256.HashData(CanonicalBytes(value)));

    static Dictionary<string, List<string>> BuildTrimmedAccountMap(List<LoadedAccount> accounts)
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var a in accounts)
        {
            string key = Fold(a.Name.TrimEnd(' '));
            if (!map.TryGetValue(key, out var list))
                map[key] = list = [];
            list.Add(a.Name);
        }
        return map;
    }

    static bool CollationMatches(SqliteConnection db, string table, string probeKey, string existingKey) =>
        Scalar(db,
            $"SELECT 1 FROM \"main\".{Ident(table)} WHERE account=$p AND account COLLATE BINARY=$e LIMIT 1",
            ("$p", probeKey), ("$e", existingKey)) is not null;

    static bool HasRtrimOwnerAlias(
        SqliteConnection db,
        string table,
        string key,
        Dictionary<string, LoadedAccount> byName,
        Dictionary<string, List<string>> byNameTrimmed,
        Dictionary<(string, string?), bool> probeCache,
        string? excludeName = null,
        HashSet<int>? validLengths = null)
    {
        var cacheKey = (key, excludeName);
        if (probeCache.TryGetValue(cacheKey, out bool cached)) return cached;
        validLengths ??= byName.Keys.Select(k => k.Length).ToHashSet();
        string? excludeFold = excludeName is not null ? Fold(excludeName) : null;
        string keyTrimmed = key.TrimEnd(' ');
        string keyTrimmedFold = Fold(keyTrimmed);
        var (prefix, plain) = SplitStashPrefix(key);
        string trimmedPlain = plain.TrimEnd(' ');
        var probeKeys = new HashSet<string>(StringComparer.Ordinal);
        void AddProbe(string candidateKey)
        {
            if (candidateKey != key && string.Equals(Fold(candidateKey.TrimEnd(' ')), keyTrimmedFold, StringComparison.Ordinal))
                probeKeys.Add(candidateKey);
        }
        if (byNameTrimmed.TryGetValue(keyTrimmedFold, out var litNames))
            foreach (string acctName in litNames)
                if (excludeFold is null || !string.Equals(Fold(acctName), excludeFold, StringComparison.Ordinal))
                    AddProbe(acctName);
        if (keyTrimmed != key)
        {
            foreach (string b in DelimPrefixes(keyTrimmed, validLengths))
            {
                string bf = Fold(b);
                if (byName.TryGetValue(bf, out var comp) && (excludeFold is null || bf != excludeFold))
                    AddProbe(comp.Name + keyTrimmed[b.Length..]);
            }
        }
        if (prefix.Length > 0)
        {
            string canonPrefix = Fold(prefix);
            string tpFold = Fold(trimmedPlain);
            if (byNameTrimmed.TryGetValue(tpFold, out var prefNames))
                foreach (string acctName in prefNames)
                    if (excludeFold is null || !string.Equals(Fold(acctName), excludeFold, StringComparison.Ordinal))
                        AddProbe(canonPrefix + acctName);
            if (trimmedPlain != plain)
            {
                foreach (string b in DelimPrefixes(trimmedPlain, validLengths))
                {
                    string bf = Fold(b);
                    if (byName.TryGetValue(bf, out var comp) && (excludeFold is null || bf != excludeFold))
                        AddProbe(canonPrefix + comp.Name + trimmedPlain[b.Length..]);
                }
            }
        }
        bool result = probeKeys.Any(pk => CollationMatches(db, table, pk, key));
        probeCache[cacheKey] = result;
        return result;
    }

    static bool HasRtrimVillageAlias(
        SqliteConnection db,
        string table,
        string acctName,
        Dictionary<string, List<string>> byNameTrimmed,
        Dictionary<(string, string?), bool> probeCache,
        string? excludeName = null)
    {
        var cacheKey = (acctName, excludeName);
        if (probeCache.TryGetValue(cacheKey, out bool cached)) return cached;
        string trimmed = acctName.TrimEnd(' ');
        string keyTf = Fold(trimmed);
        string? excludeFold = excludeName is not null ? Fold(excludeName) : null;
        var probeKeys = new HashSet<string>(StringComparer.Ordinal);
        if (byNameTrimmed.TryGetValue(keyTf, out var knownNames))
        {
            foreach (string knownName in knownNames)
            {
                if (excludeFold is not null && string.Equals(Fold(knownName), excludeFold, StringComparison.Ordinal))
                    continue;
                if (knownName != acctName && Fold(knownName.TrimEnd(' ')) == keyTf)
                    probeKeys.Add(knownName);
            }
        }
        bool result = probeKeys.Any(pk => CollationMatches(db, table, pk, acctName));
        probeCache[cacheKey] = result;
        return result;
    }

    static bool HasGroupOwnerConflict(
        SqliteConnection db,
        string tableA,
        Dictionary<string, string?> ownersA,
        string tableB,
        Dictionary<string, string?> ownersB,
        string? collationA = null)
    {
        if (collationA is not null)
        {
            var normA = new Dictionary<(string Key, int ByteLen), string?>();
            foreach (var (k, o) in ownersA)
            {
                var nk = CollationNormKey(collationA, k)!.Value;
                if (normA.TryGetValue(nk, out string? existing) && !string.Equals(existing, o, StringComparison.Ordinal))
                    return true;
                normA[nk] = o;
            }
            if (string.Equals(tableA, tableB, StringComparison.Ordinal) && ReferenceEquals(ownersA, ownersB))
                return false;
            foreach (var (k, o) in ownersB)
            {
                var nk = CollationNormKey(collationA, k)!.Value;
                if (normA.TryGetValue(nk, out string? existing) && !string.Equals(existing, o, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }
        var bucketsA = new Dictionary<string, List<(string Key, string? Owner)>>(StringComparer.Ordinal);
        foreach (var (k, o) in ownersA)
        {
            string g = Fold(k.TrimEnd(' '));
            if (!bucketsA.TryGetValue(g, out var list))
                bucketsA[g] = list = [];
            list.Add((k, o));
        }
        if (string.Equals(tableA, tableB, StringComparison.Ordinal) && ReferenceEquals(ownersA, ownersB))
        {
            foreach (var entries in bucketsA.Values)
            {
                if (entries.Count < 2) continue;
                if (entries.Select(e => e.Owner).Distinct(StringComparer.Ordinal).Count() < 2) continue;
                for (int i = 0; i < entries.Count; i++)
                    for (int j = i + 1; j < entries.Count; j++)
                        if (!string.Equals(entries[i].Owner, entries[j].Owner, StringComparison.Ordinal)
                            && CollationMatches(db, tableA, entries[i].Key, entries[j].Key))
                            return true;
            }
            return false;
        }
        var bucketsB = new Dictionary<string, List<(string Key, string? Owner)>>(StringComparer.Ordinal);
        foreach (var (k, o) in ownersB)
        {
            string g = Fold(k.TrimEnd(' '));
            if (!bucketsB.TryGetValue(g, out var list))
                bucketsB[g] = list = [];
            list.Add((k, o));
        }
        foreach (var (g, entriesA) in bucketsA)
        {
            if (!bucketsB.TryGetValue(g, out var entriesB)) continue;
            foreach (var (k1, o1) in entriesA)
                foreach (var (k2, o2) in entriesB)
                    if (!string.Equals(o1, o2, StringComparison.Ordinal) && (o1 is not null || o2 is not null)
                        && CollationMatches(db, tableB, k1, k2))
                        return true;
        }
        return false;
    }

    static Dictionary<string, (string? Name, string? LeagueName)> LoadAscendancies(string root)
    {
        string jsonPath = AssertPhysical(Path.Combine(root, "data", "tables", "Ascendancy.json"));
        if (!File.Exists(jsonPath))
            return LoadClientAscendancies(root);

        Require(new FileInfo(jsonPath).Length <= 16 * 1024 * 1024, "Ascendancy table is too large.");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var map = new Dictionary<string, (string? Name, string? LeagueName)>(StringComparer.Ordinal);
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object) continue;
                if (!elem.TryGetProperty("Id", out var idProp) || idProp.ValueKind != JsonValueKind.String) continue;
                string id = idProp.GetString()!;
                string? name = elem.TryGetProperty("Name", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() : null;
                string? leagueName = elem.TryGetProperty("LeagueName", out var lp) && lp.ValueKind == JsonValueKind.String ? lp.GetString() : null;
                map[id] = (name, leagueName);
            }
            return map;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    static Dictionary<string, (string? Name, string? LeagueName)> LoadClientAscendancies(string root)
    {
        string clientDb = AssertPhysical(Path.Combine(root, "data", "client.db"));
        if (!File.Exists(clientDb)) return [];
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = SqliteSaveBackup.FileUri(clientDb, write: false),
                Pooling = false,
                DefaultTimeout = 2,
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Id, Name, LeagueName FROM Ascendancy";
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, (string? Name, string? LeagueName)>(StringComparer.Ordinal);
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                string id = r.GetString(0);
                string? name = r.IsDBNull(1) ? null : r.GetString(1);
                string? leagueName = r.IsDBNull(2) ? null : r.GetString(2);
                map[id] = (name, leagueName);
            }
            return map;
        }
        catch (SqliteException) { return []; }
        catch (IOException) { return []; }
    }

    static AccountInventory BuildCatalog(List<LoadedAccount> accounts, bool writable, string root, bool canRegister)
    {
        var lookup = LoadAscendancies(root);
        var result = new List<PlayerAccount>(accounts.Count);
        foreach (var a in accounts)
        {
            var chars = new List<PlayerCharacter>(a.Characters.Count);
            foreach (var ch in a.Characters)
            {
                var data = ch.Data;
                string baseClass = "Unknown";
                if (data["Class"] is JsonValue cv)
                {
                    if (cv.TryGetValue<int>(out int idx) && idx >= 0 && idx < Classes.Length) baseClass = Classes[idx];
                    else if (cv.TryGetValue<long>(out long lidx) && lidx >= 0 && lidx < Classes.Length) baseClass = Classes[(int)lidx];
                    else baseClass = cv.ToString();
                }

                string asc = "";
                if (ch.Progress["MainAscendancy"] is JsonObject mainAsc
                    && mainAsc["Selection"] is JsonObject sel
                    && sel["Id"] is JsonValue idVal && idVal.TryGetValue<string>(out string? ascId) && ascId is not null)
                {
                    string? family = sel["Family"] is JsonValue fv && fv.TryGetValue<string>(out string? f) ? f : null;
                    if (lookup.TryGetValue(ascId, out var entry))
                    {
                        string? display = family == "Phrecia" ? entry.LeagueName : entry.Name;
                        asc = !string.IsNullOrEmpty(display) ? display : ascId;
                    }
                    else asc = ascId;
                }

                int level = 1;
                if (data["Level"] is JsonValue lv && lv.TryGetValue<int>(out int parsedLevel)) level = parsedLevel;
                else if (data["Level"] is JsonValue lv2 && lv2.TryGetValue<long>(out long parsedLong)) level = (int)parsedLong;

                string league = data["League"] is JsonValue lg && lg.TryGetValue<string>(out string? lgStr) ? lgStr ?? "" : "";
                string lastPlayed = data["LastPlayedUtc"] is JsonValue lp && lp.TryGetValue<string>(out string? lpStr) ? lpStr ?? "" : "";
                bool hasProgress = ch.SaveRow is not null || ch.RawSaveJson is not null;

                chars.Add(new PlayerCharacter(ch.Id, ch.Name, level, baseClass, asc, league, lastPlayed, hasProgress));
            }

            string createdUtc = a.Data["CreatedUtc"] is JsonValue cu && cu.TryGetValue<string>(out string? cuStr) ? cuStr ?? "" : "";
            int stashTabs = a.Tabs.Count(t => !IsTabHidden(t));

            result.Add(new PlayerAccount(a.Id, a.Name, createdUtc, a.Revision, [.. chars], stashTabs));
        }

        string notice = writable
            ? ""
            : "This storage layout can be browsed, but account changes are disabled because its schema or import state is unfamiliar.";
        return new AccountInventory(Exists: true, Writable: writable, Notice: notice, Accounts: [.. result], CanRegister: canRegister);
    }

    static bool IsTabHidden(Dictionary<string, object?> tab)
    {
        foreach (var (key, value) in tab)
            if (Fold(key) == "hidden")
                return value is 1L;
        return false;
    }

    static (string PasswordSalt, string PasswordHash, string ClientDigestHash) ComputeCredentials(string? password)
    {
        Require(password is not null, "Password must contain 4-1024 characters.");
        // Reject unpaired UTF-16 surrogates, matching Python's utf-8 + utf-16le check.
        try { _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(password!); }
        catch (EncoderFallbackException) { throw new AccountStoreException("Password contains unsupported Unicode text."); }
        Require(password!.Length is >= 4 and <= 1024, "Password must contain 4-1024 characters.");

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        static string Verifier(string text, byte[] saltBytes) =>
            Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(text), saltBytes, 50_000, HashAlgorithmName.SHA256, 32));

        string clientDigestHex = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(password)));
        return (Convert.ToBase64String(salt), Verifier(password, salt), Verifier(clientDigestHex, salt));
    }

    static void CheckCredentialsContract(string root)
    {
        // A release install has no src/ folder and ships LocalExile's verified PBKDF2-SHA256 + ClientDigestHash format.
        if (LocalExileReleases.IsInstall(root)) return;
        string path = AssertPhysical(Path.Combine(root, "src", "GameServer.Core", "Accounts", "AccountService.cs"));
        Require(File.Exists(path) && new FileInfo(path).Length < 128 * 1024, "Cannot verify this checkout's password format.");
        string text = File.ReadAllText(path, Encoding.UTF8);
        Require(Regex.IsMatch(text, @"Pbkdf2\(pw,\s*Convert\.FromBase64String\(salt\),\s*50_000,\s*HashAlgorithmName\.SHA256,\s*32\)")
            && text.Contains("SHA256.HashData(Encoding.Unicode.GetBytes(password))", StringComparison.Ordinal)
            && text.Contains("Hash(Convert.ToHexString(digest), salt)", StringComparison.Ordinal),
            "This checkout's password format is unfamiliar. No credentials were changed.");
    }

    static string Encode(JsonObject obj) => obj.ToJsonString(CompactAsciiJson);

    static void ApplyChange(SqliteConnection db, List<LoadedAccount> accounts, AccountDataRequest request, string root, SchemaInfo? schemaInfo = null)
    {
        string action = request.Action ?? "";
        Require(action is "Rename" or "Password" or "Duplicate" or "Delete", "Unknown account action.");
        var account = accounts.FirstOrDefault(a => string.Equals(a.Id, request.AccountId, StringComparison.Ordinal));
        Require(account is not null, "The selected account no longer exists. Refresh the account list.");
        Require(string.Equals(request.ExpectedRevision, account!.Revision, StringComparison.Ordinal),
            "This account changed after you selected it. Refresh and review it again.");

        string oldName = account.Name;
        string now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        string? newName = null;
        (string Salt, string Hash, string ClientDigest)? hashes = null;

        bool isSplitDb = schemaInfo?.IsSplit ?? IsSplit(db);
        bool isRelDb = schemaInfo?.IsRelational ?? IsRelational(db);
        string authSchema = isSplitDb ? "auth" : "main";
        if (action == "Delete")
            Require(oldName.Length > 0, "Empty account names cannot be deleted. Rename the account first.");
        if (action is "Rename" or "Duplicate")
        {
            newName = RequireTargetName(request.Name);
            Require(!IsReservedServerStashKey(newName), "This account name is reserved for shared server storage.");
            string excludeId = action == "Rename" ? account.Id : "";
            Require(!accounts.Any(other => string.Equals(Fold(other.Name), Fold(newName), StringComparison.Ordinal) && !string.Equals(other.Id, excludeId, StringComparison.Ordinal)),
                "The new account name is already in use.");
            Require(Scalar(db, $"SELECT 1 FROM {Ident(authSchema)}.\"accounts\" WHERE (name=$n OR name=$n COLLATE NOCASE) AND id<>$id", ("$n", newName), ("$id", excludeId)) is null,
                "The new account name is already in use.");
        }
        if (action is "Password" or "Duplicate")
        {
            CheckCredentialsContract(root);
            hashes = ComputeCredentials(request.Password);
        }

        if (action == "Password")
        {
            var updated = (JsonObject)account.Data.DeepClone();
            updated["PasswordSalt"] = hashes!.Value.Salt;
            updated["PasswordHash"] = hashes.Value.Hash;
            updated["ClientDigestHash"] = hashes.Value.ClientDigest;
            Require(ExecuteCount(db, $"UPDATE OR ABORT {Ident(authSchema)}.\"accounts\" SET account=$a WHERE id=$id", ("$a", Encode(updated)), ("$id", account.Id)) == 1,
                "The selected account no longer exists. Refresh the account list.");
            return;
        }

        if (isRelDb)
        {
            ChangeRelational(db, account, action, request, oldName, now, newName, hashes, schemaInfo);
            return;
        }

        if (action == "Delete")
        {
            Require(string.Equals(request.Name, oldName, StringComparison.Ordinal), "Enter the exact account name to confirm deletion.");
            int archivedExpected = account.Characters.Count(ch => ch.RawSaveJson is not null);
            long archivedBefore = archivedExpected > 0
                ? Convert.ToInt64(Scalar(db, "SELECT count(*) FROM \"main\".\"deleted_characters\""), CultureInfo.InvariantCulture)
                : 0L;
            foreach (var ch in account.Characters)
            {
                if (ch.RawSaveJson is not null)
                {
                    int archived = ExecuteCount(db, "INSERT OR IGNORE INTO \"main\".\"deleted_characters\" VALUES($n,$t,$s)",
                        ("$n", ch.Name), ("$t", now), ("$s", ch.RawSaveJson));
                    Require(archived == 1, "Could not archive character progress before deletion.");
                }
                Execute(db, "DELETE FROM \"main\".\"characters\" WHERE name=$n", ("$n", ch.Name));
            }
            if (archivedExpected > 0)
            {
                long archivedAfter = Convert.ToInt64(Scalar(db, "SELECT count(*) FROM \"main\".\"deleted_characters\""), CultureInfo.InvariantCulture);
                Require(archivedAfter == archivedBefore + archivedExpected, "Could not archive character progress before deletion.");
            }
            Execute(db, "DELETE FROM \"main\".\"account_characters\" WHERE account_id=$id", ("$id", account.Id));
            bool hasFriends = schemaInfo is not null
                ? schemaInfo.Tables["main"].Contains("account_friends")
                : Scalar(db, "SELECT 1 FROM main.sqlite_master WHERE type='table' AND name='account_friends'") is not null;
            if (hasFriends)
                Execute(db, "DELETE FROM \"main\".\"account_friends\" WHERE owner=$id OR friend=$id", ("$id", account.Id));
            var stashKeys = account.Stashes.Concat(account.Tabs).Select(r => r["account"]?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
            foreach (string key in stashKeys)
            {
                Execute(db, "DELETE FROM \"main\".\"stashes\" WHERE account=$k", ("$k", key));
                Execute(db, "DELETE FROM \"main\".\"stash_tabs\" WHERE account=$k", ("$k", key));
            }
            int deleted = ExecuteCount(db, $"DELETE FROM {Ident(authSchema)}.\"accounts\" WHERE id=$id", ("$id", account.Id));
            Require(deleted == 1, "The selected account no longer exists. Refresh the account list.");
            return;
        }

        bool cloning = action == "Duplicate";
        bool includeCharacters = cloning && request.IncludeCharacters;
        bool includeStash = !cloning || request.IncludeStash;
        var mapping = request.CharacterNames ?? [];
        if (includeCharacters)
        {
            Require(mapping.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(account.Characters.Select(c => c.Id)),
                "Review the new name of every copied character.");
            var names = account.Characters.Select(ch => RequireTargetName(mapping[ch.Id], 23)).ToList();
            Require(names.Select(Fold).Distinct(StringComparer.Ordinal).Count() == names.Count, "Copied characters need unique names.");
            Require(!HasOccupiedCharName(db, names, relational: false),
                "A copied character name is already in use, including retained progress. Review the names again.");
        }
        var ownKeys = account.Stashes.Concat(account.Tabs).Select(r => r["account"]?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        Require(!HasDestinationStash(db, "stashes", newName!, cloning, ownKeys)
            && !HasDestinationStash(db, "stash_tabs", newName!, cloning, ownKeys),
            "The new account name has retained stash data. Choose another name.");
        if (includeStash)
        {
            CheckRewrittenLegacyStashTargets(db, account.Stashes, account.Tabs, oldName, newName!, account.StashModes);
            foreach (string key in ownKeys)
            {
                string dest = StashTargetResolved(key, oldName, newName!, account.StashModes.GetValueOrDefault(key, false));
                foreach (var row in ReadRows(db,
                    "SELECT account FROM stashes WHERE (account=$d OR account=$d COLLATE NOCASE) " +
                    "UNION ALL SELECT account FROM stash_tabs WHERE (account=$d OR account=$d COLLATE NOCASE)", ("$d", dest)))
                {
                    if (row["account"] is string matchKey && (cloning || !ownKeys.Contains(matchKey)))
                        throw new AccountStoreException("The new account name has retained stash data. Choose another name.");
                }
            }
        }

        if (cloning)
        {
            string newId = Guid.NewGuid().ToString("D");
            var newAcct = (JsonObject)account.Data.DeepClone();
            newAcct["Id"] = newId;
            newAcct["Name"] = newName;
            newAcct["CreatedUtc"] = now;
            newAcct["PasswordSalt"] = hashes!.Value.Salt;
            newAcct["PasswordHash"] = hashes.Value.Hash;
            newAcct["ClientDigestHash"] = hashes.Value.ClientDigest;
            InsertOne(db, "INSERT OR ABORT INTO accounts VALUES($id,$n,$a)", ("$id", newId), ("$n", newName!), ("$a", Encode(newAcct)));
            if (includeCharacters)
            {
                foreach (var ch in account.Characters)
                {
                    string charId = Guid.NewGuid().ToString("D");
                    string charName = mapping[ch.Id];
                    var newChar = (JsonObject)ch.Data.DeepClone();
                    newChar["Id"] = charId;
                    newChar["AccountId"] = newId;
                    newChar["Name"] = charName;
                    InsertOne(db, "INSERT OR ABORT INTO account_characters VALUES($id,$aid,$n,$c,$d)",
                        ("$id", charId), ("$aid", newId), ("$n", charName), ("$c", ch.CreatedUtc), ("$d", Encode(newChar)));
                    if (ch.RawSaveJson is not null)
                    {
                        var prog = (JsonObject)ch.Progress.DeepClone();
                        if (prog.ContainsKey("VitalsOwner")) prog["VitalsOwner"] = null;
                        InsertOne(db, "INSERT OR ABORT INTO characters VALUES($n,$s)", ("$n", charName), ("$s", Encode(prog)));
                    }
                }
            }
        }
        else
        {
            var renamed = (JsonObject)account.Data.DeepClone();
            renamed["Name"] = newName;
            Require(ExecuteCount(db, $"UPDATE OR ABORT {Ident(authSchema)}.\"accounts\" SET name=$n,account=$a WHERE id=$id",
                ("$n", newName!), ("$a", Encode(renamed)), ("$id", account.Id)) == 1,
                "Could not rename account without conflict.");
        }

        if (includeStash)
        {
            foreach (var row in account.Stashes)
            {
                string oldKey = row["account"]?.ToString() ?? "";
                string dest = StashTargetResolved(oldKey, oldName, newName!, account.StashModes.GetValueOrDefault(oldKey, false));
                if (cloning) InsertOne(db, "INSERT OR ABORT INTO stashes VALUES($a,$s)", ("$a", dest), ("$s", row["save"] ?? DBNull.Value));
                else Require(ExecuteCount(db, "UPDATE OR ABORT stashes SET account=$d WHERE account=$o", ("$d", dest), ("$o", oldKey)) == 1,
                    "Could not rename stash without conflict.");
            }
            foreach (var row in account.Tabs)
            {
                string oldKey = row["account"]?.ToString() ?? "";
                string dest = StashTargetResolved(oldKey, oldName, newName!, account.StashModes.GetValueOrDefault(oldKey, false));
                if (cloning) InsertOne(db, "INSERT OR ABORT INTO stash_tabs VALUES($a,$t,$i)", ("$a", dest), ("$t", row["tab"] ?? DBNull.Value), ("$i", row["items"] ?? DBNull.Value));
                else Require(ExecuteCount(db, "UPDATE OR ABORT stash_tabs SET account=$d WHERE account=$o AND tab=$t", ("$d", dest), ("$o", oldKey), ("$t", row["tab"] ?? DBNull.Value)) == 1,
                    "Could not rename stash tab without conflict.");
            }
        }
    }

    static bool StashOf(string key, string name)
    {
        var (_, plain) = SplitStashPrefix(key);
        string foldedPlain = Fold(plain);
        string foldedName = Fold(name);
        return foldedPlain == foldedName || (foldedPlain.StartsWith(foldedName + " (", StringComparison.Ordinal) && plain.EndsWith(')'));
    }

    static bool HasOccupiedCharName(SqliteConnection db, IReadOnlyCollection<string> proposedNames, bool relational)
    {
        var targets = proposedNames.Select(n => Fold(n.TrimEnd(' '))).ToHashSet(StringComparer.Ordinal);
        if (targets.Count == 0) return false;
        string sql = relational
            ? "SELECT name FROM account_characters UNION ALL SELECT name FROM character_saves WHERE deleted_utc IS NULL"
            : "SELECT name FROM account_characters UNION ALL SELECT name FROM characters";
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (r.IsDBNull(0)) continue;
            string s = r.GetValue(0) is string text ? text : r.GetValue(0).ToString() ?? "";
            if (targets.Contains(Fold(s.TrimEnd(' '))))
                return true;
        }
        return false;
    }

    static void CheckRewrittenLegacyStashTargets(
        SqliteConnection db,
        List<Dictionary<string, object?>> stashes,
        List<Dictionary<string, object?>> tabs,
        string oldName,
        string newName,
        Dictionary<string, bool>? stashModes = null)
    {
        var headerFolded = new HashSet<string>(StringComparer.Ordinal);
        var headerTrimmed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in stashes)
        {
            string src = row["account"]?.ToString() ?? "";
            string dest = StashTargetResolved(src, oldName, newName, stashModes?.GetValueOrDefault(src, false) ?? false);
            string df = Fold(dest);
            string dtf = Fold(dest.TrimEnd(' '));
            Require(headerFolded.Add(df) && headerTrimmed.TryAdd(dtf, src),
                "Multiple source stash entries would map to the same destination name.");
        }
        var tabFolded = new HashSet<(string Key, long Tab)>();
        var tabTrimmed = new HashSet<(string Key, long Tab)>();
        var tabKeysByTrimmed = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var row in tabs)
        {
            string src = row["account"]?.ToString() ?? "";
            long tab = (long)row["tab"]!;
            string dest = StashTargetResolved(src, oldName, newName, stashModes?.GetValueOrDefault(src, false) ?? false);
            string df = Fold(dest);
            string dtf = Fold(dest.TrimEnd(' '));
            Require(tabFolded.Add((df, tab)) && tabTrimmed.Add((dtf, tab)),
                "Multiple source stash entries would map to the same destination name.");
            if (!tabKeysByTrimmed.TryGetValue(dtf, out var srcSet))
                tabKeysByTrimmed[dtf] = srcSet = new HashSet<string>(StringComparer.Ordinal);
            srcSet.Add(src);
        }
        foreach (var (dtf, tSrcKeys) in tabKeysByTrimmed)
        {
            if (headerTrimmed.TryGetValue(dtf, out string? hSrc))
            {
                foreach (string tSrc in tSrcKeys)
                {
                    if (string.Equals(tSrc, hSrc, StringComparison.Ordinal)) continue;
                    bool tHasH = Scalar(db, "SELECT 1 FROM stash_tabs WHERE account=$h AND account COLLATE BINARY=$t LIMIT 1", ("$h", hSrc), ("$t", tSrc)) is not null;
                    Require(tHasH, "Multiple source stash entries would map to the same destination name.");
                }
            }
            else if (tSrcKeys.Count > 1)
            {
                var ordered = tSrcKeys.Order(StringComparer.Ordinal).ToList();
                string first = ordered[0];
                for (int i = 1; i < ordered.Count; i++)
                    Require(Scalar(db, "SELECT 1 FROM stash_tabs WHERE account=$a AND account COLLATE BINARY=$b LIMIT 1", ("$a", first), ("$b", ordered[i])) is not null,
                        "Multiple source stash entries would map to the same destination name.");
            }
        }
    }

    static void CheckRewrittenStashKeysUnique(IEnumerable<string> keys, string oldName, string newName, Dictionary<string, bool>? stashModes = null)
    {
        var seenFolded = new HashSet<string>(StringComparer.Ordinal);
        var seenTrimmed = new HashSet<string>(StringComparer.Ordinal);
        foreach (string key in keys)
        {
            string dest = StashTargetResolved(key, oldName, newName, stashModes?.GetValueOrDefault(key, false) ?? false);
            string df = Fold(dest);
            string dtf = Fold(dest.TrimEnd(' '));
            Require(seenFolded.Add(df) && seenTrimmed.Add(dtf),
                "Multiple source stash entries would map to the same destination name.");
        }
    }

    static bool HasDestinationStash(SqliteConnection db, string table, string destName, bool cloning, HashSet<string> ownKeys)
    {
        string guildDest = "guild:" + destName;
        string tradeDest = "trade:" + destName;
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"SELECT account FROM {Ident(table)} WHERE (account=$d OR account=$d COLLATE NOCASE OR account=$g OR account=$g COLLATE NOCASE OR account=$t OR account=$t COLLATE NOCASE)";
            cmd.Parameters.AddWithValue("$d", destName);
            cmd.Parameters.AddWithValue("$g", guildDest);
            cmd.Parameters.AddWithValue("$t", tradeDest);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0) || r.GetValue(0) is not string key) continue;
                if (cloning || !ownKeys.Contains(key)) return true;
            }
        }
        var distinctKeys = new List<string>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"SELECT DISTINCT account COLLATE BINARY FROM {Ident(table)}";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (!r.IsDBNull(0) && r.GetValue(0) is string key) distinctKeys.Add(key);
        }
        foreach (string key in distinctKeys)
        {
            if (!cloning && ownKeys.Contains(key)) continue;
            if (StashOf(key, destName)) return true;
            string trimmed = key.TrimEnd(' ');
            if (trimmed != key && StashOf(trimmed, destName))
            {
                var (prefix, plain) = SplitStashPrefix(trimmed);
                string probe = prefix.Length > 0
                    ? Fold(prefix) + destName + plain[destName.Length..]
                    : destName + plain[destName.Length..];
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"SELECT account FROM {Ident(table)} WHERE account=$t";
                cmd.Parameters.AddWithValue("$t", probe);
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.IsDBNull(0) || r.GetValue(0) is not string matchKey) continue;
                    if (cloning || !ownKeys.Contains(matchKey)) return true;
                }
            }
        }
        return false;
    }

    internal static void ChangeRelational(
        SqliteConnection db,
        LoadedAccount account,
        string action,
        AccountDataRequest request,
        string oldName,
        string now,
        string? newName,
        (string Salt, string Hash, string ClientDigest)? hashes,
        SchemaInfo? schemaInfo = null)
    {
        bool isSplit = schemaInfo?.IsSplit ?? IsSplit(db);
        var tables = schemaInfo?.Tables["main"] ?? TableNames(db, "main");
        var colCache = schemaInfo?.ColCache ?? new Dictionary<(string Schema, string Table), List<ColumnInfo>>();
        var layout = schemaInfo?.RelLayout ?? DiscoverRelationalTables(db, tables, isSplit, colCache);

        if (action == "Delete")
        {
            Require(string.Equals(request.Name, oldName, StringComparison.Ordinal), "Enter the exact account name to confirm deletion.");
            var archivedIds = account.Characters.Where(ch => ch.SaveId is not null).Select(ch => ch.SaveId!.Value).ToList();
            long archivedBefore = archivedIds.Count > 0
                ? Convert.ToInt64(Scalar(db, "SELECT count(*) FROM \"main\".\"character_saves\" WHERE deleted_utc IS NOT NULL"), CultureInfo.InvariantCulture)
                : 0L;
            foreach (long sid in archivedIds)
                Require(ExecuteCount(db, "UPDATE OR ABORT character_saves SET deleted_utc=$t WHERE id=$id AND deleted_utc IS NULL", ("$t", now), ("$id", sid)) == 1,
                    "Could not archive character progress before deletion.");
            Execute(db, "DELETE FROM account_characters WHERE account_id=$id", ("$id", account.Id));
            if (tables.Contains("account_friends"))
                Execute(db, "DELETE FROM account_friends WHERE owner=$id OR friend=$id", ("$id", account.Id));
            foreach (var stash in account.Stashes)
            {
                long sid = Convert.ToInt64(stash["id"], CultureInfo.InvariantCulture);
                if (tables.Contains("items"))
                {
                    foreach (var child in layout.ItemChildren)
                        Execute(db, $"DELETE FROM {Ident(child.Table)} WHERE {Ident(child.FkCol)} IN (SELECT id FROM items WHERE stash=$s)", ("$s", sid));
                    long expectedParented = Convert.ToInt64(Scalar(db, "SELECT count(*) FROM items WHERE stash=$s AND parent IS NOT NULL", ("$s", sid)), CultureInfo.InvariantCulture);
                    Require(ExecuteCount(db, "UPDATE OR ABORT items SET parent=NULL WHERE stash=$s AND parent IS NOT NULL", ("$s", sid)) == expectedParented,
                        "Could not clear item links before deletion.");
                    long expectedItems = Convert.ToInt64(Scalar(db, "SELECT count(*) FROM items WHERE stash=$s", ("$s", sid)), CultureInfo.InvariantCulture);
                    Require(ExecuteCount(db, "DELETE FROM items WHERE stash=$s", ("$s", sid)) == expectedItems,
                        "Could not delete stash items.");
                }
                foreach (var child in layout.StashChildren)
                    Execute(db, $"DELETE FROM {Ident(child.Table)} WHERE {Ident(child.FkCol)}=$s", ("$s", sid));
                Execute(db, "DELETE FROM stash_saves WHERE id=$s", ("$s", sid));
            }
            foreach (var spec in layout.AccountLeague)
                Execute(db, $"DELETE FROM {Ident(spec.Table)} WHERE account=$o COLLATE NOCASE", ("$o", oldName));
            string authSchema = isSplit ? "auth" : "main";
            int deleted = ExecuteCount(db, $"DELETE FROM {Ident(authSchema)}.\"accounts\" WHERE id=$id", ("$id", account.Id));
            Require(deleted == 1, "The selected account no longer exists. Refresh the account list.");
            if (archivedIds.Count > 0)
            {
                long archivedAfter = Convert.ToInt64(Scalar(db, "SELECT count(*) FROM \"main\".\"character_saves\" WHERE deleted_utc IS NOT NULL"), CultureInfo.InvariantCulture);
                Require(archivedAfter == archivedBefore + archivedIds.Count, "Could not archive character progress before deletion.");
                foreach (long sid in archivedIds)
                {
                    object? preserved = Scalar(db, "SELECT deleted_utc FROM \"main\".\"character_saves\" WHERE id=$id", ("$id", sid));
                    Require(preserved is string deletedUtc && string.Equals(deletedUtc, now, StringComparison.Ordinal),
                        "Could not preserve archived character progress.");
                }
            }
            return;
        }

        bool cloning = action == "Duplicate";
        bool includeCharacters = cloning && request.IncludeCharacters;
        bool includeStash = !cloning || request.IncludeStash;
        var mapping = request.CharacterNames ?? [];
        if (includeCharacters)
        {
            Require(mapping.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(account.Characters.Select(c => c.Id)),
                "Review the new name of every copied character.");
            var names = account.Characters.Select(ch => RequireTargetName(mapping[ch.Id], 23)).ToList();
            Require(names.Select(Fold).Distinct(StringComparer.Ordinal).Count() == names.Count, "Copied characters need unique names.");
            Require(!HasOccupiedCharName(db, names, relational: true),
                "A copied character name is already in use, including retained progress. Review the names again.");
        }
        var ownStashKeys = account.Stashes.Select(s => s["account"]?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
        if (tables.Contains("stash_saves"))
        {
            Require(!HasDestinationStash(db, "stash_saves", newName!, cloning, ownStashKeys),
                "The new account name has retained stash data. Choose another name.");
            if (includeStash)
            {
                CheckRewrittenStashKeysUnique(account.Stashes.Select(s => s["account"]?.ToString() ?? ""), oldName, newName!, account.StashModes);
                foreach (var stash in account.Stashes)
                {
                    string oldKey = stash["account"]?.ToString() ?? "";
                    string dest = StashTargetResolved(oldKey, oldName, newName!, account.StashModes.GetValueOrDefault(oldKey, false));
                    foreach (var row in ReadRows(db, "SELECT account FROM stash_saves WHERE (account=$d OR account=$d COLLATE NOCASE)", ("$d", dest)))
                    {
                        if (row["account"] is string matchKey && (cloning || !ownStashKeys.Contains(matchKey)))
                            throw new AccountStoreException("The new account name has retained stash data. Choose another name.");
                    }
                }
            }
        }
        foreach (var spec in layout.AccountLeague)
        {
            object? hit = cloning
                ? Scalar(db, $"SELECT 1 FROM {Ident(spec.Table)} WHERE (account=$n OR account=$n COLLATE NOCASE) LIMIT 1", ("$n", newName!))
                : Scalar(db, $"SELECT 1 FROM {Ident(spec.Table)} WHERE (account=$n OR account=$n COLLATE NOCASE) AND account<>$o COLLATE NOCASE LIMIT 1", ("$n", newName!), ("$o", oldName));
            Require(hit is null, "The new account name has retained village data. Choose another name.");
        }

        if (cloning)
        {
            string newId = Guid.NewGuid().ToString("D");
            var newAcct = (JsonObject)account.Data.DeepClone();
            newAcct["Id"] = newId;
            newAcct["Name"] = newName;
            newAcct["CreatedUtc"] = now;
            newAcct["PasswordSalt"] = hashes!.Value.Salt;
            newAcct["PasswordHash"] = hashes.Value.Hash;
            newAcct["ClientDigestHash"] = hashes.Value.ClientDigest;
            InsertOne(db, "INSERT OR ABORT INTO accounts VALUES($id,$n,$a)", ("$id", newId), ("$n", newName!), ("$a", Encode(newAcct)));

            if (includeCharacters)
            {
                var acCols = TableColumns(db, "main", "account_characters", colCache).Select(c => c.Name).ToList();
                var csCols = TableColumns(db, "main", "character_saves", colCache).Select(c => c.Name).Where(c => c != "id").ToList();
                foreach (var ch in account.Characters)
                {
                    string charId = Guid.NewGuid().ToString("D");
                    string charName = mapping[ch.Id];
                    var acVals = acCols.Select(c => c == "id" ? (object?)charId : c == "account_id" ? newId : c == "name" ? charName : ch.Row[c]).ToList();
                    InsertRow(db, "account_characters", acCols, acVals);
                    if (ch.SaveId is { } oldSaveId && ch.SaveRow is not null)
                    {
                        var csVals = csCols.Select(c =>
                            c == "name" ? (object?)charName
                            : c is "vitals_character" or "vitals_session" or "vitals_retired" ? DBNull.Value
                            : ch.SaveRow[c]).ToList();
                        long newSaveId = InsertRow(db, "character_saves", csCols, csVals);
                        foreach (var child in layout.CharChildren)
                            CloneChildRows(db, child, oldSaveId, newSaveId, colCache);
                        CloneItems(db, tables, "character", oldSaveId, newSaveId, layout.ItemChildren, colCache);
                    }
                }
            }

            if (includeStash)
            {
                var ssCols = TableColumns(db, "main", "stash_saves", colCache).Select(c => c.Name).Where(c => c != "id").ToList();
                foreach (var stash in account.Stashes)
                {
                    string oldKey = stash["account"]?.ToString() ?? "";
                    long oldStashId = Convert.ToInt64(stash["id"], CultureInfo.InvariantCulture);
                    string dest = StashTargetResolved(oldKey, oldName, newName!, account.StashModes.GetValueOrDefault(oldKey, false));
                    var ssVals = ssCols.Select(c => c == "account" ? (object?)dest : stash[c]).ToList();
                    long newStashId = InsertRow(db, "stash_saves", ssCols, ssVals);
                    foreach (var child in layout.StashChildren)
                        CloneChildRows(db, child, oldStashId, newStashId, colCache);
                    CloneItems(db, tables, "stash", oldStashId, newStashId, layout.ItemChildren, colCache);
                }
                foreach (var spec in layout.AccountLeague)
                {
                    var vCols = TableColumns(db, "main", spec.Table, colCache).Select(c => c.Name).Where(c => c != spec.SurrogatePk).ToList();
                    foreach (var vRow in ReadRows(db, $"SELECT * FROM {Ident(spec.Table)} WHERE account=$o COLLATE NOCASE", ("$o", oldName)))
                    {
                        var vVals = vCols.Select(c => c == "account" ? (object?)newName! : vRow[c]).ToList();
                        InsertRow(db, spec.Table, vCols, vVals);
                    }
                }
            }
        }
        else
        {
            string authSchema = isSplit ? "auth" : "main";
            var renamed = (JsonObject)account.Data.DeepClone();
            renamed["Name"] = newName;
            Require(ExecuteCount(db, $"UPDATE OR ABORT {Ident(authSchema)}.\"accounts\" SET name=$n,account=$a WHERE id=$id",
                ("$n", newName!), ("$a", Encode(renamed)), ("$id", account.Id)) == 1,
                "Could not rename account without conflict.");
            foreach (var stash in account.Stashes)
            {
                string oldKey = stash["account"]?.ToString() ?? "";
                string dest = StashTargetResolved(oldKey, oldName, newName!, account.StashModes.GetValueOrDefault(oldKey, false));
                Require(ExecuteCount(db, "UPDATE OR ABORT stash_saves SET account=$d WHERE id=$id", ("$d", dest), ("$id", stash["id"]!)) == 1,
                    "Could not rename stash without conflict.");
            }
            foreach (var spec in layout.AccountLeague)
            {
                long expected = Convert.ToInt64(Scalar(db, $"SELECT count(*) FROM {Ident(spec.Table)} WHERE account=$o COLLATE NOCASE", ("$o", oldName)), CultureInfo.InvariantCulture);
                int updated = ExecuteCount(db, $"UPDATE OR ABORT {Ident(spec.Table)} SET account=$n WHERE account=$o COLLATE NOCASE", ("$n", newName!), ("$o", oldName));
                Require(updated == expected, "Could not rename village data without conflict.");
            }
        }
    }

    static void CloneChildRows(
        SqliteConnection db,
        ChildTableSpec spec,
        long oldId,
        long newId,
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? colCache = null)
    {
        var cols = TableColumns(db, "main", spec.Table, colCache).Select(c => c.Name).Where(c => c != spec.SurrogatePk).ToList();
        foreach (var crow in ReadRows(db, $"SELECT * FROM {Ident(spec.Table)} WHERE {Ident(spec.FkCol)}=$id", ("$id", oldId)))
        {
            var vals = cols.Select(c => c == spec.FkCol ? (object?)newId : crow[c]).ToList();
            InsertRow(db, spec.Table, cols, vals);
        }
    }

    static void CloneItems(
        SqliteConnection db,
        HashSet<string> tables,
        string ownerCol,
        long oldOwnerId,
        long newOwnerId,
        List<ChildTableSpec> itemChildren,
        Dictionary<(string Schema, string Table), List<ColumnInfo>>? colCache = null)
    {
        if (!tables.Contains("items")) return;
        var itemCols = TableColumns(db, "main", "items", colCache).Select(c => c.Name).Where(c => c != "id").ToList();
        var remaining = ReadRows(db, $"SELECT * FROM items WHERE {Ident(ownerCol)}=$id ORDER BY CASE WHEN parent IS NULL THEN 0 ELSE 1 END, id", ("$id", oldOwnerId));
        if (remaining.Count == 0) return;

        var idMap = new Dictionary<long, long>();
        while (remaining.Count > 0)
        {
            var next = new List<Dictionary<string, object?>>();
            bool progressed = false;
            foreach (var row in remaining)
            {
                long? parent = row["parent"] is null or DBNull ? null : Convert.ToInt64(row["parent"], CultureInfo.InvariantCulture);
                if (parent is { } pid && !idMap.ContainsKey(pid))
                {
                    next.Add(row);
                    continue;
                }
                var vals = itemCols.Select(c =>
                    c == ownerCol ? (object?)newOwnerId
                    : c == "parent" ? (parent is { } p ? (object)idMap[p] : DBNull.Value)
                    : row[c]).ToList();
                long newItemId = InsertRow(db, "items", itemCols, vals);
                idMap[Convert.ToInt64(row["id"], CultureInfo.InvariantCulture)] = newItemId;
                progressed = true;
            }
            Require(progressed, "Saved item parent links contain a cycle or missing parent.");
            remaining = next;
        }
        foreach (var child in itemChildren)
            foreach (var (oldItemId, newItemId) in idMap)
                CloneChildRows(db, child, oldItemId, newItemId, colCache);
    }

    static long InsertRow(SqliteConnection db, string table, List<string> cols, List<object?> values)
    {
        string sqlCols = string.Join(",", cols.Select(Ident));
        string sqlParams = string.Join(",", Enumerable.Range(0, cols.Count).Select(i => "$p" + i.ToString(CultureInfo.InvariantCulture)));
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"INSERT OR ABORT INTO {Ident(table)}({sqlCols}) VALUES({sqlParams})";
        for (int i = 0; i < values.Count; i++)
            cmd.Parameters.AddWithValue("$p" + i.ToString(CultureInfo.InvariantCulture), values[i] ?? DBNull.Value);
        Require(cmd.ExecuteNonQuery() == 1, "Could not copy account data without conflict.");
        return Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()") ?? 0L, CultureInfo.InvariantCulture);
    }

    static void InsertOne(SqliteConnection db, string sql, params (string Name, object Value)[] parameters) =>
        Require(ExecuteCount(db, sql, parameters) == 1, "Could not copy account data without conflict.");

    static List<Dictionary<string, object?>> ReadRows(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var list = new List<Dictionary<string, object?>>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new Dictionary<string, object?>(r.FieldCount, StringComparer.Ordinal);
            for (int i = 0; i < r.FieldCount; i++)
                row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    static int ExecuteCount(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteNonQuery();
    }

    static void Execute(SqliteConnection db, string sql, params (string Name, object Value)[] parameters) =>
        _ = ExecuteCount(db, sql, parameters);

    static object? Scalar(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar();
    }

    static JsonNode? ToJsonNode(object? value) => value switch
    {
        null or DBNull => null,
        string s => JsonValue.Create(s),
        long l => JsonValue.Create(l),
        int i => JsonValue.Create(i),
        double d => JsonValue.Create(d),
        bool b => JsonValue.Create(b),
        byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
        _ => JsonValue.Create(value.ToString()),
    };
}
