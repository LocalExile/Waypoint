using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Waypoint.Tests;

public class AccountStoreTests : IDisposable
{
    readonly string _temp = Path.Combine(Path.GetTempPath(), "waypoint-acct-tests-" + Guid.NewGuid().ToString("N"));

    public AccountStoreTests() => Directory.CreateDirectory(_temp);

    public void Dispose()
    {
        try { if (Directory.Exists(_temp)) Directory.Delete(_temp, recursive: true); }
        catch (IOException) { }
    }

    static SqliteConnection OpenRaw(string path)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        conn.Open();
        return conn;
    }

    static void Exec(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    static object? Scalar(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in parameters) cmd.Parameters.AddWithValue(n, v);
        return cmd.ExecuteScalar();
    }

    const string UpdatesDdl = "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL,state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL) STRICT;";
    const string UpdatesVerifiedDdl = "CREATE TABLE updates_verified(name TEXT PRIMARY KEY,path TEXT NOT NULL,size INTEGER NOT NULL,mtime_ticks INTEGER NOT NULL,hash TEXT NOT NULL,verified_utc INTEGER NOT NULL) STRICT;";
    /// <summary>The table with one thing changed: a column more, a type, the key, a generated column more, a foreign key, a
    /// column generated, the order. None is the one Waypoint knows.</summary>
    static readonly string[] ChangedUpdatesVerified =
    [
        UpdatesVerifiedDdl.Replace(") STRICT", ",future TEXT) STRICT"),
        UpdatesVerifiedDdl.Replace("size INTEGER", "size TEXT"),
        UpdatesVerifiedDdl.Replace("name TEXT PRIMARY KEY,path TEXT NOT NULL", "name TEXT NOT NULL,path TEXT PRIMARY KEY"),
        UpdatesVerifiedDdl.Replace(") STRICT", ",g TEXT GENERATED ALWAYS AS (hash) VIRTUAL) STRICT"),
        UpdatesVerifiedDdl.Replace("path TEXT NOT NULL", "path TEXT NOT NULL REFERENCES updates(name)"),
        UpdatesVerifiedDdl.Replace("hash TEXT NOT NULL", "hash TEXT NOT NULL AS (path) STORED"),
        UpdatesVerifiedDdl.Replace("path TEXT NOT NULL,size INTEGER NOT NULL", "size INTEGER NOT NULL,path TEXT NOT NULL"),
    ];
    const string AuthDdl = UpdatesDdl + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;";
    const string SplitJsonCharactersDdl = UpdatesDdl + """
        CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
        CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,PRIMARY KEY(owner,friend)) STRICT;
        CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
        CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
        CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
        CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
        CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
        """;
    const string RelationalCharactersDdl = UpdatesDdl + """
        CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;
        CREATE TABLE account_characters_json(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
        CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,PRIMARY KEY(owner,friend),CHECK(owner<>friend)) STRICT;
        CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
        CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
        CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
        CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
        CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
        CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT) STRICT;
        CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;
        CREATE TABLE character_ascendancies(save INTEGER PRIMARY KEY REFERENCES character_saves(id),family TEXT NOT NULL,ascendancy TEXT NOT NULL,revision TEXT) STRICT;
        CREATE TABLE character_module_data(save INTEGER NOT NULL REFERENCES character_saves(id),key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(save,key)) STRICT;
        CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0) STRICT;
        CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;
        CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;
        CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;
        CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;
        CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;
        CREATE TABLE village_reward_items(id INTEGER PRIMARY KEY AUTOINCREMENT,account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,item_json TEXT NOT NULL) STRICT;
        """;

    static void WriteSourcePasswordContract(string root)
    {
        string path = Path.Combine(root, "src", "GameServer.Core", "Accounts", "AccountService.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            "Pbkdf2(pw, Convert.FromBase64String(salt), 50_000, HashAlgorithmName.SHA256, 32)\n" +
            "SHA256.HashData(Encoding.Unicode.GetBytes(password))\nHash(Convert.ToHexString(digest), salt)");
    }

    static void WriteReleaseMarkers(string root)
    {
        File.WriteAllText(Path.Combine(root, LocalExileReleases.Launcher), "");
        File.WriteAllText(Path.Combine(root, LocalExileReleases.ManifestName), """{"version":"0.7.3-beta"}""");
    }

    [Fact]
    public void SaveBackup_copies_wal_pages_from_split_databases_into_standalone_files()
    {
        string srcDir = Path.Combine(_temp, "src #1");
        string dstDir = Path.Combine(_temp, "dst #1");
        Directory.CreateDirectory(srcDir);
        string chars = Path.Combine(srcDir, "characters.db");
        string auth = Path.Combine(srcDir, "auth.db");

        // Keep an open WAL writer with uncommitted checkpoint so data lives in the -wal file.
        using var cdb = OpenRaw(chars);
        Exec(cdb, "PRAGMA journal_mode=WAL; CREATE TABLE t(v TEXT); INSERT INTO t VALUES('from-wal-chars');");
        using var adb = OpenRaw(auth);
        Exec(adb, "PRAGMA journal_mode=WAL; CREATE TABLE a(v TEXT); INSERT INTO a VALUES('from-wal-auth');");

        string dstChars = Path.Combine(dstDir, "characters.db");
        string dstAuth = Path.Combine(dstDir, "auth.db");
        SqliteSaveBackup.Backup([(chars, dstChars), (auth, dstAuth)]);

        Assert.True(File.Exists(dstChars));
        Assert.True(File.Exists(dstAuth));
        Assert.False(File.Exists(dstChars + "-wal"));
        Assert.False(File.Exists(dstAuth + "-wal"));

        using (var verifyC = OpenRaw(dstChars))
        {
            Assert.Equal("from-wal-chars", Scalar(verifyC, "SELECT v FROM t"));
            Assert.Equal("delete", Scalar(verifyC, "PRAGMA journal_mode")?.ToString()?.ToLowerInvariant());
        }
        using (var verifyA = OpenRaw(dstAuth))
        {
            Assert.Equal("from-wal-auth", Scalar(verifyA, "SELECT v FROM a"));
            Assert.Equal("delete", Scalar(verifyA, "PRAGMA journal_mode")?.ToString()?.ToLowerInvariant());
        }

        // Refuses overwriting an existing backup destination.
        Assert.Throws<IOException>(() => SqliteSaveBackup.Backup([(chars, dstChars)]));
    }

    [Fact]
    public void CreateEmpty_creates_valid_empty_sqlite_file()
    {
        string empty = Path.Combine(_temp, "fresh", "characters.db");
        SqliteSaveBackup.CreateEmpty(empty);
        Assert.True(File.Exists(empty));
        using var db = OpenRaw(empty);
        Assert.Equal("ok", Scalar(db, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Missing_database_allows_registration_without_creating_files()
    {
        string missing = Path.Combine(_temp, "no-saves", "characters.db");
        string missingAuth = Path.Combine(_temp, "no-saves", "auth.db");
        var catalog = AccountStore.Run(missing, _temp, new("List", "", ""), missingAuth);
        Assert.False(catalog.Exists);
        Assert.False(catalog.Writable);
        Assert.True(catalog.CanRegister);
        Assert.Empty(catalog.Accounts);
        Assert.False(File.Exists(missing));
        Assert.False(File.Exists(missingAuth));
    }

    [Fact]
    public void Relational_layout_with_scion_unlocked_and_release_install_supports_full_account_management()
    {
        string root = Path.Combine(_temp, "release #install");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        WriteReleaseMarkers(root);

        string chars = Path.Combine(root, "data", "characters.db");
        string auth = Path.Combine(root, "data", "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string otherId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");

        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            string acctJson = JsonSerializer.Serialize(new
            {
                Id = acctId,
                Name = "Alpha",
                PasswordHash = "private-hash",
                PasswordSalt = "private-salt",
                CreatedUtc = "2026-12-07T00:00:00Z",
                ClientDigestHash = "private-digest",
                ScionUnlocked = false,
            });
            string otherJson = JsonSerializer.Serialize(new
            {
                Id = otherId,
                Name = "Beta",
                PasswordHash = "h",
                PasswordSalt = "s",
                CreatedUtc = "2026-12-07T00:00:00Z",
                ClientDigestHash = (string?)null,
                ScionUnlocked = true,
            });
            Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", acctId), ("$n", "Alpha"), ("$a", acctJson));
            Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", otherId), ("$n", "Beta"), ("$a", otherJson));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero',3,77,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,2,NULL,NULL,NULL)",
                ("$id", charId), ("$aid", acctId));
            Exec(db, "INSERT INTO character_saves(name,deleted_utc,has_inventories,vitals_character,vitals_session,vitals_retired,future_col) VALUES('Hero',NULL,1,$vc,$vs,0,'keep-me')",
                ("$vc", charId), ("$vs", Guid.NewGuid().ToString("D")));
            long saveId = Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()"));
            Exec(db, "INSERT INTO character_ascendancies VALUES($s,'Normal','Witch3','3.29.3d')", ("$s", saveId));
            Exec(db, "INSERT INTO items(character,stash,inventory,role,parent,ord,type) VALUES($s,NULL,1,'placed',NULL,0,100)", ("$s", saveId));
            long bodyId = Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()"));
            Exec(db, "INSERT INTO items(character,stash,inventory,role,parent,ord,type) VALUES($s,NULL,1,'socketed',$p,0,200)", ("$s", saveId), ("$p", bodyId));
            Exec(db, "INSERT INTO item_mods VALUES($i,0,'ModA',0,'[1]')", ("$i", bodyId));
            Exec(db, "INSERT INTO item_skin_transfers VALUES($i,'{\"Type\":999}')", ("$i", bodyId));

            Exec(db, "INSERT INTO stash_saves(account,last_tab,next_item_id,gold) VALUES('Alpha',0,2,50)");
            long stashId = Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()"));
            Exec(db, "INSERT INTO stash_tab_headers VALUES($s,0,'Main',0),($s,1,'Hidden',1)", ("$s", stashId));
            Exec(db, "INSERT INTO village_towns VALUES('Alpha','Standard',500),('Beta','Standard',100)");
            Exec(db, "INSERT INTO village_reward_items(account,league,item_json) VALUES('Alpha','Standard','{\"Type\":1}')");
            Exec(db, "INSERT INTO account_friends VALUES($a,$b)", ("$a", acctId), ("$b", otherId));
        }
        using (var cdb = OpenRaw(Path.Combine(root, "data", "client.db")))
        {
            Exec(cdb, "CREATE TABLE Ascendancy(_row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, LeagueName TEXT); INSERT INTO Ascendancy VALUES(0,'Witch3','Elementalist','Harbinger');");
        }

        // 1. Read-only List sees ScionUnlocked accounts as Writable and never exposes verifiers.
        byte[] beforeChars = File.ReadAllBytes(chars);
        byte[] beforeAuth = File.ReadAllBytes(auth);
        var list = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.Equal(beforeChars, File.ReadAllBytes(chars));
        Assert.Equal(beforeAuth, File.ReadAllBytes(auth));
        Assert.True(list.Exists);
        Assert.True(list.Writable, list.Notice);
        Assert.True(list.CanRegister);
        string dumped = JsonSerializer.Serialize(list);
        Assert.DoesNotContain("private-hash", dumped);
        Assert.DoesNotContain("private-salt", dumped);
        Assert.DoesNotContain("private-digest", dumped);

        var alpha = list.Accounts.Single(a => a.Id == acctId);
        Assert.Single(alpha.Characters);
        Assert.Equal("Elementalist", alpha.Characters[0].Ascendancy);
        Assert.Equal(1, alpha.StashTabs);

        // 2. Password change works on a release install (no src/AccountService.cs) and matches LocalExile's verifier contract.
        string newPw = "Тест 🔑 password";
        var afterPw = AccountStore.Run(chars, root, new("Password", acctId, alpha.Revision, Password: newPw), auth);
        using (var db = OpenRaw(auth))
        {
            string raw = Scalar(db, "SELECT account FROM accounts WHERE id=$id", ("$id", acctId))!.ToString()!;
            using var doc = JsonDocument.Parse(raw);
            byte[] salt = Convert.FromBase64String(doc.RootElement.GetProperty("PasswordSalt").GetString()!);
            string expectedHash = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(newPw), salt, 50_000, HashAlgorithmName.SHA256, 32));
            string digestHex = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(newPw)));
            string expectedClient = Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(digestHex), salt, 50_000, HashAlgorithmName.SHA256, 32));
            Assert.Equal(expectedHash, doc.RootElement.GetProperty("PasswordHash").GetString());
            Assert.Equal(expectedClient, doc.RootElement.GetProperty("ClientDigestHash").GetString());
            Assert.False(doc.RootElement.GetProperty("ScionUnlocked").GetBoolean());
        }

        // 3. Stale revision is rejected.
        Assert.Throws<AccountStoreException>(() =>
            AccountStore.Run(chars, root, new("Rename", acctId, alpha.Revision, Name: "Stale"), auth));

        // 4. Full Duplicate clones characters, nested socketed items, stash and village tables.
        alpha = afterPw.Accounts.Single(a => a.Id == acctId);
        var afterDup = AccountStore.Run(chars, root, new("Duplicate", acctId, alpha.Revision, Name: "Copy", Password: "new-password",
            IncludeCharacters: true, IncludeStash: true, CharacterNames: new() { [charId] = "CopiedHero" }), auth);
        var copy = afterDup.Accounts.Single(a => a.Name == "Copy");
        Assert.Single(copy.Characters);
        Assert.Equal("Elementalist", copy.Characters[0].Ascendancy);
        using (var db = OpenRaw(chars))
        {
            long copySave = Convert.ToInt64(Scalar(db, "SELECT id FROM character_saves WHERE name='CopiedHero' AND deleted_utc IS NULL"));
            Assert.Equal(DBNull.Value, Scalar(db, "SELECT vitals_character FROM character_saves WHERE id=$id", ("$id", copySave)));
            Assert.Equal("keep-me", Scalar(db, "SELECT future_col FROM character_saves WHERE id=$id", ("$id", copySave)));
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM items WHERE character=$id", ("$id", copySave))));
            Assert.Equal(500L, Convert.ToInt64(Scalar(db, "SELECT treasury_gold FROM village_towns WHERE account='Copy'")));
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM village_reward_items WHERE account='Copy'")));
        }

        // 5. Rename updates accounts, stashes and village tables (including case-only rename).
        alpha = afterDup.Accounts.Single(a => a.Id == acctId);
        var afterCase = AccountStore.Run(chars, root, new("Rename", acctId, alpha.Revision, Name: "aLPHA"), auth);
        alpha = afterCase.Accounts.Single(a => a.Id == acctId);
        var afterRename = AccountStore.Run(chars, root, new("Rename", acctId, alpha.Revision, Name: "Gamma"), auth);
        using (var db = OpenRaw(chars))
        {
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM stash_saves WHERE account='Gamma'")));
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM village_towns WHERE account='Gamma'")));
        }

        // 6. Delete archives character_saves and removes owned stashes, village rows and friends.
        var gamma = afterRename.Accounts.Single(a => a.Id == acctId);
        var afterDelete = AccountStore.Run(chars, root, new("Delete", acctId, gamma.Revision, Name: "Gamma"), auth);
        Assert.DoesNotContain(afterDelete.Accounts, a => a.Id == acctId);
        using (var db = OpenRaw(chars))
        {
            Assert.NotNull(Scalar(db, "SELECT deleted_utc FROM character_saves WHERE name='Hero'"));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM stash_saves WHERE account='Gamma'")));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM village_towns WHERE account='Gamma'")));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM account_friends")));
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM village_towns WHERE account='Beta'")));
        }
    }

    [Fact]
    public void Source_checkout_still_verifies_password_contract_and_keeps_unfamiliar_tables_read_only()
    {
        string root = Path.Combine(_temp, "source");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        File.WriteAllText(Path.Combine(root, "GameServer.slnx"), "");
        WriteSourcePasswordContract(root);

        string chars = Path.Combine(root, "data", "characters.db");
        string auth = Path.Combine(root, "data", "auth.db");
        string acctId = Guid.NewGuid().ToString("D");

        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z", ScionUnlocked = false,
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        }

        // Unfamiliar password format on source checkout is refused.
        File.WriteAllText(Path.Combine(root, "src", "GameServer.Core", "Accounts", "AccountService.cs"), "new format");
        var list = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(list.Writable);
        Assert.Throws<AccountStoreException>(() =>
            AccountStore.Run(chars, root, new("Password", acctId, list.Accounts[0].Revision, Password: "password"), auth));

        // Unknown table in characters.db disables direct writes but preserves CanRegister.
        using (var db = OpenRaw(chars))
            Exec(db, "CREATE TABLE future_unknown(id INTEGER PRIMARY KEY)");
        var ro = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(ro.Writable);
        Assert.True(ro.CanRegister);

        // Unknown table in auth.db disables both direct writes and CanRegister.
        using (var db = OpenRaw(auth))
            Exec(db, "CREATE TABLE future_auth(id TEXT PRIMARY KEY)");
        var badAuth = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(badAuth.Writable);
        Assert.False(badAuth.CanRegister);
    }

    [Fact]
    public void Relational_layout_accepts_only_the_known_updates_verified_table()
    {
        string root = Path.Combine(_temp, "verified");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        string chars = Path.Combine(root, "data", "characters.db");
        string auth = Path.Combine(root, "data", "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        AccountInventory List() => AccountStore.Run(chars, root, new("List", "", ""), auth);
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl + UpdatesVerifiedDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl + UpdatesVerifiedDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z", ScionUnlocked = false,
            })));
        }

        // A change is allowed and leaves its rows alone.
        foreach (string path in new[] { chars, auth })
            using (var db = OpenRaw(path)) Exec(db, "INSERT INTO updates_verified VALUES('a.sql','sql/a.sql',1,2,'h',3)");
        var list = List();
        Assert.True(list.Writable, list.Notice);
        list = AccountStore.Run(chars, root, new("Rename", acctId, list.Accounts[0].Revision, Name: "Gamma"), auth);
        Assert.Equal("Gamma", Assert.Single(list.Accounts).Name);
        foreach (string path in new[] { chars, auth })
            using (var db = OpenRaw(path))
                Assert.Equal("a.sql|sql/a.sql|1|2|h|3", Scalar(db, "SELECT name||'|'||path||'|'||size||'|'||mtime_ticks||'|'||hash||'|'||verified_utc FROM updates_verified"));

        // Another shape is as unfamiliar as an unknown table; in auth.db it also stops registration, which writes there.
        foreach (string path in new[] { chars, auth })
        {
            foreach (string ddl in ChangedUpdatesVerified)
            {
                using (var db = OpenRaw(path)) Exec(db, "DROP TABLE updates_verified;" + ddl);
                var changed = List();
                Assert.False(changed.Writable, ddl);
                Assert.Equal(path == chars, changed.CanRegister);
            }
            using (var db = OpenRaw(path)) Exec(db, "DROP TABLE updates_verified;" + UpdatesVerifiedDdl);
        }
        Assert.True(List().Writable);

        // A view named like one of SQLite's own functions is only another unknown view: the accounts still load.
        using (var db = OpenRaw(chars)) Exec(db, "CREATE VIEW pragma_table_xinfo AS SELECT 1 a");
        var viewed = List();
        Assert.False(viewed.Writable);
        Assert.Equal("Gamma", Assert.Single(viewed.Accounts).Name);
        using (var db = OpenRaw(chars)) Exec(db, "DROP VIEW pragma_table_xinfo");

        // It does not stand in for a missing updates table.
        using (var db = OpenRaw(auth)) Exec(db, "DROP TABLE updates");
        var noUpdates = List();
        Assert.False(noUpdates.Writable);
        Assert.False(noUpdates.CanRegister);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Another_column_type_in_accounts_or_updates_of_auth_db_is_read_only(bool relational)
    {
        string root = Path.Combine(_temp, "auth-types");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        using (var db = OpenRaw(chars))
            Exec(db, (relational ? RelationalCharactersDdl : SplitJsonCharactersDdl) + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        AccountInventory List(string ddl)
        {
            using (var db = OpenRaw(auth)) Exec(db, "DROP TABLE IF EXISTS accounts;DROP TABLE IF EXISTS updates;" + ddl);
            return AccountStore.Run(chars, root, new("List", "", ""), auth);
        }
        Assert.True(List(AuthDdl).Writable);
        foreach (string ddl in new[] { AuthDdl.Replace("account TEXT", "account ANY"), AuthDdl.Replace("speed_ms INTEGER", "speed_ms ANY") })
        {
            Assert.NotEqual(AuthDdl, ddl);
            var changed = List(ddl);
            Assert.False(changed.Writable, ddl);
            Assert.False(changed.CanRegister, ddl);
        }
    }

    [Theory]
    [InlineData(true, "auth.db", "accounts", "account")]
    [InlineData(false, "auth.db", "accounts", "account")]
    [InlineData(false, "characters.db", "characters", "save")]
    public void A_missing_account_or_character_column_is_not_supported(bool relational, string file, string table, string column)
    {
        string root = Path.Combine(_temp, "missing-column");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        using (var db = OpenRaw(chars)) Exec(db, relational ? RelationalCharactersDdl : SplitJsonCharactersDdl);
        using (var db = OpenRaw(auth)) Exec(db, AuthDdl);
        using (var db = OpenRaw(Path.Combine(root, file))) Exec(db, $"ALTER TABLE {table} RENAME COLUMN {column} TO other");
        var error = Assert.ThrowsAny<Exception>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("layout is not supported", error.Message);
    }

    [Theory]
    [InlineData("account_characters")]
    [InlineData("characters")]
    public void Misplaced_main_table_in_auth_allows_read_only_inspection(string table)
    {
        string root = Path.Combine(_temp, "misplaced-" + table);
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, SplitJsonCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero','2026-01-01T00:00:00Z',$c)",
                ("$id", charId), ("$aid", acctId), ("$c", JsonSerializer.Serialize(new
                {
                    Id = charId, AccountId = acctId, Name = "Hero", Class = 3, Level = 12, League = "Standard",
                    AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
                })));
            Exec(db, "INSERT INTO characters VALUES('Hero','{}')");
        }

        string ddl;
        List<object?[]> rows = [];
        using (var db = OpenRaw(chars))
        {
            ddl = Scalar(db, "SELECT sql FROM sqlite_master WHERE type='table' AND name=$t", ("$t", table))!.ToString()!;
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = $"SELECT * FROM \"{table}\"";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    var vals = new object?[r.FieldCount];
                    r.GetValues(vals);
                    rows.Add(vals);
                }
            }
            Exec(db, $"DROP TABLE \"{table}\"");
        }
        using (var db = OpenRaw(auth))
        {
            Exec(db, ddl);
            foreach (var row in rows)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"INSERT INTO \"{table}\" VALUES({string.Join(",", Enumerable.Range(0, row.Length).Select(i => $"$p{i}"))})";
                for (int i = 0; i < row.Length; i++) cmd.Parameters.AddWithValue($"$p{i}", row[i] ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            }
        }

        byte[] beforeChars = File.ReadAllBytes(chars);
        byte[] beforeAuth = File.ReadAllBytes(auth);
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.False(view.CanRegister);
        var alpha = Assert.Single(view.Accounts);
        Assert.Equal("Hero", Assert.Single(alpha.Characters).Name);
        Assert.True(alpha.Characters[0].HasProgress);
        Assert.Throws<AccountStoreException>(() =>
            AccountStore.Run(chars, root, new("Rename", acctId, alpha.Revision, Name: "Blocked"), auth));
        Assert.Equal(beforeChars, File.ReadAllBytes(chars));
        Assert.Equal(beforeAuth, File.ReadAllBytes(auth));
    }

    [Fact]
    public void Split_json_layout_accepts_only_the_known_updates_verified_table()
    {
        string root = Path.Combine(_temp, "split-json");
        Directory.CreateDirectory(Path.Combine(root, "data"));
        string chars = Path.Combine(root, "data", "characters.db");
        string auth = Path.Combine(root, "data", "auth.db");
        using (var db = OpenRaw(auth)) Exec(db, AuthDdl);
        using (var db = OpenRaw(chars))
            Exec(db, SplitJsonCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        AccountInventory List() => AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(List().Writable);

        foreach (string path in new[] { auth, chars })
        {
            using (var db = OpenRaw(path)) Exec(db, UpdatesVerifiedDdl);
            var known = List();
            Assert.True(known.Writable, known.Notice);
            Assert.True(known.CanRegister);
        }
        // In auth.db another shape also stops registration, which writes there.
        foreach (string path in new[] { auth, chars })
        {
            foreach (string ddl in ChangedUpdatesVerified)
            {
                using (var db = OpenRaw(path)) Exec(db, "DROP TABLE updates_verified;" + ddl);
                var changed = List();
                Assert.False(changed.Writable, ddl);
                Assert.Equal(path == chars, changed.CanRegister);
            }
            using (var db = OpenRaw(path)) Exec(db, "DROP TABLE updates_verified;" + UpdatesVerifiedDdl);
        }
        Assert.True(List().Writable);
    }

    [Fact]
    public void Relational_single_database_accepts_only_the_known_updates_verified_table()
    {
        string root = Path.Combine(_temp, "single");
        Directory.CreateDirectory(root);
        string saves = Path.Combine(root, "saves.db");
        using (var db = OpenRaw(saves))
            Exec(db, RelationalCharactersDdl + AuthDdl[UpdatesDdl.Length..] + UpdatesVerifiedDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
        var list = AccountStore.Run(saves, root, new("List", "", ""));
        Assert.True(list.Writable, list.Notice);
        foreach (string ddl in ChangedUpdatesVerified)
        {
            using (var db = OpenRaw(saves)) Exec(db, "DROP TABLE updates_verified;" + ddl);
            list = AccountStore.Run(saves, root, new("List", "", ""));
            Assert.False(list.Writable, ddl);
            Assert.False(list.CanRegister, ddl);
        }
    }

    [Fact]
    public void Legacy_single_file_saves_db_supports_list_rename_duplicate_and_delete()
    {
        string root = Path.Combine(_temp, "legacy");
        Directory.CreateDirectory(Path.Combine(root, "data", "tables"));
        WriteSourcePasswordContract(root);
        File.WriteAllText(Path.Combine(root, "data", "tables", "Ascendancy.json"),
            """[{"Id":"Witch3","Name":"Elementalist","LeagueName":"Harbinger"}]""");

        string dbPath = Path.Combine(root, "saves #legacy.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(dbPath))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT UNIQUE COLLATE NOCASE,account TEXT);
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT,name TEXT UNIQUE COLLATE NOCASE,created_utc TEXT,character TEXT);
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,PRIMARY KEY(account,tab));
                CREATE TABLE deleted_characters(name TEXT,deleted_utc TEXT,save TEXT);
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT);
                INSERT INTO meta VALUES('accounts_imported','fixture');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z", ClientDigestHash = (string?)null,
            })));
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero','2026-01-01T00:00:00Z',$c)",
                ("$id", charId), ("$aid", acctId), ("$c", JsonSerializer.Serialize(new
                {
                    Id = charId, AccountId = acctId, Name = "Hero", Class = 3, Level = 55, League = "Standard",
                    AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z", HardcoreDeath = (object?)null,
                })));
            Exec(db, "INSERT INTO characters VALUES('Hero',$s)", ("$s", """{"MainAscendancy":{"Selection":{"Family":"Phrecia","Id":"Witch3"}},"VitalsOwner":{"CharacterId":"x"}}"""));
            Exec(db, "INSERT INTO stashes VALUES('Alpha','{\"Gold\":1}')");
            Exec(db, "INSERT INTO stash_tabs VALUES('Alpha',0,'[]')");
        }

        // Such a database never had updates_verified: there it is an unknown table.
        using (var db = OpenRaw(dbPath)) Exec(db, UpdatesVerifiedDdl);
        Assert.False(AccountStore.Run(dbPath, root, new("List", "", "")).Writable);
        using (var db = OpenRaw(dbPath)) Exec(db, "DROP TABLE updates_verified");

        var list = AccountStore.Run(dbPath, root, new("List", "", ""));
        Assert.True(list.Writable);
        Assert.Equal("Harbinger", list.Accounts[0].Characters[0].Ascendancy);

        var dup = AccountStore.Run(dbPath, root, new("Duplicate", acctId, list.Accounts[0].Revision, Name: "Copy", Password: "secret",
            IncludeCharacters: true, IncludeStash: true, CharacterNames: new() { [charId] = "CopiedHero" }));
        Assert.Equal(2, dup.Accounts.Length);

        var alpha = dup.Accounts.Single(a => a.Id == acctId);
        var del = AccountStore.Run(dbPath, root, new("Delete", acctId, alpha.Revision, Name: "Alpha"));
        Assert.Single(del.Accounts);
        using (var db = OpenRaw(dbPath))
            Assert.Equal("Hero", Scalar(db, "SELECT name FROM deleted_characters"));
    }

    (string Root, string Chars, string Auth, string AcctId, string CharId) CreateSplitJsonFixture(string name, bool withCharacter = true)
    {
        string root = Path.Combine(_temp, name);
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, SplitJsonCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');");
            if (withCharacter)
            {
                Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero','2026-01-01T00:00:00Z',$c)",
                    ("$id", charId), ("$aid", acctId), ("$c", JsonSerializer.Serialize(new
                    {
                        Id = charId, AccountId = acctId, Name = "Hero", Class = 3, Level = 12, League = "Standard",
                        AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
                    })));
                Exec(db, "INSERT INTO characters VALUES('Hero','{}')");
            }
        }
        return (root, chars, auth, acctId, charId);
    }

    [Theory]
    [InlineData("characters", "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE, other TEXT) STRICT")]
    [InlineData("account_characters", "CREATE TABLE account_characters(id TEXT PRIMARY KEY, account_id TEXT NOT NULL, name TEXT NOT NULL, created_utc TEXT NOT NULL, league TEXT NOT NULL) STRICT")]
    public void Misplaced_main_table_missing_required_column_is_rejected_even_with_zero_characters(string table, string badDdl)
    {
        var (root, chars, auth, _, _) = CreateSplitJsonFixture("misplaced-bad-" + table, withCharacter: false);
        using (var db = OpenRaw(chars)) Exec(db, $"DROP TABLE \"{table}\"");
        using (var db = OpenRaw(auth)) Exec(db, badDdl);
        var error = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("layout is not supported", error.Message);
    }

    [Theory]
    [InlineData("main_accounts_table", null, "CREATE TABLE Accounts(id TEXT PRIMARY KEY, name TEXT, account TEXT) STRICT")]
    [InlineData("main_accounts_view", null, "CREATE VIEW accounts AS SELECT '' AS id, '' AS name, '{}' AS account WHERE 0")]
    [InlineData("main_characters_view", "characters", "CREATE VIEW characters AS SELECT '' AS name, '{}' AS save WHERE 0")]
    [InlineData("main_account_characters_case", "account_characters", "CREATE TABLE Account_Characters(id TEXT PRIMARY KEY, account_id TEXT, name TEXT, created_utc TEXT, character TEXT) STRICT")]
    public void Shadowing_view_or_case_variant_is_rejected(string name, string? moveTable, string mainDdl)
    {
        var (root, chars, auth, _, _) = CreateSplitJsonFixture("shadow-" + name);
        if (moveTable is not null)
        {
            string origDdl;
            List<object?[]> rows = [];
            using (var db = OpenRaw(chars))
            {
                origDdl = Scalar(db, "SELECT sql FROM sqlite_master WHERE type='table' AND name=$t", ("$t", moveTable))!.ToString()!;
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = $"SELECT * FROM \"{moveTable}\"";
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        var vals = new object?[r.FieldCount];
                        r.GetValues(vals);
                        rows.Add(vals);
                    }
                }
                Exec(db, $"DROP TABLE \"{moveTable}\"");
            }
            using (var db = OpenRaw(auth))
            {
                Exec(db, origDdl);
                foreach (var row in rows)
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = $"INSERT INTO \"{moveTable}\" VALUES({string.Join(",", Enumerable.Range(0, row.Length).Select(i => $"$p{i}"))})";
                    for (int i = 0; i < row.Length; i++) cmd.Parameters.AddWithValue($"$p{i}", row[i] ?? DBNull.Value);
                    cmd.ExecuteNonQuery();
                }
            }
        }
        using (var db = OpenRaw(chars)) Exec(db, mainDdl);
        var error = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("layout is not supported", error.Message);
    }

    [Fact]
    public void Sqlite_prefix_user_table_is_not_ignored_as_internal()
    {
        var (root, chars, auth, _, _) = CreateSplitJsonFixture("sqlite-prefix");
        using (var db = OpenRaw(chars)) Exec(db, "CREATE TABLE sqliteAudit(id INTEGER PRIMARY KEY)");
        var mainView = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(mainView.Writable);
        Assert.True(mainView.CanRegister);

        using (var db = OpenRaw(chars)) Exec(db, "DROP TABLE sqliteAudit");
        using (var db = OpenRaw(auth)) Exec(db, "CREATE TABLE sqliteAudit(id INTEGER PRIMARY KEY)");
        var authView = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(authView.Writable);
        Assert.False(authView.CanRegister);
    }

    [Fact]
    public void Meta_missing_key_column_degrades_to_read_only()
    {
        var (root, chars, auth, _, _) = CreateSplitJsonFixture("meta-no-key");
        using (var db = OpenRaw(chars)) Exec(db, "DROP TABLE meta; CREATE TABLE meta(other TEXT NOT NULL) STRICT;");
        byte[] beforeChars = File.ReadAllBytes(chars);
        byte[] beforeAuth = File.ReadAllBytes(auth);
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.False(view.CanRegister);
        Assert.Single(view.Accounts);
        Assert.Equal(beforeChars, File.ReadAllBytes(chars));
        Assert.Equal(beforeAuth, File.ReadAllBytes(auth));
    }

    [Theory]
    [InlineData("stashes", "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE) STRICT")]
    [InlineData("stash_tabs", "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE, tab INTEGER NOT NULL) STRICT")]
    [InlineData("stash_tabs", "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE, items TEXT NOT NULL) STRICT")]
    public void Stashes_missing_required_column_raises_account_store_exception(string table, string badDdl)
    {
        var (root, chars, auth, _, _) = CreateSplitJsonFixture("stash-bad-" + table + "-" + badDdl.Length);
        using (var db = OpenRaw(chars)) Exec(db, $"DROP TABLE \"{table}\"; {badDdl};");
        var error = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("layout is not supported", error.Message);
    }

    [Fact]
    public void Ignored_archive_insert_aborts_delete_and_preserves_live_save()
    {
        string root = Path.Combine(_temp, "archive-ignore");
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "saves.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(dbPath))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT UNIQUE COLLATE NOCASE,account TEXT);
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT,name TEXT UNIQUE COLLATE NOCASE,created_utc TEXT,character TEXT);
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,PRIMARY KEY(account,tab));
                CREATE TABLE deleted_characters(name TEXT,deleted_utc TEXT,save TEXT,UNIQUE(name) ON CONFLICT IGNORE);
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT);
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO deleted_characters VALUES('Hero','2025-01-01T00:00:00Z','{}');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero','2026-01-01T00:00:00Z',$c)",
                ("$id", charId), ("$aid", acctId), ("$c", JsonSerializer.Serialize(new
                {
                    Id = charId, AccountId = acctId, Name = "Hero", Class = 3, Level = 12, League = "Standard",
                    AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
                })));
            Exec(db, "INSERT INTO characters VALUES('Hero','{\"keep\":true}')");
        }
        var view = AccountStore.Run(dbPath, root, new("List", "", ""));
        Assert.True(view.Writable);
        var error = Assert.Throws<AccountStoreException>(() =>
            AccountStore.Run(dbPath, root, new("Delete", acctId, view.Accounts[0].Revision, Name: "Alpha")));
        Assert.Contains("Could not archive character progress", error.Message);
        using (var db = OpenRaw(dbPath))
        {
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts")));
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM account_characters")));
            Assert.Equal("{\"keep\":true}", Scalar(db, "SELECT save FROM characters WHERE name='Hero'"));
        }
    }

    [Theory]
    [InlineData("UPDATE characters SET save = X'010203'", "not text")]
    [InlineData("UPDATE characters SET save = 123", "not an object")]
    [InlineData("DROP TABLE characters; CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE, save ANY); INSERT INTO characters VALUES('Hero', 123);", "not text")]
    public void Non_text_save_value_is_rejected_and_not_coerced_to_null(string updateSql, string expectedMessage)
    {
        string root = Path.Combine(_temp, "nontext-save-" + updateSql.Length);
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "saves.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(dbPath))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT UNIQUE COLLATE NOCASE,account TEXT);
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT,name TEXT UNIQUE COLLATE NOCASE,created_utc TEXT,character TEXT);
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,PRIMARY KEY(account,tab));
                CREATE TABLE deleted_characters(name TEXT,deleted_utc TEXT,save TEXT);
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT);
                INSERT INTO meta VALUES('accounts_imported','fixture');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero','2026-01-01T00:00:00Z',$c)",
                ("$id", charId), ("$aid", acctId), ("$c", JsonSerializer.Serialize(new
                {
                    Id = charId, AccountId = acctId, Name = "Hero", Class = 3, Level = 12, League = "Standard",
                    AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
                })));
            Exec(db, "INSERT INTO characters VALUES('Hero','{}')");
            Exec(db, updateSql);
        }
        var error = Assert.Throws<AccountStoreException>(() => AccountStore.Run(dbPath, root, new("List", "", "")));
        Assert.Contains(expectedMessage, error.Message);
    }

    [Fact]
    public void Archive_replace_conflict_and_cascading_fk_preserve_live_saves()
    {
        // Two characters sharing identical save JSON under UNIQUE(save) ON CONFLICT REPLACE.
        string root = Path.Combine(_temp, "archive-replace");
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "saves.db");
        string acctId = Guid.NewGuid().ToString("D");
        string char1 = Guid.NewGuid().ToString("D");
        string char2 = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(dbPath))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT UNIQUE COLLATE NOCASE,account TEXT);
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT,name TEXT UNIQUE COLLATE NOCASE,created_utc TEXT,character TEXT);
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,PRIMARY KEY(account,tab));
                CREATE TABLE deleted_characters(name TEXT,deleted_utc TEXT,save TEXT,UNIQUE(save) ON CONFLICT REPLACE);
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT);
                INSERT INTO meta VALUES('accounts_imported','fixture');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
            foreach (var (cid, cname) in new[] { (char1, "HeroOne"), (char2, "HeroTwo") })
            {
                Exec(db, "INSERT INTO account_characters VALUES($id,$aid,$n,'2026-01-01T00:00:00Z',$c)",
                    ("$id", cid), ("$aid", acctId), ("$n", cname), ("$c", JsonSerializer.Serialize(new
                    {
                        Id = cid, AccountId = acctId, Name = cname, Class = 3, Level = 12, League = "Standard",
                        AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
                    })));
                Exec(db, "INSERT INTO characters VALUES($n,'{}')", ("$n", cname));
            }
        }
        var view = AccountStore.Run(dbPath, root, new("List", "", ""));
        Assert.True(view.Writable);
        var error = Assert.Throws<AccountStoreException>(() =>
            AccountStore.Run(dbPath, root, new("Delete", acctId, view.Accounts[0].Revision, Name: "Alpha")));
        Assert.Contains("Could not archive character progress", error.Message);
        using (var db = OpenRaw(dbPath))
        {
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts")));
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM characters")));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM deleted_characters")));
        }

        // Cascading FK on deleted_characters marks layout read-only and blocks Delete.
        using (var db = OpenRaw(dbPath))
            Exec(db, "DROP TABLE deleted_characters; CREATE TABLE deleted_characters(name TEXT REFERENCES characters(name) ON DELETE CASCADE,deleted_utc TEXT,save TEXT);");
        var ro = AccountStore.Run(dbPath, root, new("List", "", ""));
        Assert.False(ro.Writable);
        Assert.Throws<AccountStoreException>(() =>
            AccountStore.Run(dbPath, root, new("Delete", acctId, ro.Accounts[0].Revision, Name: "Alpha")));
        using (var db = OpenRaw(dbPath))
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM characters")));
    }

    [Theory]
    [InlineData("accounts_account", "UPDATE accounts SET account = X'010203'")]
    [InlineData("accounts_id", "UPDATE accounts SET id = X'010203'")]
    [InlineData("account_characters", "UPDATE account_characters SET character = X'010203'")]
    [InlineData("stashes", "UPDATE stashes SET account = X'010203'")]
    [InlineData("stash_tabs", "UPDATE stash_tabs SET account = X'010203'")]
    public void Non_text_account_character_and_stash_owner_is_rejected(string label, string updateSql)
    {
        string root = Path.Combine(_temp, "nontext-owner-" + label);
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "saves.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(dbPath))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT UNIQUE COLLATE NOCASE,account TEXT);
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT,name TEXT UNIQUE COLLATE NOCASE,created_utc TEXT,character TEXT);
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,PRIMARY KEY(account,tab));
                CREATE TABLE deleted_characters(name TEXT,deleted_utc TEXT,save TEXT);
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT);
                INSERT INTO meta VALUES('accounts_imported','fixture');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero','2026-01-01T00:00:00Z',$c)",
                ("$id", charId), ("$aid", acctId), ("$c", JsonSerializer.Serialize(new
                {
                    Id = charId, AccountId = acctId, Name = "Hero", Class = 3, Level = 12, League = "Standard",
                    AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
                })));
            Exec(db, "INSERT INTO characters VALUES('Hero','{}')");
            Exec(db, "INSERT INTO stashes VALUES('Alpha','{}')");
            Exec(db, "INSERT INTO stash_tabs VALUES('Alpha',0,'[]')");
            Exec(db, updateSql);
        }
        var error = Assert.Throws<AccountStoreException>(() => AccountStore.Run(dbPath, root, new("List", "", "")));
        Assert.Contains("not text", error.Message);
    }

    [Fact]
    public void Relational_meta_null_or_blob_keys_do_not_crash()
    {
        string root = Path.Combine(_temp, "rel-meta-blob");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl + "DROP TABLE meta; CREATE TABLE meta(key, value); INSERT INTO meta VALUES(NULL,'x'),(X'6163636F756E74735F696D706F72746564','y');");
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.False(view.CanRegister);
        Assert.Single(view.Accounts);
    }

    [Theory]
    [InlineData("character_ascendancies", "CREATE TABLE character_ascendancies(save INTEGER PRIMARY KEY, other TEXT) STRICT")]
    [InlineData("items", "CREATE TABLE items(id INTEGER PRIMARY KEY, other TEXT) STRICT")]
    [InlineData("stash_saves", "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY, other TEXT) STRICT")]
    [InlineData("stash_tab_headers", "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL, other TEXT) STRICT")]
    public void Relational_optional_tables_missing_queried_columns_raise_account_store_exception(string table, string badDdl)
    {
        string root = Path.Combine(_temp, "rel-opt-cols-" + table);
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl + $"DROP TABLE \"{table}\"; {badDdl};");
        var error = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("layout is not supported", error.Message);
    }

    [Fact]
    public void Relational_accounts_fk_marks_read_only_and_preserves_other_account()
    {
        string root = Path.Combine(_temp, "rel-acct-fk");
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "saves.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(dbPath))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE REFERENCES account_characters(name) ON DELETE CASCADE,account TEXT NOT NULL) STRICT;");
            foreach (var (cid, aid, cname) in new[] { (Guid.NewGuid().ToString("D"), alphaId, "Alpha"), (Guid.NewGuid().ToString("D"), betaId, "Beta") })
            {
                Exec(db, "INSERT INTO account_characters VALUES($id,$aid,$n,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                    ("$id", cid), ("$aid", aid), ("$n", cname));
            }
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
        }
        var view = AccountStore.Run(dbPath, root, new("List", "", ""));
        Assert.False(view.Writable);
        Assert.False(view.CanRegister);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        Assert.Throws<AccountStoreException>(() => AccountStore.Run(dbPath, root, new("Delete", alphaId, alpha.Revision, Name: "Alpha")));
        using (var db = OpenRaw(dbPath))
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts")));
    }

    [Theory]
    [InlineData("name", "NULL")]
    [InlineData("name", "X'010203'")]
    [InlineData("id", "X'010203'")]
    [InlineData("account_id", "X'010203'")]
    [InlineData("league", "X'010203'")]
    [InlineData("created_utc", "X'010203'")]
    [InlineData("last_played_utc", "X'010203'")]
    [InlineData("area_id", "NULL")]
    [InlineData("area_id", "X'010203'")]
    public void Relational_non_text_character_fields_are_rejected(string column, string valueSql)
    {
        string root = Path.Combine(_temp, "rel-nontext-" + column + "-" + valueSql.Length);
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "DROP TABLE account_characters;" +
                "CREATE TABLE account_characters(id,account_id,name,class,level,league,area_id,created_utc,last_played_utc,last_town,portrait,portrait_frame,hardcore_death_league,hardcore_death_utc,hardcore_death_permanent);");
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                ("$id", charId), ("$aid", acctId));
            Exec(db, $"UPDATE account_characters SET {column} = {valueSql}");
        }
        var error = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("not text", error.Message);
    }

    [Fact]
    public void Relational_blob_account_id_and_stash_owner_are_rejected()
    {
        string root = Path.Combine(_temp, "rel-blob-ids");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "PRAGMA foreign_keys=OFF;" +
                "DROP TABLE stash_saves; CREATE TABLE stash_saves(id,account,last_tab,next_item_id,gold);" +
                "INSERT INTO stash_saves VALUES(1,X'010203',0,1,0);");
        }
        var stashErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("not text", stashErr.Message);

        using (var db = OpenRaw(chars)) Exec(db, "UPDATE stash_saves SET account = 'Alpha'");
        using (var db = OpenRaw(auth))
        {
            Exec(db, "DROP TABLE accounts; CREATE TABLE accounts(id,name,account);");
            Exec(db, "INSERT INTO accounts VALUES(X'010203','Alpha',$a)", ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        var acctErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("not text", acctErr.Message);
    }

    [Theory]
    [InlineData("character_saves", "CREATE TABLE character_saves(id,name,deleted_utc,has_inventories,vitals_character,vitals_session,vitals_retired,future_col);", "NULL")]
    [InlineData("character_saves", "CREATE TABLE character_saves(id,name,deleted_utc,has_inventories,vitals_character,vitals_session,vitals_retired,future_col);", "'abc'")]
    [InlineData("character_saves", "CREATE TABLE character_saves(id,name,deleted_utc,has_inventories,vitals_character,vitals_session,vitals_retired,future_col);", "X'010203'")]
    [InlineData("character_saves", "CREATE TABLE character_saves(id,name,deleted_utc,has_inventories,vitals_character,vitals_session,vitals_retired,future_col);", "'123'")]
    [InlineData("stash_saves", "CREATE TABLE stash_saves(id,account,last_tab,next_item_id,gold);", "NULL")]
    [InlineData("stash_saves", "CREATE TABLE stash_saves(id,account,last_tab,next_item_id,gold);", "'abc'")]
    [InlineData("stash_saves", "CREATE TABLE stash_saves(id,account,last_tab,next_item_id,gold);", "X'010203'")]
    [InlineData("stash_saves", "CREATE TABLE stash_saves(id,account,last_tab,next_item_id,gold);", "'123'")]
    public void Relational_non_integer_save_and_stash_ids_are_rejected(string table, string remakeSql, string badValue)
    {
        string root = Path.Combine(_temp, "rel-bad-id-" + table + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl);
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                ("$id", charId), ("$aid", acctId));
            Exec(db, "INSERT INTO character_saves(name,deleted_utc,has_inventories) VALUES('Hero',NULL,1);");
            Exec(db, "INSERT INTO stash_saves(account,last_tab,next_item_id,gold) VALUES('Alpha',0,1,0);");
            Exec(db, $"PRAGMA foreign_keys=OFF; DROP TABLE \"{table}\"; {remakeSql}");
            if (table == "character_saves")
                Exec(db, $"INSERT INTO character_saves VALUES({badValue},'Hero',NULL,1,NULL,NULL,NULL,NULL)");
            else
                Exec(db, $"INSERT INTO stash_saves VALUES({badValue},'Alpha',0,1,0)");
        }
        var error = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("not an integer", error.Message);
    }

    [Fact]
    public void Relational_multiple_active_character_saves_are_rejected()
    {
        string root = Path.Combine(_temp, "rel-dup-saves");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO account_characters VALUES('" + Guid.NewGuid().ToString("D") + "','" + acctId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "PRAGMA foreign_keys=OFF; DROP TABLE character_saves;" +
                "CREATE TABLE character_saves(id,name,deleted_utc,has_inventories,vitals_character,vitals_session,vitals_retired,future_col);" +
                "INSERT INTO character_saves VALUES(1,'Hero',NULL,1,NULL,NULL,0,NULL),(X'02','hero',NULL,1,NULL,NULL,0,NULL);");
        }
        var listErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("Multiple active character saves", listErr.Message);
        var delErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Delete", acctId, "stale", Name: "Alpha"), auth));
        Assert.Contains("Multiple active character saves", delErr.Message);
    }

    [Theory]
    [InlineData("last_town", "123")]
    [InlineData("last_town", "X'010203'")]
    [InlineData("hardcore_death_league", "123")]
    [InlineData("hardcore_death_league", "X'010203'")]
    [InlineData("hardcore_death_utc", "123")]
    [InlineData("hardcore_death_utc", "X'010203'")]
    public void Relational_nullable_character_text_fields_reject_non_text(string column, string valueSql)
    {
        string root = Path.Combine(_temp, "rel-nulltext-" + column + "-" + valueSql.Length);
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "DROP TABLE account_characters;" +
                "CREATE TABLE account_characters(id,account_id,name,class,level,league,area_id,created_utc,last_played_utc,last_town,portrait,portrait_frame,hardcore_death_league,hardcore_death_utc,hardcore_death_permanent);");
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z',NULL,0,0,NULL,NULL,NULL)",
                ("$id", charId), ("$aid", acctId));
        }
        // NULL stays accepted.
        Assert.Single(AccountStore.Run(chars, root, new("List", "", ""), auth).Accounts);

        using (var db = OpenRaw(chars))
            Exec(db, $"UPDATE account_characters SET {column} = {valueSql}");
        var err = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("List", "", ""), auth));
        Assert.Contains("not text", err.Message);
    }

    [Fact]
    public void Relational_without_rowid_with_extra_whitespace_marks_read_only()
    {
        string root = Path.Combine(_temp, "rel-wr-ws");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "CREATE TABLE custom_wr(id INTEGER PRIMARY KEY, save INTEGER NOT NULL REFERENCES character_saves(id)) WITHOUT  ROWID;");
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.True(view.CanRegister);
    }

    [Fact]
    public void Incoming_accounts_fk_cascade_marks_layout_read_only()
    {
        string root = Path.Combine(_temp, "incoming-acct-fk");
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "saves.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(dbPath))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;" +
                "DROP TABLE account_characters;" +
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE REFERENCES accounts(name) ON DELETE CASCADE,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;");
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Alpha',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                ("$id", Guid.NewGuid().ToString("D")), ("$aid", betaId));
        }
        var view = AccountStore.Run(dbPath, root, new("List", "", ""));
        Assert.False(view.Writable);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        Assert.Throws<AccountStoreException>(() => AccountStore.Run(dbPath, root, new("Delete", alphaId, alpha.Revision, Name: "Alpha")));
        using (var db = OpenRaw(dbPath))
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM account_characters WHERE name='Alpha'")));
    }

    [Fact]
    public void Relational_delete_accounts_rowcount_guard_rolls_back()
    {
        string root = Path.Combine(_temp, "rel-del-rowcount");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string otherId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            foreach (var (aid, aname) in new[] { (acctId, "Alpha"), (otherId, "Beta") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
        }
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO account_characters VALUES('" + Guid.NewGuid().ToString("D") + "','" + acctId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);");

        using (var db = AccountStore.OpenSaves(chars, auth, write: true))
        {
            Exec(db, "PRAGMA foreign_keys=ON");
            Exec(db, "BEGIN IMMEDIATE");
            try
            {
                var (accounts, writable, schemaInfo) = AccountStore.Snapshot(db);
                Assert.True(writable);
                var alpha = accounts.Single(a => a.Id == acctId);
                Exec(db, "DELETE FROM \"auth\".\"accounts\" WHERE id=$id", ("$id", acctId));
                var err = Assert.Throws<AccountStoreException>(() =>
                    AccountStore.ChangeRelational(db, alpha, "Delete", new("Delete", acctId, alpha.Revision, Name: "Alpha"), "Alpha", "2026-06-01T00:00:00Z", null, null, schemaInfo));
                Assert.Contains("no longer exists", err.Message);
            }
            finally
            {
                try { Exec(db, "ROLLBACK"); } catch (SqliteException) { }
            }
        }
        using (var db = OpenRaw(auth))
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts")));
        using (var db = OpenRaw(chars))
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM account_characters")));
    }

    [Fact]
    public void Relational_pk_index_surrogate_pk_marks_read_only_and_blocks_duplicate()
    {
        string root = Path.Combine(_temp, "rel-pk-desc");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        long saveId;
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO account_characters VALUES('" + charId + "','" + acctId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO character_saves(name,deleted_utc,has_inventories) VALUES('Hero',NULL,1);" +
                "CREATE TABLE custom_pk_desc(id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE DEFAULT 7, save INTEGER NOT NULL REFERENCES character_saves(id), payload TEXT DEFAULT 'WITHOUT ROWID');" +
                "INSERT INTO custom_pk_desc(save, payload) VALUES((SELECT id FROM character_saves WHERE name='Hero'), 'keep-me');");
            saveId = Convert.ToInt64(Scalar(db, "SELECT id FROM character_saves WHERE name='Hero'"));
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.True(view.CanRegister);
        var alpha = view.Accounts.Single(a => a.Id == acctId);
        var pkDescErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Duplicate", acctId, alpha.Revision, Name: "CopyPkDesc", Password: "new-password", IncludeCharacters: true, IncludeStash: true, CharacterNames: new() { [charId] = "CopiedPkDesc" }), auth));
        Assert.Contains("Account changes are disabled", pkDescErr.Message);
        using (var db = OpenRaw(chars))
        {
            Assert.Equal(7L, Convert.ToInt64(Scalar(db, "SELECT id FROM custom_pk_desc")));
            Assert.Equal(saveId, Convert.ToInt64(Scalar(db, "SELECT save FROM custom_pk_desc")));
            Assert.Equal("keep-me", Scalar(db, "SELECT payload FROM custom_pk_desc"));
        }
    }

    [Theory]
    [InlineData("stash_saves")]
    [InlineData("character_saves")]
    [InlineData("items")]
    public void Relational_core_pk_index_surrogate_tables_mark_read_only_and_block_duplicate(string table)
    {
        string root = Path.Combine(_temp, "rel-core-pk-" + table);
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO account_characters VALUES('" + charId + "','" + alphaId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(101,'Hero',NULL,1);" +
                "INSERT INTO stash_saves(id,account,last_tab,next_item_id,gold) VALUES(101,'Alpha',0,1,10),(7,'Beta',0,1,77);" +
                "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(101,101,NULL,1,'placed',NULL,0,100),(102,NULL,101,0,'placed',NULL,0,200);");
            if (table == "stash_saves")
                Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE DEFAULT 7,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0);" +
                    "INSERT INTO stash_saves VALUES(101,'Alpha',0,1,10),(7,'Beta',0,1,77);");
            else if (table == "character_saves")
                Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE character_saves;" +
                    "CREATE TABLE character_saves(id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE DEFAULT 7,name TEXT NOT NULL COLLATE NOCASE,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT);" +
                    "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;" +
                    "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(101,'Hero',NULL,1),(7,'BetaHero',NULL,1);");
            else
                Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE items;" +
                    "CREATE TABLE items(id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE DEFAULT 7,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL)));" +
                    "INSERT INTO items VALUES(101,101,NULL,1,'placed',NULL,0,100),(102,NULL,101,0,'placed',NULL,0,200),(7,NULL,7,0,'placed',NULL,0,999);");
            Assert.Empty(ReadRowsRaw(db, "PRAGMA foreign_key_check"));
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.True(view.CanRegister);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        var corePkErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Duplicate", alphaId, alpha.Revision, Name: "CopyCorePk", Password: "new-password", IncludeCharacters: true, IncludeStash: true, CharacterNames: new() { [charId] = "CopiedCorePk" }), auth));
        Assert.Contains("Account changes are disabled", corePkErr.Message);
        using (var db = OpenRaw(chars))
        {
            if (table == "stash_saves")
            {
                Assert.Equal("Beta", Scalar(db, "SELECT account FROM stash_saves WHERE id=7"));
                Assert.Equal(77L, Convert.ToInt64(Scalar(db, "SELECT gold FROM stash_saves WHERE id=7")));
            }
            else if (table == "character_saves")
            {
                Assert.Equal("BetaHero", Scalar(db, "SELECT name FROM character_saves WHERE id=7"));
            }
            else
            {
                Assert.Equal(999L, Convert.ToInt64(Scalar(db, "SELECT type FROM items WHERE id=7")));
            }
        }
    }

    static List<string> ReadRowsRaw(SqliteConnection db, string sql)
    {
        var list = new List<string>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    [Theory]
    [InlineData("IGNORE")]
    [InlineData("REPLACE")]
    public void Relational_clone_aborts_on_unique_ignore_and_replace_conflicts(string policy)
    {
        string root = Path.Combine(_temp, "rel-clone-conflict-" + policy);
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "PRAGMA foreign_keys=OFF; DROP TABLE stash_saves;" +
                $"CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(gold) ON CONFLICT {policy}) STRICT;" +
                "INSERT INTO stash_saves VALUES(7,'Beta',0,1,77),(101,'Alpha',0,1,88);" +
                "INSERT INTO stash_tab_headers VALUES(101,0,'AlphaTab',0);" +
                "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(102,NULL,101,0,'placed',NULL,0,200);");
            Exec(db, "INSERT INTO account_characters VALUES($id,$aid,'Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                ("$id", charId), ("$aid", alphaId));
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(view.Writable);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        var conflictErr = Assert.Throws<SqliteException>(() => AccountStore.Run(chars, root, new("Duplicate", alphaId, alpha.Revision, Name: "CopyConflict", Password: "new-password", IncludeCharacters: false, IncludeStash: true), auth));
        Assert.Contains("UNIQUE constraint failed", conflictErr.Message);
        using (var db = OpenRaw(auth))
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts")));
        using (var db = OpenRaw(chars))
        {
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM stash_saves")));
            Assert.Equal(77L, Convert.ToInt64(Scalar(db, "SELECT gold FROM stash_saves WHERE id=7")));
            Assert.Equal(88L, Convert.ToInt64(Scalar(db, "SELECT gold FROM stash_saves WHERE id=101")));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM stash_tab_headers WHERE stash=7")));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM items WHERE stash=7")));
        }
    }

    [Fact]
    public void Relational_meta_nocase_accounts_imported_preserves_collation()
    {
        string root = Path.Combine(_temp, "rel-meta-nocase");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "DROP TABLE meta;" +
                "CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE NOCASE,value TEXT NOT NULL) STRICT;" +
                "INSERT INTO meta VALUES('ACCOUNTS_IMPORTED','fixture'),('relational_saves','1');");
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        // Uniform SaveDatabase.GetMeta collation rule: clean schema is both Writable and CanRegister.
        Assert.True(view.Writable);
        Assert.True(view.CanRegister);
        using (var db = OpenRaw(chars))
            Exec(db, "CREATE TABLE future_unknown(id INTEGER PRIMARY KEY) STRICT;");
        var ro = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(ro.Writable);
        Assert.True(ro.CanRegister);
    }

    [Fact]
    public void Relational_meta_ambiguous_and_non_utf8_and_empty_store()
    {
        string root = Path.Combine(_temp, "rel-meta-ambig");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1'),('other',CAST(X'80' AS TEXT));");
        }
        var ok = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(ok.Writable);
        Assert.True(ok.CanRegister);

        using (var db = OpenRaw(chars))
        {
            Exec(db, "INSERT INTO characters VALUES('LegacyHero','{}');" +
                "DROP TABLE meta;" +
                "CREATE TABLE meta(key TEXT COLLATE NOCASE,value TEXT,PRIMARY KEY(key COLLATE BINARY)) STRICT;" +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('RELATIONAL_SAVES',NULL),('Relational_Saves','1');");
        }
        var ambigRel = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(ambigRel.Writable);
        Assert.True(ambigRel.CanRegister);
        using (var db = AccountStore.OpenSaves(chars, auth, write: false))
        {
            var (_, sinfo) = AccountStore.InspectSchema(db, checkImport: false);
            Assert.True(AccountStore.CanRegisterAccounts(db, [], false, sinfo));
            Assert.True(AccountStore.CanRegisterAccounts(db, [], false, null));
        }

        using (var db = OpenRaw(chars))
        {
            Exec(db, "DELETE FROM meta;" +
                "INSERT INTO meta VALUES('ACCOUNTS_IMPORTED',NULL),('Accounts_Imported','fixture'),('relational_saves','1');");
        }
        var ambigImp = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(ambigImp.Writable);
        Assert.False(ambigImp.CanRegister);

        // Empty accounts + unreadable meta disables CanRegister.
        using (var db = OpenRaw(auth))
            Exec(db, "DELETE FROM accounts;");
        using (var db = OpenRaw(chars))
            Exec(db, "DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY) STRICT; INSERT INTO meta VALUES('accounts_imported');");
        var emptyMissingVal = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(emptyMissingVal.Writable);
        Assert.False(emptyMissingVal.CanRegister);

        using (var db = OpenRaw(chars))
        {
            db.CreateCollation("CUSTOM_MISSING", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
            Exec(db, "DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE CUSTOM_MISSING,value TEXT NOT NULL) STRICT, WITHOUT ROWID; INSERT INTO meta VALUES('accounts_imported','fixture');");
        }
        var emptyBadCol = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(emptyBadCol.Writable);
        Assert.False(emptyBadCol.CanRegister);
    }

    [Theory]
    [InlineData("DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE NOCASE,value TEXT) STRICT; INSERT INTO meta VALUES('ACCOUNTS_IMPORTED',NULL),('relational_saves','1');")]
    [InlineData("DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY) STRICT; INSERT INTO meta VALUES('accounts_imported'),('relational_saves');")]
    public void Relational_meta_nocase_null_or_missing_value_disables_write_and_register(string metaSql)
    {
        string root = Path.Combine(_temp, "rel-meta-bad-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl + metaSql);
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.False(view.CanRegister);
        var err = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Rename", acctId, view.Accounts[0].Revision, Name: "Gamma"), auth));
        Assert.Contains("Account changes are disabled", err.Message);
    }

    [Theory]
    [InlineData("CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE CUSTOM_MISSING,value TEXT NOT NULL) STRICT;")]
    [InlineData("CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE CUSTOM_MISSING,value TEXT NOT NULL) STRICT, WITHOUT ROWID;")]
    [InlineData("CREATE TABLE meta(key TEXT,value TEXT NOT NULL,PRIMARY KEY(key COLLATE CUSTOM_MISSING)) STRICT, WITHOUT ROWID;")]
    public void Relational_meta_unavailable_custom_collation_preserves_read_only_browsing(string ddl)
    {
        string root = Path.Combine(_temp, "rel-meta-custom-col-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            db.CreateCollation("CUSTOM_MISSING", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
            Exec(db, RelationalCharactersDdl +
                "DROP TABLE meta;" +
                ddl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.False(view.CanRegister);
        Assert.Single(view.Accounts);
    }

    [Fact]
    public void Relational_character_saves_fk_cascade_marks_read_only()
    {
        string root = Path.Combine(_temp, "rel-cs-fk-cascade");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE character_saves;" +
                "CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE REFERENCES account_characters(name) ON DELETE CASCADE,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT) STRICT;" +
                "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;" +
                "INSERT INTO account_characters VALUES('" + Guid.NewGuid().ToString("D") + "','" + acctId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO character_saves(name,deleted_utc,has_inventories) VALUES('Hero',NULL,1);");
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        var err = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Delete", acctId, view.Accounts[0].Revision, Name: "Alpha"), auth));
        Assert.Contains("Account changes are disabled", err.Message);
        using (var db = OpenRaw(chars))
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM character_saves WHERE deleted_utc IS NULL")));
    }

    [Fact]
    public void Relational_delete_aborts_on_items_parent_null_replace_conflict()
    {
        string root = Path.Combine(_temp, "rel-del-items-gen");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE items;" +
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,parent_key INTEGER GENERATED ALWAYS AS (coalesce(parent,0)) STORED,CHECK((character IS NULL)<>(stash IS NULL)),UNIQUE(parent_key,ord) ON CONFLICT REPLACE) STRICT;" +
                "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,0),(2,'Beta',0,1,0);" +
                "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(10,NULL,1,0,'placed',NULL,0,100),(11,NULL,1,0,'socketed',10,1,101),(20,NULL,2,0,'placed',NULL,1,200);");
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        var err = Assert.Throws<SqliteException>(() => AccountStore.Run(chars, root, new("Delete", alphaId, alpha.Revision, Name: "Alpha"), auth));
        Assert.Contains("UNIQUE constraint failed", err.Message);
        using (var db = OpenRaw(chars))
            Assert.Equal(200L, Convert.ToInt64(Scalar(db, "SELECT type FROM items WHERE id=20")));
        using (var db = OpenRaw(auth))
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts")));
    }

    [Fact]
    public void Duplicate_active_save_ownership_marks_read_only()
    {
        string root = Path.Combine(_temp, "rel-dup-save-owner");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE account_characters;" +
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;" +
                "INSERT INTO account_characters VALUES('" + Guid.NewGuid().ToString("D") + "','" + alphaId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO account_characters VALUES('" + Guid.NewGuid().ToString("D") + "','" + betaId + "','hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO character_saves(name,deleted_utc,has_inventories) VALUES('Hero',NULL,1);");
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        var err = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Delete", alphaId, alpha.Revision, Name: "Alpha"), auth));
        Assert.Contains("Account changes are disabled", err.Message);
        using (var db = OpenRaw(chars))
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM character_saves WHERE deleted_utc IS NULL")));
    }

    [Fact]
    public void Destination_rtrim_collision_and_full_namespace_checks()
    {
        // (a) COLLATE RTRIM collision on accounts.
        string rtrimRoot = Path.Combine(_temp, "rel-rtrim");
        Directory.CreateDirectory(rtrimRoot);
        string rc = Path.Combine(rtrimRoot, "characters.db");
        string ra = Path.Combine(rtrimRoot, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(ra))
        {
            Exec(db, UpdatesDdl + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE RTRIM,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;");
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta ") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
        }
        using (var db = OpenRaw(rc))
            Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
        var rv = AccountStore.Run(rc, rtrimRoot, new("List", "", ""), ra);
        var rAlpha = rv.Accounts.Single(a => a.Id == alphaId);
        var rErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(rc, rtrimRoot, new("Rename", alphaId, rAlpha.Revision, Name: "Beta"), ra));
        Assert.Contains("already in use", rErr.Message);

        // (b) Rename adopts guild:gAmMa (Hardcore) and Start-Empty Duplicate adopts retained Gamma stash/village.
        string nsRoot = Path.Combine(_temp, "rel-dest-ns");
        Directory.CreateDirectory(nsRoot);
        WriteSourcePasswordContract(nsRoot);
        string nc = Path.Combine(nsRoot, "characters.db");
        string na = Path.Combine(nsRoot, "auth.db");
        string nAlphaId = Guid.NewGuid().ToString("D");
        string nCharId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(na))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", nAlphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = nAlphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(nc))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO stash_saves(account,last_tab,next_item_id,gold) VALUES('guild:gAmMa (Hardcore)',0,1,777);" +
                "INSERT INTO village_towns VALUES('Gamma','Standard',555);");
        }
        var nv = AccountStore.Run(nc, nsRoot, new("List", "", ""), na);
        var nAlpha = nv.Accounts.Single(a => a.Id == nAlphaId);
        var renErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(nc, nsRoot, new("Rename", nAlphaId, nAlpha.Revision, Name: "Gamma"), na));
        Assert.Contains("retained stash", renErr.Message);
        var dupEmptyErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(nc, nsRoot, new("Duplicate", nAlphaId, nAlpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: false, IncludeStash: false), na));
        Assert.Contains("retained stash", dupEmptyErr.Message);

        // Independent village-only retained data check (no blocking stash row for Gamma).
        using (var db = OpenRaw(nc))
            Exec(db, "DELETE FROM stash_saves WHERE account='guild:gAmMa (Hardcore)';");
        nv = AccountStore.Run(nc, nsRoot, new("List", "", ""), na);
        nAlpha = nv.Accounts.Single(a => a.Id == nAlphaId);
        var vilEmptyErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(nc, nsRoot, new("Duplicate", nAlphaId, nAlpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: false, IncludeStash: false), na));
        Assert.Contains("retained village", vilEmptyErr.Message);

        // COLLATE RTRIM league-stash DISTINCT collapse, Duplicate, case-only Rename, and case-only village check.
        string rtrimLeagueRoot = Path.Combine(_temp, "rel-rtrim-league");
        Directory.CreateDirectory(rtrimLeagueRoot);
        WriteSourcePasswordContract(rtrimLeagueRoot);
        string lc = Path.Combine(rtrimLeagueRoot, "characters.db");
        string la = Path.Combine(rtrimLeagueRoot, "auth.db");
        string lAlphaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(la))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", lAlphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = lAlphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(lc))
        {
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE stash_saves;" +
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                "CREATE INDEX idx_ss_rtrim ON stash_saves(account COLLATE RTRIM);" +
                "INSERT INTO stash_saves VALUES(1,'Alpha (Hardcore)',0,1,10),(2,'Gamma (Hardcore) ',0,1,999),(3,'Gamma (Hardcore)',0,1,888);");
        }
        var lv = AccountStore.Run(lc, rtrimLeagueRoot, new("List", "", ""), la);
        var lAlpha = lv.Accounts.Single(a => a.Id == lAlphaId);
        Assert.Contains("retained stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(lc, rtrimLeagueRoot, new("Duplicate", lAlphaId, lAlpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: false, IncludeStash: true), la)).Message);
        Assert.Contains("retained stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(lc, rtrimLeagueRoot, new("Rename", lAlphaId, lAlpha.Revision, Name: "Gamma"), la)).Message);

        using (var db = OpenRaw(lc))
            Exec(db, "DELETE FROM stash_saves WHERE id IN (2,3); INSERT INTO stash_saves VALUES(4,'ALPHA (Hardcore) ',0,1,777);");
        lv = AccountStore.Run(lc, rtrimLeagueRoot, new("List", "", ""), la);
        Assert.True(lv.Writable);
        lAlpha = lv.Accounts.Single(a => a.Id == lAlphaId);
        Assert.Contains("retained stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(lc, rtrimLeagueRoot, new("Rename", lAlphaId, lAlpha.Revision, Name: "ALPHA"), la)).Message);

        using (var db = OpenRaw(lc))
            Exec(db, "DELETE FROM stash_saves; DROP TABLE village_towns; CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT; INSERT INTO village_towns VALUES('Alpha','Standard',100),('ALPHA ','Standard',555);");
        lv = AccountStore.Run(lc, rtrimLeagueRoot, new("List", "", ""), la);
        Assert.True(lv.Writable);
        lAlpha = lv.Accounts.Single(a => a.Id == lAlphaId);
        Assert.Contains("retained village", Assert.Throws<AccountStoreException>(() => AccountStore.Run(lc, rtrimLeagueRoot, new("Rename", lAlphaId, lAlpha.Revision, Name: "ALPHA"), la)).Message);

        // (c) Duplicate character-name COLLATE NOCASE preflight under COLLATE BINARY.
        using (var db = OpenRaw(nc))
        {
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE account_characters;" +
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;" +
                "INSERT INTO account_characters VALUES('" + nCharId + "','" + nAlphaId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);");
        }
        nv = AccountStore.Run(nc, nsRoot, new("List", "", ""), na);
        nAlpha = nv.Accounts.Single(a => a.Id == nAlphaId);
        var charErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(nc, nsRoot, new("Duplicate", nAlphaId, nAlpha.Revision, Name: "CopyCharCol", Password: "new-password", IncludeCharacters: true, IncludeStash: false, CharacterNames: new() { [nCharId] = "hero" }), na));
        Assert.Contains("character name is already in use", charErr.Message);
    }

    [Fact]
    public void Items_and_meta_outgoing_fks_and_rtrim_save_ownership_guards()
    {
        string root = Path.Combine(_temp, "rel-fk-and-save-owner");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE items;" +
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,owner TEXT REFERENCES account_characters(id) ON DELETE CASCADE,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;");
        Assert.False(AccountStore.Run(chars, root, new("List", "", ""), auth).Writable);

        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE items;" +
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" +
                "DROP TABLE meta;" +
                "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE) STRICT;" +
                "INSERT INTO meta VALUES('accounts_imported','fixture',NULL),('relational_saves','1',NULL);");
        // Already-imported meta with nullable outgoing FK keeps CanRegister=True while Writable=False.
        var mv = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(mv.Writable);
        Assert.True(mv.CanRegister);

        // Relational RTRIM save-ownership disagreement ('hero ' vs 'Hero' vs 'Hero ') marks read-only
        // and displays HasProgress strictly from the declared-collation match.
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE account_characters;" +
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;" +
                "DROP TABLE character_saves;" +
                "CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE RTRIM,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT) STRICT;" +
                "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;" +
                "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(1,'Hero ',NULL,1);" +
                "INSERT INTO account_characters VALUES('" + Guid.NewGuid().ToString("D") + "','" + alphaId + "','hero ',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO account_characters VALUES('" + Guid.NewGuid().ToString("D") + "','" + betaId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);");
        var rv = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(rv.Writable);
        Assert.False(rv.Accounts.Single(a => a.Id == alphaId).Characters.Single().HasProgress);
        Assert.True(rv.Accounts.Single(a => a.Id == betaId).Characters.Single().HasProgress);

        // Non-relational duplicate active save ownership ('Hero' vs 'hero').
        string legPath = Path.Combine(root, "saves.db");
        using (var db = OpenRaw(legPath))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO characters VALUES('Hero','{}');
                """);
            foreach (var (aid, aname, cname) in new[] { (alphaId, "Alpha", "Hero"), (betaId, "Beta", "hero") })
            {
                string cid = Guid.NewGuid().ToString("D");
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
                Exec(db, "INSERT INTO account_characters VALUES($cid,$aid,$cn,'2026-01-01T00:00:00Z',$c)",
                    ("$cid", cid), ("$aid", aid), ("$cn", cname), ("$c", JsonSerializer.Serialize(new
                    {
                        Id = cid, AccountId = aid, Name = cname, Class = 3, Level = 10, League = "Standard",
                        AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
                    })));
            }
        }
        Assert.False(AccountStore.Run(legPath, root, new("List", "", "")).Writable);
    }

    [Fact]
    public void Empty_store_meta_casing_view_keyless_ambiguous_and_unprobed()
    {
        string root = Path.Combine(_temp, "rel-empty-meta-cases");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        using (var db = OpenRaw(auth)) Exec(db, AuthDdl);
        using (var db = OpenRaw(chars)) Exec(db, RelationalCharactersDdl);

        string[] badDdls =
        [
            "CREATE TABLE META(key TEXT PRIMARY KEY) STRICT;",
            "CREATE VIEW meta AS SELECT 1 AS bad;",
            "CREATE TABLE meta(key TEXT COLLATE NOCASE,value TEXT) STRICT; INSERT INTO meta VALUES('ACCOUNTS_IMPORTED',NULL),('accounts_imported','fixture');",
            "CREATE TABLE meta(key TEXT,value TEXT NOT NULL,PRIMARY KEY(key COLLATE CUSTOM_MISSING)) STRICT, WITHOUT ROWID;",
            "CREATE TABLE meta(key TEXT,value TEXT NOT NULL,PRIMARY KEY(key COLLATE CUSTOM_MISSING)) STRICT;",
            "CREATE TABLE meta(key INTEGER PRIMARY KEY,value TEXT NOT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value INTEGER NOT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT UNIQUE,value INTEGER PRIMARY KEY);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL DEFAULT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL DEFAULT (NULL)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL GENERATED ALWAYS AS (NULL) VIRTUAL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key != 'x' COLLATE CUSTOM_MISSING)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_meta_p ON meta(value) WHERE value = 'a' COLLATE CUSTOM_MISSING;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_meta_e ON meta((key = 'a' COLLATE CUSTOM_MISSING));",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_meta_u ON meta(value COLLATE B\u0131NARY);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key != 'x' COLLATE BINARY\u0131)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key != 'x' COLLATE BINARY\u00a0)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key != 'x' COLLATE BINARY\u00e9)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL DEFAULT (/*c*/ NULL)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL DEFAULT (-- c\nNULL)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL DEFAULT (CAST(NULL AS TEXT))) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL DEFAULT (+NULL)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL DEFAULT (NULLIF('a','a'))) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL DEFAULT (1/0)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT 'not-an-int') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT ('abc')) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER GENERATED ALWAYS AS (key) STORED) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,ref INTEGER REFERENCES missing_parent(id)) STRICT;",
            "CREATE TABLE IF NOT EXISTS fk_bad_parent(a INT); CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,x INT REFERENCES fk_bad_parent(a)) STRICT;",
            "CREATE VIRTUAL TABLE meta USING fts5(key, value);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,x TEXT DEFAULT (no_such_fn())) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE TRIGGER tr_meta_block BEFORE INSERT ON meta BEGIN SELECT RAISE(ABORT, 'blocked'); END;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE TRIGGER tr_meta_upper BEFORE INSERT ON META BEGIN SELECT RAISE(ABORT, 'blocked'); END;",
            "CREATE TABLE \"META\"(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE TRIGGER tr_meta_lower BEFORE INSERT ON meta BEGIN SELECT RAISE(ABORT, 'blocked'); END;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(my_fn(key))) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(0)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key <> 'accounts_imported')) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER DEFAULT 'abc') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT DEFAULT (json('{'))) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT 9223372036854775808) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT -0x8000000000000000) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT 0x10000000000000000) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT " + new string('9', 4301) + ") STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,\ufeffCHECK(0)) STRICT;",
            "CREATE TABLE meta(key TEXT UNIQUE,value INTEGER PRIMARY KEY DESC,extra INTEGER UNIQUE ON CONFLICT REPLACE DEFAULT 0);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,UNIQUE(key COLLATE RTRIM) ON CONFLICT REPLACE);",
            "CREATE TABLE meta(key TEXT,value TEXT,PRIMARY KEY(key COLLATE RTRIM));",
            "CREATE TABLE meta(key TEXT COLLATE BINARY,value TEXT NOT NULL,UNIQUE(key COLLATE RTRIM));",
            "CREATE TABLE meta(key TEXT COLLATE BINARY,value TEXT NOT NULL,UNIQUE(key COLLATE NOCASE));",
            "CREATE TABLE meta(key TEXT,value TEXT,extra TEXT UNIQUE,UNIQUE(key COLLATE RTRIM));",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT UNIQUE ON CONFLICT REPLACE DEFAULT 'x');",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT -9223372036854775809) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT -9223372036854775808.0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT '-9223372036854775808.0') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT '-9223372036854775900.0') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT 9223372036854775807.0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT 0.99999999999999994449) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT -0.0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT '-0.0') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT -1e-400) STRICT;",
        ];
        static void DropMeta(SqliteConnection db)
        {
            var objs = new List<(string Kind, string Name)>();
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT type, name FROM sqlite_master WHERE lower(name)='meta'";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                    objs.Add((string.Equals(r.GetString(0), "view", StringComparison.Ordinal) ? "VIEW" : "TABLE", r.GetString(1)));
            }
            foreach (var (kind, name) in objs)
                Exec(db, $"DROP {kind} \"{name}\"");
            Exec(db, "DROP TABLE IF EXISTS fk_bad_parent;");
        }
        foreach (string ddl in badDdls)
        {
            using (var db = OpenRaw(chars))
            {
                if (ddl.Contains("CUSTOM_MISSING", StringComparison.Ordinal))
                    db.CreateCollation("CUSTOM_MISSING", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
                if (ddl.Contains("B\u0131NARY", StringComparison.Ordinal))
                    db.CreateCollation("B\u0131NARY", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
                if (ddl.Contains("BINARY\u0131", StringComparison.Ordinal))
                    db.CreateCollation("BINARY\u0131", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
                if (ddl.Contains("BINARY\u00a0", StringComparison.Ordinal))
                    db.CreateCollation("BINARY\u00a0", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
                if (ddl.Contains("BINARY\u00e9", StringComparison.Ordinal))
                    db.CreateCollation("BINARY\u00e9", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
                if (ddl.Contains("no_such_fn", StringComparison.Ordinal))
                    db.CreateFunction("no_such_fn", () => "x");
                if (ddl.Contains("my_fn", StringComparison.Ordinal))
                    db.CreateFunction("my_fn", (string _) => 1);
                DropMeta(db);
                Exec(db, ddl);
            }
            var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
            Assert.False(view.Writable);
            Assert.False(view.CanRegister);
            using (var db = AccountStore.OpenSaves(chars, auth, write: false))
            {
                var (_, sinfo) = AccountStore.InspectSchema(db, checkImport: false);
                Assert.False(AccountStore.CanRegisterAccounts(db, [], false, sinfo));
            }
        }

        using (var db = OpenRaw(chars))
        {
            DropMeta(db);
            Exec(db, "CREATE TABLE meta(Key TEXT PRIMARY KEY,Value TEXT NOT NULL) STRICT; INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
        }
        var validCaseView = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(validCaseView.CanRegister);

        string[] goodDdls =
        [
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT 0x8000000000000000) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT 0xFFFFFFFFFFFFFFFF) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT DEFAULT 0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER DEFAULT '1') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra REAL DEFAULT '3.5') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER UNIQUE DEFAULT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT UNIQUE) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT -9223372036854775808) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT '-9223372036854775808') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT -0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT '-0') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY ON CONFLICT REPLACE,value TEXT NOT NULL);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL ON CONFLICT REPLACE DEFAULT 'x');",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT UNIQUE ON CONFLICT REPLACE DEFAULT NULL);",
            "CREATE TABLE meta(key TEXT COLLATE NOCASE,value TEXT NOT NULL,PRIMARY KEY(key COLLATE NOCASE));",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra INTEGER NOT NULL DEFAULT 1e" + new string('0', 4301) + ") STRICT;",
        ];
        foreach (string ddl in goodDdls)
        {
            using (var db = OpenRaw(chars))
            {
                DropMeta(db);
                Exec(db, ddl);
            }
            var gv = AccountStore.Run(chars, root, new("List", "", ""), auth);
            Assert.True(gv.CanRegister, ddl);
        }
    }

    [Theory]
    [InlineData("REPLACE")]
    [InlineData("IGNORE")]
    public void Rename_collision_under_binary_name_and_conflict_policy_is_rejected(string policy)
    {
        string root = Path.Combine(_temp, "rename-col-" + policy);
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, UpdatesDdl + $"CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE BINARY,account TEXT NOT NULL,UNIQUE(name COLLATE NOCASE) ON CONFLICT {policy}) STRICT;");
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
            {
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
        }
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');INSERT INTO stash_saves(account,last_tab,next_item_id,gold) VALUES('Alpha',0,1,10);");
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        var err = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Rename", alphaId, alpha.Revision, Name: "beta"), auth));
        Assert.Contains("already in use", err.Message);
        using (var db = OpenRaw(auth))
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts")));
        using (var db = OpenRaw(chars))
            Assert.Equal("Alpha", Scalar(db, "SELECT account FROM stash_saves"));
    }

    [Theory]
    [InlineData("IGNORE")]
    [InlineData("REPLACE")]
    public void Relational_delete_aborts_on_character_saves_conflict_policy(string policy)
    {
        string root = Path.Combine(_temp, "rel-del-cs-" + policy);
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE character_saves;" +
                $"CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT,UNIQUE(deleted_utc) ON CONFLICT {policy}) STRICT;" +
                "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;");
            foreach (string cname in new[] { "HeroOne", "HeroTwo" })
            {
                Exec(db, "INSERT INTO account_characters VALUES($id,$aid,$n,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                    ("$id", Guid.NewGuid().ToString("D")), ("$aid", alphaId), ("$n", cname));
                Exec(db, "INSERT INTO character_saves(name,deleted_utc,has_inventories) VALUES($n,NULL,1)", ("$n", cname));
            }
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        var err = Assert.Throws<SqliteException>(() =>
            AccountStore.Run(chars, root, new("Delete", alphaId, alpha.Revision, Name: "Alpha"), auth));
        Assert.Contains("UNIQUE constraint failed", err.Message);
        using (var db = OpenRaw(auth))
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts")));
        using (var db = OpenRaw(chars))
        {
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM character_saves WHERE deleted_utc IS NULL")));
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM account_characters")));
        }
    }

    [Fact]
    public void Relational_meta_nocase_relational_saves_with_legacy_rows()
    {
        string root = Path.Combine(_temp, "rel-meta-rel-saves");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO characters VALUES('LegacyHero','{}');" +
                "DROP TABLE meta;" +
                "CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE NOCASE,value TEXT) STRICT;" +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('RELATIONAL_SAVES','1');");
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(view.Writable);
        Assert.True(view.CanRegister);
        using (var db = OpenRaw(chars))
            Exec(db, "UPDATE meta SET value=NULL WHERE key='RELATIONAL_SAVES'");
        var viewNull = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(viewNull.Writable);
        Assert.True(viewNull.CanRegister);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Split_auth_incoming_fk_marks_layout_and_can_register_false(bool relational)
    {
        string root = Path.Combine(_temp, "split-auth-fk-" + (relational ? "rel" : "json"));
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl +
                "PRAGMA foreign_keys=OFF; DROP TABLE updates;" +
                "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL REFERENCES accounts(missing_column),state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL) STRICT;");
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            if (relational)
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
            else
                Exec(db, """
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                    CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,PRIMARY KEY(owner,friend)) STRICT;
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                    CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL,state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL) STRICT;
                    INSERT INTO meta VALUES('accounts_imported','fixture');
                    """);
        }
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.False(view.CanRegister);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Metadata_queries_are_not_duplicated_on_read_only_split_lists(bool relational)
    {
        const string updatesVerifiedDdl = "CREATE TABLE updates_verified(name TEXT PRIMARY KEY,path TEXT NOT NULL,size INTEGER NOT NULL,mtime_ticks INTEGER NOT NULL,hash TEXT NOT NULL,verified_utc INTEGER NOT NULL) STRICT;";
        string root = Path.Combine(_temp, "meta-trace-" + (relational ? "rel" : "json"));
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string acctId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl + updatesVerifiedDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", acctId), ("$a", JsonSerializer.Serialize(new
            {
                Id = acctId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
        {
            if (relational)
                Exec(db, RelationalCharactersDdl + updatesVerifiedDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "CREATE TABLE future_unknown(id INTEGER PRIMARY KEY) STRICT;");
            else
                Exec(db, """
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                    CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,PRIMARY KEY(owner,friend)) STRICT;
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                    CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL,state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL) STRICT;
                    """ + updatesVerifiedDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');CREATE TABLE future_unknown(id INTEGER PRIMARY KEY) STRICT;");
        }

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var canRegQueries = new List<string>();
        bool tracingCanReg = false;
        using (var db = AccountStore.OpenSaves(chars, auth, write: false))
        {
            Exec(db, "PRAGMA foreign_keys=ON");
            Exec(db, "BEGIN");
            SQLitePCL.raw.sqlite3_trace(db.Handle, (_, stmt) =>
            {
                if (stmt is null) return;
                string norm = string.Join(' ', stmt.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (tracingCanReg) canRegQueries.Add(norm);
                if (norm.Contains("sqlite_master", StringComparison.Ordinal)
                    || norm.Contains("table_info", StringComparison.Ordinal)
                    || norm.Contains("foreign_key_list", StringComparison.Ordinal)
                    || norm.Contains("table_list", StringComparison.Ordinal)
                    || norm.Contains("table_xinfo", StringComparison.Ordinal)
                    || norm.Contains("index_list", StringComparison.Ordinal)
                    || norm.Contains("index_info", StringComparison.Ordinal)
                    || norm.Contains("index_xinfo", StringComparison.Ordinal)
                    || norm.Contains("accounts_imported", StringComparison.Ordinal))
                {
                    counts[norm] = counts.GetValueOrDefault(norm) + 1;
                }
            }, null);
            try
            {
                var (accounts, writable, schemaInfo) = AccountStore.Snapshot(db);
                Assert.False(writable);
                tracingCanReg = true;
                bool canReg = AccountStore.CanRegisterAccounts(db, accounts, writable, schemaInfo);
                tracingCanReg = false;
                Assert.True(canReg);
            }
            finally
            {
                SQLitePCL.raw.sqlite3_trace(db.Handle, (SQLitePCL.strdelegate_trace?)null, null);
                try { Exec(db, "ROLLBACK"); } catch (SqliteException) { }
            }
        }
        Assert.NotEmpty(counts);
        Assert.Empty(canRegQueries);
        if (relational)
        {
            var idxQueries = counts.Where(kv => kv.Key.Contains("index_list", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(idxQueries);
            foreach (string table in new[] { "character_saves", "stash_saves", "items", "village_reward_items" })
                Assert.Equal(1, idxQueries.Where(kv => kv.Key.Contains($"\"{table}\"", StringComparison.Ordinal) || kv.Key.Contains($"({table})", StringComparison.Ordinal)).Sum(kv => kv.Value));
        }
        Assert.Equal(1, counts.Where(kv => kv.Key.Contains("table_xinfo", StringComparison.Ordinal) && (kv.Key.Contains("\"meta\"", StringComparison.Ordinal) || kv.Key.Contains("(meta)", StringComparison.Ordinal))).Sum(kv => kv.Value));
        var dups = counts.Where(kv => kv.Value > 1).ToList();
        Assert.Empty(dups);
    }

    [Fact]
    public void Legacy_without_rowid_shadowed_rowid_and_keyless_duplicates()
    {
        string root = Path.Combine(_temp, "legacy-rowid-cases");
        Directory.CreateDirectory(root);
        static void SeedOneAccount(SqliteConnection db, string aid, string cid)
        {
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", aid), ("$a", JsonSerializer.Serialize(new
            {
                Id = aid, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
            Exec(db, "INSERT INTO account_characters VALUES($cid,$aid,'Hero','2026-01-01T00:00:00Z',$c)", ("$cid", cid), ("$aid", aid), ("$c", JsonSerializer.Serialize(new
            {
                Id = cid, AccountId = aid, Name = "Hero", Class = 3, Level = 10, League = "Standard",
                AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
            })));
        }

        // (a) WITHOUT ROWID characters table remains browsable.
        string worDb = Path.Combine(root, "wor.db");
        using (var db = OpenRaw(worDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT, WITHOUT ROWID;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO characters VALUES('Hero','{}');
                """);
            SeedOneAccount(db, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        }
        Assert.True(AccountStore.Run(worDb, root, new("List", "", "")).Accounts.Single().Characters.Single().HasProgress);

        // (b) Generated rowid column shadowing rowid with RTRIM duplicate names marks read-only.
        string genDb = Path.Combine(root, "gen-rowid.db");
        using (var db = OpenRaw(genDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT COLLATE RTRIM,save TEXT NOT NULL,rowid INTEGER GENERATED ALWAYS AS (0) VIRTUAL,PRIMARY KEY(name COLLATE BINARY)) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO characters(name,save) VALUES('Hero','{}'),('Hero ','{}');
                """);
            SeedOneAccount(db, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        }
        Assert.False(AccountStore.Run(genDb, root, new("List", "", "")).Writable);

        // (c) Browse-only characters table with non-integer rowid TEXT column lists cleanly (no FormatException).
        string textDb = Path.Combine(root, "text-rowid.db");
        using (var db = OpenRaw(textDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL,rowid TEXT NOT NULL DEFAULT 'not-an-int') STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO characters VALUES('Hero','{}','not-an-int');
                """);
            SeedOneAccount(db, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        }
        var textView = AccountStore.Run(textDb, root, new("List", "", ""));
        Assert.False(textView.Writable);
        Assert.True(textView.Accounts.Single().Characters.Single().HasProgress);

        // (d) Keyless characters table with identical duplicate name rows marks read-only.
        string dupDb = Path.Combine(root, "keyless-dup.db");
        using (var db = OpenRaw(dupDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO characters VALUES('Hero','{}'),('Hero','{}');
                """);
            SeedOneAccount(db, Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D"));
        }
        Assert.False(AccountStore.Run(dupDb, root, new("List", "", "")).Writable);
    }

    [Fact]
    public void Relational_fk_actions_and_stash_account_characters_outgoing_fks()
    {
        string root = Path.Combine(_temp, "rel-fk-actions");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO account_characters VALUES('" + charId + "','" + alphaId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(1,'Hero',NULL,1);" +
                "INSERT INTO stash_saves(id,account,last_tab,next_item_id,gold) VALUES(1,'Alpha',0,1,10);" +
                "DROP TABLE items;" +
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id) ON DELETE CASCADE,ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" +
                "INSERT INTO items VALUES(100,NULL,1,0,'placed',NULL,0,100);" +
                "INSERT INTO items VALUES(200,1,NULL,1,'socketed',100,0,101);");
        var v1 = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(v1.Writable);
        Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Delete", alphaId, v1.Accounts.Single().Revision, Name: "Alpha"), auth));
        using (var db = OpenRaw(chars))
            Assert.Equal(1L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM items WHERE id=200")));

        // Composite FK on items (isolated from endpoint allowlist using (character, character)).
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE items;" +
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER,stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,FOREIGN KEY(character,character) REFERENCES character_saves(id,id),CHECK((character IS NULL)<>(stash IS NULL))) STRICT;");
        Assert.False(AccountStore.Run(chars, root, new("List", "", ""), auth).Writable);

        // items.parent ON UPDATE CASCADE marks read-only.
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE items;" +
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id) ON UPDATE CASCADE,ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;");
        Assert.False(AccountStore.Run(chars, root, new("List", "", ""), auth).Writable);

        // Known child extra FK (stash_tab_headers.other_stash / item_mods.other_item) ON DELETE CASCADE.
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE items;" +
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" +
                "DROP TABLE stash_tab_headers;" +
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,other_stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE,PRIMARY KEY(stash,tab)) STRICT;");
        Assert.False(AccountStore.Run(chars, root, new("List", "", ""), auth).Writable);
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE stash_tab_headers;" +
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL DEFAULT '',PRIMARY KEY(stash,tab)) STRICT;" +
                "DROP TABLE item_mods;" +
                "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,other_item INTEGER REFERENCES items(id) ON DELETE CASCADE,PRIMARY KEY(item,ord)) STRICT;");
        Assert.False(AccountStore.Run(chars, root, new("List", "", ""), auth).Writable);
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE item_mods;" +
                "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod_id TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;");

        // Legacy characters.name REFERENCES stashes(account) ON DELETE CASCADE marks read-only.
        string legFkDb = Path.Combine(root, "leg-char-fk.db");
        using (var db = OpenRaw(legFkDb))
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE REFERENCES stashes(account) ON DELETE CASCADE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                """);
        Assert.False(AccountStore.Run(legFkDb, root, new("List", "", "")).Writable);

        // stash_saves outgoing FK ON DELETE CASCADE.
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE items;" +
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" +
                "DROP TABLE stash_saves;" +
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,owner TEXT REFERENCES account_characters(id) ON DELETE CASCADE) STRICT;");
        Assert.False(AccountStore.Run(chars, root, new("List", "", ""), auth).Writable);

        // account_characters outgoing FK ON DELETE CASCADE.
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF; DROP TABLE stash_saves;" +
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0) STRICT;" +
                "DROP TABLE account_characters;" +
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER,stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE) STRICT;");
        Assert.False(AccountStore.Run(chars, root, new("List", "", ""), auth).Writable);
    }

    [Fact]
    public void Duplicate_shared_ownership_rolls_back()
    {
        string root = Path.Combine(_temp, "dup-rtrim-owner");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        string alphaChar = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE account_characters;" +
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;" +
                "DROP TABLE character_saves;" +
                "CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE RTRIM,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT) STRICT;" +
                "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;" +
                "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(1,'AlphaHero',NULL,1);" +
                "INSERT INTO account_characters VALUES('" + alphaChar + "','" + alphaId + "','AlphaHero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO account_characters VALUES('" + Guid.NewGuid().ToString("D") + "','" + betaId + "','Hero ',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);");
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(view.Writable, view.Notice);
        var alpha = view.Accounts.Single(a => a.Id == alphaId);
        var err = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root,
            new("Duplicate", alphaId, alpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: true, IncludeStash: false, CharacterNames: new() { [alphaChar] = "Hero" }), auth));
        Assert.Contains("already in use", err.Message);
        using (var db = OpenRaw(auth))
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts WHERE name='Gamma'")));
        using (var db = OpenRaw(chars))
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM character_saves WHERE name='Hero'")));

        // Unsaved source character duplicated to 'Hero' when Beta owns unsaved 'Hero ' must ALSO be refused.
        using (var db = OpenRaw(chars))
            Exec(db, "DELETE FROM character_saves;");
        var viewUnsaved = AccountStore.Run(chars, root, new("List", "", ""), auth);
        var alphaUnsaved = viewUnsaved.Accounts.Single(a => a.Id == alphaId);
        Assert.Contains("already in use", Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root,
            new("Duplicate", alphaId, alphaUnsaved.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: true, IncludeStash: false, CharacterNames: new() { [alphaChar] = "Hero" }), auth)).Message);

        // Legacy unsaved character duplicated to 'Hero' when Beta owns unsaved 'Hero ' under BINARY + RTRIM.
        string legDb = Path.Combine(root, "legacy-unsaved.db");
        using (var db = OpenRaw(legDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE RTRIM,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                """);
            foreach (var (aid, aname) in new[] { (alphaId, "Alpha"), (betaId, "Beta") })
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", aid), ("$n", aname), ("$a", JsonSerializer.Serialize(new
                {
                    Id = aid, Name = aname, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            foreach (var (cid, aid, cname) in new[] { (alphaChar, alphaId, "AlphaHero"), (Guid.NewGuid().ToString("D"), betaId, "Hero ") })
                Exec(db, "INSERT INTO account_characters VALUES($cid,$aid,$cn,'2026-01-01T00:00:00Z',$c)",
                    ("$cid", cid), ("$aid", aid), ("$cn", cname), ("$c", JsonSerializer.Serialize(new
                    {
                        Id = cid, AccountId = aid, Name = cname, Class = 3, Level = 10, League = "Standard",
                        AreaId = "1_1_1", CreatedUtc = "2026-01-01T00:00:00Z", LastPlayedUtc = "2026-01-02T00:00:00Z",
                    })));
        }
        var lv = AccountStore.Run(legDb, root, new("List", "", ""));
        var alphaL = lv.Accounts.Single(a => a.Id == alphaId);
        Assert.Contains("already in use", Assert.Throws<AccountStoreException>(() => AccountStore.Run(legDb, root,
            new("Duplicate", alphaId, alphaL.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: true, IncludeStash: false, CharacterNames: new() { [alphaChar] = "Hero" }))).Message);
    }

    [Fact]
    public void Rewritten_source_stash_key_collisions_rejected()
    {
        string root = Path.Combine(_temp, "stash-selfcol");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE stash_saves;" +
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE BINARY,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                "INSERT INTO stash_saves VALUES(1,'Alpha (Hardcore)',0,1,10),(2,'ALPHA (Hardcore)',0,1,20);");
        var rv = AccountStore.Run(chars, root, new("List", "", ""), auth);
        var rAlpha = rv.Accounts.Single();
        Assert.Contains("Multiple source stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Rename", alphaId, rAlpha.Revision, Name: "Gamma"), auth)).Message);
        Assert.Contains("Multiple source stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Duplicate", alphaId, rAlpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: false, IncludeStash: true), auth)).Message);

        foreach (string tbl in new[] { "stashes", "stash_tabs" })
        {
            string legDb = Path.Combine(root, "leg-" + tbl + ".db");
            using (var db = OpenRaw(legDb))
            {
                Exec(db, """
                    CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE BINARY,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE BINARY,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                    INSERT INTO meta VALUES('accounts_imported','fixture');
                    """);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
                {
                    Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
                Exec(db, tbl == "stashes"
                    ? "INSERT INTO stashes VALUES('Alpha (Hardcore)','{}'),('ALPHA (Hardcore)','{}')"
                    : "INSERT INTO stash_tabs VALUES('Alpha (Hardcore)',0,'[]'),('ALPHA (Hardcore)',1,'[]')");
            }
            var lv = AccountStore.Run(legDb, root, new("List", "", ""));
            var lAlpha = lv.Accounts.Single();
            Assert.Contains("Multiple source stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(legDb, root, new("Rename", alphaId, lAlpha.Revision, Name: "Gamma"))).Message);
            Assert.Contains("Multiple source stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(legDb, root, new("Duplicate", alphaId, lAlpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: false, IncludeStash: true))).Message);
        }

        // Legacy BINARY cross-collection header ('Alpha (Hardcore)') + unmatched tab ('ALPHA (Hardcore)') rejected.
        string crossDb = Path.Combine(root, "leg-cross.db");
        using (var db = OpenRaw(crossDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE BINARY,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE BINARY,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('Alpha (Hardcore)','{}');
                INSERT INTO stash_tabs VALUES('ALPHA (Hardcore)',0,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        var cvCross = AccountStore.Run(crossDb, root, new("List", "", ""));
        var cAlpha = cvCross.Accounts.Single();
        Assert.Contains("Multiple source stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(crossDb, root, new("Rename", alphaId, cAlpha.Revision, Name: "Gamma"))).Message);
        Assert.Contains("Multiple source stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(crossDb, root, new("Duplicate", alphaId, cAlpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: false, IncludeStash: true))).Message);

        // Valid stock NOCASE stash_tabs ('Alpha',0) + ('ALPHA',1) with header ('Alpha') succeeds on Rename & Duplicate.
        string okDb = Path.Combine(root, "leg-nocase-ok.db");
        using (var db = OpenRaw(okDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('Alpha','{}');
                INSERT INTO stash_tabs VALUES('Alpha',0,'[]'),('ALPHA',1,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        var ov = AccountStore.Run(okDb, root, new("List", "", ""));
        var oAlpha = ov.Accounts.Single();
        var dupOk = AccountStore.Run(okDb, root, new("Duplicate", alphaId, oAlpha.Revision, Name: "Beta", Password: "new-password", IncludeCharacters: false, IncludeStash: true));
        oAlpha = dupOk.Accounts.Single(a => a.Id == alphaId);
        AccountStore.Run(okDb, root, new("Rename", alphaId, oAlpha.Revision, Name: "Gamma"));
        using (var db = OpenRaw(okDb))
        {
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM stash_tabs WHERE account='Gamma'")));
            Assert.Equal(2L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM stash_tabs WHERE account='Beta'")));
        }
    }

    [Fact]
    public void Ambiguous_relational_saves_empty_legacy_and_meta_post_import_registration()
    {
        string root = Path.Combine(_temp, "rel-ambig-empty-legacy");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, RelationalCharactersDdl +
                "DROP TABLE meta;" +
                "CREATE TABLE meta(key TEXT NOT NULL COLLATE NOCASE,value TEXT,UNIQUE(key COLLATE BINARY)) STRICT;" +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('RELATIONAL_SAVES',NULL),('Relational_Saves','1');");
        var view = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(view.Writable);
        Assert.True(view.CanRegister);
        using (var db = AccountStore.OpenSaves(chars, auth, write: false))
        {
            var (_, sinfo) = AccountStore.InspectSchema(db, checkImport: false);
            Assert.True(AccountStore.CanRegisterAccounts(db, [], false, sinfo));
        }

        // Already-imported extra NOT NULL column keeps CanRegister=True, Writable=False.
        using (var db = OpenRaw(chars))
            Exec(db, "DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL) STRICT; INSERT INTO meta VALUES('accounts_imported','fixture','ok'),('relational_saves','1','ok');");
        var viewExtra = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(viewExtra.Writable);
        Assert.True(viewExtra.CanRegister);

        // Populated meta with CHECK/partial/expression/BıNARY/BINARYı custom collation marks Writable=False
        // while preserving CanRegister=True per docs/runtime-contract.md (valid text accounts_imported marker).
        string[] customDdls =
        [
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key != 'x' COLLATE CUSTOM_MISSING)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key != 'x' COLLATE BINARY\u0131)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_mp ON meta(value) WHERE value = 'a' COLLATE CUSTOM_MISSING;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_me ON meta((key = 'a' COLLATE CUSTOM_MISSING));",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_mu ON meta(value COLLATE B\u0131NARY);",
        ];
        foreach (string ddl in customDdls)
        {
            using (var db = OpenRaw(chars))
            {
                db.CreateCollation("CUSTOM_MISSING", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
                db.CreateCollation("B\u0131NARY", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
                db.CreateCollation("BINARY\u0131", (a, b) => string.Compare(a, b, StringComparison.Ordinal));
                Exec(db, "DROP TABLE meta;" + ddl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
            }
            var cv = AccountStore.Run(chars, root, new("List", "", ""), auth);
            Assert.False(cv.Writable);
            Assert.True(cv.CanRegister);
        }

        // Valid non-ASCII column 'écollate', composite PK (value, key), and INTEGER PRIMARY KEY DESC stay Writable=True, CanRegister=True.
        foreach (var (ddl, ins) in new[]
        {
            ("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,\u00e9collate TEXT) STRICT;",
             "INSERT INTO meta(key,value) VALUES('accounts_imported','fixture'),('relational_saves','1');"),
            ("CREATE TABLE meta(key TEXT UNIQUE,value INTEGER,PRIMARY KEY(value,key));",
             "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"),
            ("CREATE TABLE meta(key TEXT UNIQUE,value INTEGER PRIMARY KEY DESC);",
             "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"),
        })
        {
            using (var db = OpenRaw(chars))
                Exec(db, "DROP TABLE meta;" + ddl + ins);
            var okv = AccountStore.Run(chars, root, new("List", "", ""), auth);
            Assert.True(okv.Writable, okv.Notice);
            Assert.True(okv.CanRegister);
        }

        // meta trigger and CHECK(my_fn(key)) both report Writable=False, CanRegister=True on List
        // and return clean AccountStoreException on Rename instead of SqliteException.
        foreach (var (ddl, postDdl) in new[]
        {
            ("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;",
             "CREATE TRIGGER tr_m AFTER INSERT ON meta BEGIN INSERT INTO ghost_table VALUES(NEW.key); END;"),
            ("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(my_fn(key))) STRICT;", ""),
        })
        {
            using (var db = OpenRaw(chars))
            {
                db.CreateFunction("my_fn", (string _) => 1);
                Exec(db, "DROP TABLE meta;" + ddl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" + postDdl);
            }
            var rv = AccountStore.Run(chars, root, new("List", "", ""), auth);
            var rAlpha = rv.Accounts.Single();
            Assert.False(rv.Writable);
            Assert.True(rv.CanRegister);
            var ex = Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Rename", alphaId, rAlpha.Revision, Name: "Gamma"), auth));
            Assert.Contains("disabled", ex.Message);
        }
    }

    [Fact]
    public void Trailing_space_only_stash_namespace_isolation()
    {
        string root = Path.Combine(_temp, "trail-only-ns");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(chars))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE stash_saves;" +
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10),(2,'Gamma (Hardcore) ',0,1,999);");
        var rv = AccountStore.Run(chars, root, new("List", "", ""), auth);
        var rAlpha = rv.Accounts.Single();
        Assert.Contains("retained stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Duplicate", alphaId, rAlpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: false, IncludeStash: false), auth)).Message);
        Assert.Contains("retained stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(chars, root, new("Rename", alphaId, rAlpha.Revision, Name: "Gamma"), auth)).Message);

        foreach (string tbl in new[] { "stashes", "stash_tabs" })
        {
            string legDb = Path.Combine(root, "leg-" + tbl + ".db");
            using (var db = OpenRaw(legDb))
            {
                Exec(db, """
                    CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE RTRIM,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE RTRIM,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                    INSERT INTO meta VALUES('accounts_imported','fixture');
                    """);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
                {
                    Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
                Exec(db, tbl == "stashes"
                    ? "INSERT INTO stashes VALUES('Alpha','{}'),('Gamma (Hardcore) ','{}')"
                    : "INSERT INTO stash_tabs VALUES('Alpha',0,'[]'),('Gamma (Hardcore) ',0,'[]')");
            }
            var lv = AccountStore.Run(legDb, root, new("List", "", ""));
            var lAlpha = lv.Accounts.Single();
            Assert.Contains("retained stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(legDb, root, new("Duplicate", alphaId, lAlpha.Revision, Name: "Gamma", Password: "new-password", IncludeCharacters: false, IncludeStash: false))).Message);
            Assert.Contains("retained stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(legDb, root, new("Rename", alphaId, lAlpha.Revision, Name: "Gamma"))).Message);
        }
    }

    [Fact]
    public void Round14_affinity_stash_association_tab_validation_friends_fk_and_rollback()
    {
        string root = Path.Combine(_temp, "round14-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string alphaId = Guid.NewGuid().ToString("D");
        string charId = Guid.NewGuid().ToString("D");

        // (a) character_saves.name INTEGER (non-TEXT affinity) marks relational layout read-only.
        string csIntDir = Path.Combine(root, "cs-int");
        Directory.CreateDirectory(csIntDir);
        string c1 = Path.Combine(csIntDir, "characters.db");
        string a1 = Path.Combine(csIntDir, "auth.db");
        using (var db = OpenRaw(a1))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(c1))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE character_saves;" +
                "CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name INTEGER NOT NULL,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT);");
        Assert.False(AccountStore.Run(c1, root, new("List", "", ""), a1).Writable);

        // (b) account_friends outgoing FK ON DELETE CASCADE marks relational layout read-only.
        string afDir = Path.Combine(root, "af-fk");
        Directory.CreateDirectory(afDir);
        string c2 = Path.Combine(afDir, "characters.db");
        string a2 = Path.Combine(afDir, "auth.db");
        using (var db = OpenRaw(a2))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(c2))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE IF EXISTS account_friends;" +
                "CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,related_stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE,PRIMARY KEY(owner,friend)) STRICT;");
        Assert.False(AccountStore.Run(c2, root, new("List", "", ""), a2).Writable);

        // (c) Legacy RTRIM stash_tabs: header 'Alpha' + tab 'Alpha ' marks read-only so tab isn't orphaned.
        string rtrimAssocDb = Path.Combine(root, "rtrim-assoc.db");
        using (var db = OpenRaw(rtrimAssocDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE RTRIM,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('Alpha','{}');
                INSERT INTO stash_tabs VALUES('Alpha ',0,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        Assert.False(AccountStore.Run(rtrimAssocDb, root, new("List", "", "")).Writable);

        // (d) Legacy mixed-collation BINARY header 'Alpha' + NOCASE tab 'ALPHA' succeeds on Rename.
        string mixedDb = Path.Combine(root, "mixed-coll.db");
        using (var db = OpenRaw(mixedDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE BINARY,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('Alpha','{}');
                INSERT INTO stash_tabs VALUES('ALPHA',0,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        var mv = AccountStore.Run(mixedDb, root, new("List", "", ""));
        var dv = AccountStore.Run(mixedDb, root, new("Duplicate", alphaId, mv.Accounts.Single().Revision, Name: "Beta", Password: "new-password", IncludeCharacters: false, IncludeStash: true));
        var mAlpha = dv.Accounts.Single(a => a.Id == alphaId);
        AccountStore.Run(mixedDb, root, new("Rename", alphaId, mAlpha.Revision, Name: "Gamma"));
        using (var db = OpenRaw(mixedDb))
        {
            var accts = new List<string>();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT account FROM stash_tabs ORDER BY account";
            using var r = cmd.ExecuteReader();
            while (r.Read()) accts.Add(r.GetString(0));
            Assert.Equal(["Beta", "Gamma"], accts);
        }

        // (e) Legacy malformed stash_tabs.tab values ('bad', NULL, 1.5, BLOB) raise AccountStoreException cleanly.
        foreach (string badTabSql in new[] { "'bad'", "NULL", "1.5", "X'01'" })
        {
            string badTabDb = Path.Combine(root, "bad-tab-" + badTabSql.Replace("'", "").Replace(".", "_") + ".db");
            using (var db = OpenRaw(badTabDb))
            {
                Exec(db, $"""
                    CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL);
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL);
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL);
                    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL);
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER,items TEXT NOT NULL,PRIMARY KEY(account,tab));
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL);
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);
                    INSERT INTO meta VALUES('accounts_imported','fixture');
                    INSERT INTO stash_tabs VALUES('Alpha',{badTabSql},'[]');
                    """);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
                {
                    Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
                })));
            }
            var err = Assert.Throws<AccountStoreException>(() => AccountStore.Run(badTabDb, root, new("List", "", "")));
            Assert.Contains("not an integer", err.Message);
        }

        // (f) Independent late cross-DB failure rollback: auth.db & characters.db are both modified
        // before CloneItems encounters an item parent cycle, and BOTH roll back cleanly.
        string rbDir = Path.Combine(root, "late-rollback");
        Directory.CreateDirectory(rbDir);
        string rc = Path.Combine(rbDir, "characters.db");
        string ra = Path.Combine(rbDir, "auth.db");
        using (var db = OpenRaw(ra))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", JsonSerializer.Serialize(new
            {
                Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
            })));
        }
        using (var db = OpenRaw(rc))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO account_characters VALUES('" + charId + "','" + alphaId + "','Hero',3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL);" +
                "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(1,'Hero',NULL,1);" +
                "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(9001,1,NULL,1,'socketed',9002,0,100);" +
                "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(9002,1,NULL,1,'socketed',9001,1,100);");
        var rbView = AccountStore.Run(rc, root, new("List", "", ""), ra);
        var rbAlpha = rbView.Accounts.Single();
        var rbErr = Assert.Throws<AccountStoreException>(() => AccountStore.Run(rc, root,
            new("Duplicate", alphaId, rbAlpha.Revision, Name: "LateFail", Password: "new-password", IncludeCharacters: true, IncludeStash: true, CharacterNames: new() { [charId] = "LateHero" }), ra));
        Assert.Contains("cycle", rbErr.Message);
        using (var db = OpenRaw(ra))
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM accounts WHERE name='LateFail'")));
        using (var db = OpenRaw(rc))
        {
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM account_characters WHERE name='LateHero'")));
            Assert.Equal(0L, Convert.ToInt64(Scalar(db, "SELECT count(*) FROM character_saves WHERE name='LateHero'")));
        }
    }

    [Fact]
    public void Round15_strict_hex_rtrim_fk_and_tab_range()
    {
        string root = Path.Combine(_temp, "round15-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string alphaId = Guid.NewGuid().ToString("D");
        static string AcctJson(string id, string name) => JsonSerializer.Serialize(new
        {
            Id = id, Name = name, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
        });

        // (a) Legacy RTRIM unowned header 'Alpha ' + owned tab 'Alpha' -> Writable=false.
        string legHDb = Path.Combine(root, "leg-rtrim-h.db");
        using (var db = OpenRaw(legHDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE RTRIM,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('Alpha ','{}');
                INSERT INTO stash_tabs VALUES('Alpha',0,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        Assert.False(AccountStore.Run(legHDb, root, new("List", "", "")).Writable);

        // (b) Legacy RTRIM symmetric tab-only check: composite PK satisfies shape (control Writable=true),
        // adding unowned tab 'Alpha ' flips Writable=false.
        string legTDb = Path.Combine(root, "leg-rtrim-t.db");
        using (var db = OpenRaw(legTDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE RTRIM,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account COLLATE BINARY,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stash_tabs VALUES('Alpha',0,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        Assert.True(AccountStore.Run(legTDb, root, new("List", "", "")).Writable);
        using (var db = OpenRaw(legTDb))
            Exec(db, "INSERT INTO stash_tabs VALUES('Alpha ',1,'[]');");
        Assert.False(AccountStore.Run(legTDb, root, new("List", "", "")).Writable);

        // (c) Relational stash_saves unowned trailing-space key ('Alpha (Standard) ') with account 'Alpha' -> Writable=false.
        string relRtrimDir = Path.Combine(root, "rel-rtrim");
        Directory.CreateDirectory(relRtrimDir);
        string cR = Path.Combine(relRtrimDir, "characters.db");
        string aR = Path.Combine(relRtrimDir, "auth.db");
        using (var db = OpenRaw(aR))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        using (var db = OpenRaw(cR))
            Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE stash_saves;" +
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                "INSERT INTO stash_saves VALUES(1,'Alpha (Standard)',0,1,10),(2,'Alpha (Standard) ',0,1,20);");
        Assert.False(AccountStore.Run(cR, root, new("List", "", ""), aR).Writable);

        // (d) Legacy stash_tabs.tab Int32 overflow (2147483648) raises AccountStoreException 'not an integer'.
        string ovfDb = Path.Combine(root, "tab-ovf.db");
        using (var db = OpenRaw(ovfDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stash_tabs VALUES('Alpha',2147483648,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        Assert.Contains("not an integer", Assert.Throws<AccountStoreException>(() => AccountStore.Run(ovfDb, root, new("List", "", ""))).Message);

        // (e) Relational outgoing FKs on known non-FK tables + auth.updates -> Writable=false.
        foreach (var (tbl, ddl) in new[]
        {
            ("account_characters_json", "CREATE TABLE account_characters_json(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL,ref INTEGER REFERENCES character_saves(id)) STRICT;"),
            ("characters", "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL,ref INTEGER REFERENCES character_saves(id)) STRICT;"),
            ("deleted_characters", "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL,ref INTEGER REFERENCES character_saves(id)) STRICT;"),
            ("stashes", "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL,ref INTEGER REFERENCES stash_saves(id)) STRICT;"),
            ("stash_tabs", "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,ref INTEGER REFERENCES stash_saves(id),PRIMARY KEY(account,tab)) STRICT;"),
        })
        {
            string d = Path.Combine(root, "rel-fk-" + tbl);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, "PRAGMA foreign_keys=OFF;" + RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    $"DROP TABLE IF EXISTS {tbl};" + ddl);
            Assert.False(AccountStore.Run(c, root, new("List", "", ""), a).Writable, tbl);
        }

        // Stock 5-column auth.updates with non-accounts FK disables BOTH Writable and CanRegister
        // in relational AND legacy split modes.
        foreach (var (mode, charsDdl) in new[]
        {
            ("relational", RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"),
            ("legacy_split", SplitJsonCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture');"),
        })
        {
            string updDir = Path.Combine(root, "auth-upd-fk-" + mode);
            Directory.CreateDirectory(updDir);
            string cu = Path.Combine(updDir, "characters.db");
            string au = Path.Combine(updDir, "auth.db");
            using (var db = OpenRaw(au))
                Exec(db, "PRAGMA foreign_keys=OFF;" +
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;" +
                    "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL REFERENCES updates(name),state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL DEFAULT 0) STRICT;" +
                    $"INSERT INTO accounts VALUES('{alphaId}','Alpha','{AcctJson(alphaId, "Alpha").Replace("'", "''")}');");
            using (var db = OpenRaw(cu))
                Exec(db, charsDdl);
            var rv = AccountStore.Run(cu, root, new("List", "", ""), au);
            Assert.False(rv.Writable, mode);
            Assert.False(rv.CanRegister, mode);
        }

        // (f) Legacy split account_friends self-cascading FK and stock 5-column updates FK -> Writable=false.
        foreach (var (tbl, ddl) in new[]
        {
            ("account_friends", "CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL REFERENCES account_friends(owner) ON DELETE CASCADE,PRIMARY KEY(owner,friend)) STRICT;"),
            ("updates", "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL REFERENCES updates(name),state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL DEFAULT 0) STRICT;"),
        })
        {
            string d = Path.Combine(root, "leg-split-fk-" + tbl);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, "PRAGMA foreign_keys=OFF;" + SplitJsonCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture');" +
                    $"DROP TABLE IF EXISTS {tbl};" + ddl);
            Assert.False(AccountStore.Run(c, root, new("List", "", ""), a).Writable, tbl);
        }

        // (g) Dynamic child table FK action rules & generated FK column guard.
        foreach (var (name, ddl, expected) in new[]
        {
            ("character_delve", "CREATE TABLE character_delve(save INTEGER PRIMARY KEY REFERENCES character_saves(id) ON DELETE CASCADE,depth INTEGER NOT NULL) STRICT;", true),
            ("character_upd_restrict", "CREATE TABLE character_upd_restrict(save INTEGER PRIMARY KEY REFERENCES character_saves(id) ON UPDATE RESTRICT,depth INTEGER NOT NULL) STRICT;", true),
            ("stash_cascade_bad", "CREATE TABLE stash_cascade_bad(stash INTEGER PRIMARY KEY REFERENCES stash_saves(id) ON DELETE CASCADE,note TEXT NOT NULL) STRICT;", false),
            ("character_gen_fk", "CREATE TABLE character_gen_fk(owner INTEGER PRIMARY KEY,save INTEGER GENERATED ALWAYS AS (owner) STORED REFERENCES character_saves(id)) STRICT;", false),
        })
        {
            string d = Path.Combine(root, "dyn-" + name);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" + ddl);
            Assert.Equal(expected, AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }
    }

    [Fact]
    public void Round16_header_self_collation_rtrim_fk_affinity_trade_and_village()
    {
        string root = Path.Combine(_temp, "round16-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        static string AcctJson(string id, string name) => JsonSerializer.Serialize(new
        {
            Id = id, Name = name, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
        });

        // (a) Directly owned legacy stashes -> stashes RTRIM collision (no tabs) -> Writable=false & Delete refused.
        string legHhDb = Path.Combine(root, "leg-hh.db");
        using (var db = OpenRaw(legHhDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT NOT NULL COLLATE RTRIM,save TEXT NOT NULL,PRIMARY KEY(account COLLATE BINARY)) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('Alpha','{}'),('Alpha ','{}');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Alpha ")));
        }
        var hhView = AccountStore.Run(legHhDb, root, new("List", "", ""));
        Assert.False(hhView.Writable);
        var hhAlpha = hhView.Accounts.Single(a => a.Id == alphaId);
        Assert.Contains("disabled", Assert.Throws<AccountStoreException>(() => AccountStore.Run(legHhDb, root, new("Delete", alphaId, hhAlpha.Revision, Name: "Alpha"))).Message);

        // (b) Directly owned relational stash_saves -> stash_saves RTRIM collision -> Writable=false.
        string relHhDir = Path.Combine(root, "rel-hh");
        Directory.CreateDirectory(relHhDir);
        string cHh = Path.Combine(relHhDir, "characters.db");
        string aHh = Path.Combine(relHhDir, "auth.db");
        using (var db = OpenRaw(aHh))
        {
            Exec(db, UpdatesDdl + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;");
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Alpha ")));
        }
        using (var db = OpenRaw(cHh))
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE stash_saves;" +
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10),(2,'Alpha ',0,1,20);");
        Assert.False(AccountStore.Run(cHh, root, new("List", "", ""), aHh).Writable);

        // (c) Stock COLLATE NOCASE with accounts 'Alpha' & 'Alpha (Standard)' + unowned 'Alpha (Standard) ' does NOT crash List.
        string ncOkDir = Path.Combine(root, "nocase-ok");
        Directory.CreateDirectory(ncOkDir);
        string cNc = Path.Combine(ncOkDir, "characters.db");
        string aNc = Path.Combine(ncOkDir, "auth.db");
        using (var db = OpenRaw(aNc))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha (Standard)',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Alpha (Standard)")));
        }
        using (var db = OpenRaw(cNc))
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO stash_saves VALUES(1,'Alpha (Standard) ',0,1,10);");
        Assert.True(AccountStore.Run(cNc, root, new("List", "", ""), aNc).Writable);

        string legNcDb = Path.Combine(root, "leg-nocase-ok.db");
        using (var db = OpenRaw(legNcDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('Alpha (Standard) ','{}');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha (Standard)',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Alpha (Standard)")));
        }
        Assert.True(AccountStore.Run(legNcDb, root, new("List", "", "")).Writable);

        // (d) Symmetric trailing-space account 'Beta ' under COLLATE RTRIM catches 'Beta', 'Beta  ', and 'trade:Beta'.
        foreach (string aliasKey in new[] { "Beta", "Beta  ", "trade:Beta" })
        {
            string d = Path.Combine(root, "sym-rtrim-" + aliasKey.Replace(":", "_").Replace(" ", "_"));
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Beta ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Beta ")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;");
                Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,10)", ("$k", aliasKey));
            }
            Assert.False(AccountStore.Run(c, root, new("List", "", ""), a).Writable, aliasKey);
        }

        // (e) Dynamic child table TEXT FK referencing character_saves(id) ON DELETE CASCADE -> Writable=false.
        string textFkDir = Path.Combine(root, "child-text-fk");
        Directory.CreateDirectory(textFkDir);
        string cTf = Path.Combine(textFkDir, "characters.db");
        string aTf = Path.Combine(textFkDir, "auth.db");
        using (var db = OpenRaw(aTf))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        using (var db = OpenRaw(cTf))
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "CREATE TABLE character_delve(save TEXT PRIMARY KEY REFERENCES character_saves(id) ON DELETE CASCADE,depth INTEGER NOT NULL);");
        Assert.False(AccountStore.Run(cTf, root, new("List", "", ""), aTf).Writable);

        // (f) Legacy unmatched header 'Ghost' + matching unmatched tab ('Ghost', 2147483648) -> throws AccountStoreException.
        string ghostDb = Path.Combine(root, "ghost-tab.db");
        using (var db = OpenRaw(ghostDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('Ghost','{}');
                INSERT INTO stash_tabs VALUES('Ghost',2147483648,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        Assert.Contains("not an integer", Assert.Throws<AccountStoreException>(() => AccountStore.Run(ghostDb, root, new("List", "", ""))).Message);

        // (g) Merchant stash 'trade:' prefix: relational Duplicate, Rename, collision refusal, and Delete.
        string trRelDir = Path.Combine(root, "trade-rel");
        Directory.CreateDirectory(trRelDir);
        string cTr = Path.Combine(trRelDir, "characters.db");
        string aTr = Path.Combine(trRelDir, "auth.db");
        using (var db = OpenRaw(aTr))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        using (var db = OpenRaw(cTr))
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50),(2,'trade:Alpha (Hardcore)',0,1,60),(3,'trade:Blocked',0,1,70);");
        var trView = AccountStore.Run(cTr, root, new("List", "", ""), aTr);
        Assert.True(trView.Writable);
        var trAlpha = trView.Accounts.Single();
        Assert.Contains("retained stash", Assert.Throws<AccountStoreException>(() => AccountStore.Run(cTr, root, new("Rename", alphaId, trAlpha.Revision, Name: "Blocked"), aTr)).Message);
        var trDup = AccountStore.Run(cTr, root, new("Duplicate", alphaId, trAlpha.Revision, Name: "Copy", Password: "new-password", IncludeCharacters: false, IncludeStash: true), aTr);
        trAlpha = trDup.Accounts.Single(a => a.Id == alphaId);
        var trRen = AccountStore.Run(cTr, root, new("Rename", alphaId, trAlpha.Revision, Name: "Gamma"), aTr);
        var trGamma = trRen.Accounts.Single(a => a.Id == alphaId);
        using (var db = OpenRaw(cTr))
        {
            var accts = ReadColumn(db, "SELECT account FROM stash_saves");
            Assert.Equal(["trade:Blocked", "trade:Copy", "trade:Copy (Hardcore)", "trade:Gamma", "trade:Gamma (Hardcore)"], accts);
        }
        AccountStore.Run(cTr, root, new("Delete", alphaId, trGamma.Revision, Name: "Gamma"), aTr);
        using (var db = OpenRaw(cTr))
        {
            var accts = ReadColumn(db, "SELECT account FROM stash_saves");
            Assert.Equal(["trade:Blocked", "trade:Copy", "trade:Copy (Hardcore)"], accts);
        }

        // (h) Merchant stash 'trade:' prefix: legacy Duplicate, Rename, and Delete.
        string trLegDb = Path.Combine(root, "trade-leg.db");
        using (var db = OpenRaw(trLegDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('trade:Alpha','{}');
                INSERT INTO stash_tabs VALUES('trade:Alpha',0,'[]');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        var tlv = AccountStore.Run(trLegDb, root, new("List", "", ""));
        var tlAlpha = tlv.Accounts.Single();
        var tlDup = AccountStore.Run(trLegDb, root, new("Duplicate", alphaId, tlAlpha.Revision, Name: "Copy", Password: "new-password", IncludeCharacters: false, IncludeStash: true));
        tlAlpha = tlDup.Accounts.Single(a => a.Id == alphaId);
        var tlRen = AccountStore.Run(trLegDb, root, new("Rename", alphaId, tlAlpha.Revision, Name: "Gamma"));
        var tlGamma = tlRen.Accounts.Single(a => a.Id == alphaId);
        using (var db = OpenRaw(trLegDb))
        {
            Assert.Equal(["trade:Copy", "trade:Gamma"], ReadColumn(db, "SELECT account FROM stashes"));
            Assert.Equal(["trade:Copy", "trade:Gamma"], ReadColumn(db, "SELECT account FROM stash_tabs"));
        }
        AccountStore.Run(trLegDb, root, new("Delete", alphaId, tlGamma.Revision, Name: "Gamma"));
        using (var db = OpenRaw(trLegDb))
            Assert.Equal(["trade:Copy"], ReadColumn(db, "SELECT account FROM stashes"));

        // (i) village_* COLLATE RTRIM trailing-space alias -> Writable=false (NOCASE control -> Writable=true).
        string vDir = Path.Combine(root, "village-rtrim");
        Directory.CreateDirectory(vDir);
        string cV = Path.Combine(vDir, "characters.db");
        string aV = Path.Combine(vDir, "auth.db");
        using (var db = OpenRaw(aV))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        using (var db = OpenRaw(cV))
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "DROP TABLE IF EXISTS village_towns;" +
                "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;" +
                "INSERT INTO village_towns VALUES('Alpha ','Standard',555);");
        Assert.True(AccountStore.Run(cV, root, new("List", "", ""), aV).Writable);
        using (var db = OpenRaw(cV))
            Exec(db, "DROP TABLE village_towns;" +
                "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;" +
                "INSERT INTO village_towns VALUES('Alpha ','Standard',555);");
        Assert.False(AccountStore.Run(cV, root, new("List", "", ""), aV).Writable);

        static List<string> ReadColumn(SqliteConnection db, string sql)
        {
            var list = new List<string>();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            while (r.Read()) list.Add(r.GetString(0));
            list.Sort(StringComparer.Ordinal);
            return list;
        }
    }

    [Fact]
    public void Round17_trade_rev_single_rtrim_league_ambig_nul_meta_and_affinity()
    {
        string root = Path.Combine(_temp, "round17-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        static string AcctJson(string id, string name) => JsonSerializer.Serialize(new
        {
            Id = id, Name = name, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
        });

        // (a) Offline merchant sale mutating stash_module_data or trade items invalidates account revision.
        string trRevDir = Path.Combine(root, "trade-rev");
        Directory.CreateDirectory(trRevDir);
        string cTr = Path.Combine(trRevDir, "characters.db");
        string aTr = Path.Combine(trRevDir, "auth.db");
        using (var db = OpenRaw(aTr))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
        }
        using (var db = OpenRaw(cTr))
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);" +
                "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(stash,key)) STRICT;" +
                "INSERT INTO stash_module_data VALUES(1,'async-trade.earnings.v1','{\"1\":10}');" +
                "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);");
        var v1 = AccountStore.Run(cTr, root, new("List", "", ""), aTr);
        var alpha1 = v1.Accounts.Single();
        using (var db = OpenRaw(cTr))
            Exec(db, "UPDATE stash_module_data SET value='{\"1\":99}' WHERE stash=1 AND key='async-trade.earnings.v1';");
        Assert.Contains("changed after", Assert.Throws<AccountStoreException>(() => AccountStore.Run(cTr, root, new("Delete", alphaId, alpha1.Revision, Name: "Alpha"), aTr)).Message);
        var v2 = AccountStore.Run(cTr, root, new("List", "", ""), aTr);
        var alpha2 = v2.Accounts.Single();
        using (var db = OpenRaw(cTr))
            Exec(db, "DELETE FROM items WHERE id=50;");
        Assert.Contains("changed after", Assert.Throws<AccountStoreException>(() => AccountStore.Run(cTr, root, new("Rename", alphaId, alpha2.Revision, Name: "Gamma"), aTr)).Message);

        // (b) Single directly owned COLLATE RTRIM row shared by 'Alpha' and 'Alpha ' -> Writable=false (NOCASE control True).
        string srLegDb = Path.Combine(root, "sr-leg.db");
        using (var db = OpenRaw(srLegDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT NOT NULL COLLATE RTRIM,save TEXT NOT NULL,PRIMARY KEY(account COLLATE BINARY)) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                INSERT INTO stashes VALUES('trade:Alpha','{}');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Alpha ")));
        }
        Assert.False(AccountStore.Run(srLegDb, root, new("List", "", "")).Writable);

        foreach (string tblKind in new[] { "stash_saves", "village_towns" })
        {
            string d = Path.Combine(root, "sr-" + tblKind);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, UpdatesDdl + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;");
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Alpha ")));
            }
            using (var db = OpenRaw(c))
            {
                if (tblKind == "stash_saves")
                    Exec(db, RelationalCharactersDdl +
                        "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                        "DROP TABLE stash_saves;" +
                        "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                        "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);");
                else
                    Exec(db, RelationalCharactersDdl +
                        "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                        "DROP TABLE IF EXISTS village_towns;" +
                        "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;" +
                        "INSERT INTO village_towns VALUES('Alpha','Standard',100);");
            }
            Assert.False(AccountStore.Run(c, root, new("List", "", ""), a).Writable, tblKind);
            using (var db = OpenRaw(c))
            {
                if (tblKind == "stash_saves")
                    Exec(db, "DROP TABLE stash_saves; CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0) STRICT; INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);");
                else
                    Exec(db, "DROP TABLE village_towns; CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT; INSERT INTO village_towns VALUES('Alpha','Standard',100);");
            }
            Assert.True(AccountStore.Run(c, root, new("List", "", ""), a).Writable, tblKind + "-nocase");
        }

        // (c) League-qualified COLLATE RTRIM aliases for trailing-space account 'Beta ' in relational & legacy modes.
        foreach (string aliasKey in new[] { "Beta  (Hardcore) ", "trade:Beta  (Hardcore) " })
        {
            string d = Path.Combine(root, "lg-rtrim-" + aliasKey.Replace(":", "_").Replace(" ", "_").Replace("(", "").Replace(")", ""));
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Beta ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Beta ")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;");
                Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,10)", ("$k", aliasKey));
            }
            Assert.False(AccountStore.Run(c, root, new("List", "", ""), a).Writable, aliasKey);

            string legDb = Path.Combine(d, "saves.db");
            using (var db = OpenRaw(legDb))
            {
                Exec(db, """
                    CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stashes(account TEXT NOT NULL COLLATE RTRIM,save TEXT NOT NULL,PRIMARY KEY(account COLLATE BINARY)) STRICT;
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                    INSERT INTO meta VALUES('accounts_imported','fixture');
                    """);
                Exec(db, "INSERT INTO accounts VALUES($id,'Beta ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Beta ")));
                Exec(db, "INSERT INTO stashes VALUES($k,'{}')", ("$k", aliasKey));
            }
            Assert.False(AccountStore.Run(legDb, root, new("List", "", "")).Writable, "leg-" + aliasKey);
        }

        // (d) Literal 'trade:' account-name ambiguity raises AccountStoreException.
        string ambigDir = Path.Combine(root, "trade-ambig");
        Directory.CreateDirectory(ambigDir);
        string cAm = Path.Combine(ambigDir, "characters.db");
        string aAm = Path.Combine(ambigDir, "auth.db");
        using (var db = OpenRaw(aAm))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            Exec(db, "INSERT INTO accounts VALUES($id,'trade:Alpha',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "trade:Alpha")));
        }
        using (var db = OpenRaw(cAm))
            Exec(db, RelationalCharactersDdl +
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);");
        Assert.Contains("ambiguous account ownership", Assert.Throws<AccountStoreException>(() => AccountStore.Run(cAm, root, new("List", "", ""), aAm)).Message);

        // (e) Embedded-NUL ownership keys mark Writable=false.
        string nulDb = Path.Combine(root, "nul.db");
        using (var db = OpenRaw(nulDb))
        {
            Exec(db, """
                CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                INSERT INTO meta VALUES('accounts_imported','fixture');
                """);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            Exec(db, "INSERT INTO stashes VALUES($k,'{}')", ("$k", "Alpha (A\0x)"));
            Exec(db, "INSERT INTO stash_tabs VALUES($k,0,'[]')", ("$k", "Alpha (A\0yy"));
        }
        var nulView = AccountStore.Run(nulDb, root, new("List", "", ""));
        Assert.False(nulView.Writable);
        Assert.Throws<AccountStoreException>(() => AccountStore.Run(nulDb, root, new("Delete", alphaId, nulView.Accounts.Single().Revision, Name: "Alpha")));
        using (var db = OpenRaw(nulDb))
        {
            Assert.Equal(1L, Scalar(db, "SELECT COUNT(*) FROM stashes"));
            Assert.Equal(1L, Scalar(db, "SELECT COUNT(*) FROM stash_tabs"));
        }

        foreach (string relTbl in new[] { "stash_saves", "village_towns" })
        {
            string d = Path.Combine(root, "rel-nul-" + relTbl);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
                if (relTbl == "stash_saves")
                    Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,10)", ("$k", "Alpha (A\0x)"));
                else
                {
                    Exec(db, "DROP TABLE IF EXISTS village_towns; CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;");
                    Exec(db, "INSERT INTO village_towns(account,league) VALUES($k,'Standard')", ("$k", "Alpha\0x"));
                }
            }
            var rv = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.False(rv.Writable, relTbl);
            Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("Delete", alphaId, rv.Accounts.Single().Revision, Name: "Alpha"), a));
            using (var db = OpenRaw(c))
                Assert.Equal(1L, Scalar(db, $"SELECT COUNT(*) FROM {relTbl}"));
        }

        // (f) Dynamic NUMERIC child table stays Writable=true; known child TEXT FK marks Writable=false.
        foreach (var (name, ddl, expected) in new[]
        {
            ("dyn_numeric", "CREATE TABLE character_delve(save NUMERIC PRIMARY KEY REFERENCES character_saves(id) ON DELETE CASCADE,depth INTEGER NOT NULL);", true),
            ("known_mod_text", "DROP TABLE IF EXISTS character_module_data; CREATE TABLE character_module_data(save TEXT REFERENCES character_saves(id),key TEXT,value TEXT,PRIMARY KEY(save,key));", false),
            ("known_cos_text", "DROP TABLE IF EXISTS character_cosmetics; CREATE TABLE character_cosmetics(save TEXT PRIMARY KEY REFERENCES character_saves(id) ON DELETE CASCADE,slot TEXT NOT NULL);", false),
        })
        {
            string d = Path.Combine(root, "aff-" + name);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" + ddl);
            Assert.Equal(expected, AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }
    }

    [Fact]
    public void Round18_literal_trade_multi_delim_reserved_rtrim_strict_any_rev_and_orphan_bad_tab()
    {
        string root = Path.Combine(_temp, "round18-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        static string AcctJson(string id, string name) => JsonSerializer.Serialize(new
        {
            Id = id, Name = name, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
        });

        // (1) Literal 'trade:Alpha' personal stash renames to 'Gamma' / 'Gamma (Hardcore)', NOT 'trade:Gamma'.
        {
            string d = Path.Combine(root, "lit-trade");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'trade:Alpha',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "trade:Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);" +
                    "INSERT INTO stash_saves VALUES(2,'trade:Alpha (Hardcore)',0,1,20);");
            var v = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.True(v.Writable);
            AccountStore.Run(c, root, new("Rename", betaId, v.Accounts.Single().Revision, Name: "Gamma"), a);
            using var read = OpenRaw(c);
            using var cmd = read.CreateCommand();
            cmd.CommandText = "SELECT account FROM stash_saves ORDER BY id";
            var keys = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) keys.Add(reader.GetString(0));
            Assert.Equal(["Gamma", "Gamma (Hardcore)"], keys);
        }

        // (2) Multi-delimiter ambiguity across both prefixed and literal interpretations.
        foreach (var (tag, aName, bName, sKey) in new[]
        {
            ("pref", "trade:Alpha", "trade:Alpha (Beta)", "trade:Alpha (Beta) (Hardcore)"),
            ("lit", "trade:Alpha", "Alpha (Alt)", "trade:Alpha (Alt) (Hardcore)"),
        })
        {
            string d = Path.Combine(root, "md-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", alphaId), ("$n", aName), ("$a", AcctJson(alphaId, aName)));
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", betaId), ("$n", bName), ("$a", AcctJson(betaId, bName)));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
                Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,10)", ("$k", sKey));
            }
            Assert.Contains("ambiguous account ownership", Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("List", "", ""), a)).Message);
        }

        // (3) Reserved shared guild server keys ('guild:g:1', '__guilds__') make account read-only and refuse Delete.
        foreach (var (tag, reserved) in new[] { ("gg", "guild:g:1"), ("root", "__guilds__") })
        {
            string d = Path.Combine(root, "res-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", alphaId), ("$n", reserved), ("$a", AcctJson(alphaId, reserved)));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
                Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,10)", ("$k", reserved));
            }
            var view = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.False(view.Writable, reserved);
            Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("Delete", alphaId, view.Accounts.Single().Revision, Name: reserved), a));
            using var read = OpenRaw(c);
            Assert.Equal(1L, Scalar(read, "SELECT COUNT(*) FROM stash_saves"));
        }

        // (4) Single-row RTRIM literal+stripped symmetry: 'Alpha' + 'trade:Alpha ' sharing 'trade:Alpha'.
        {
            string d = Path.Combine(root, "rtrim-sym");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, UpdatesDdl + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;");
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
                Exec(db, "INSERT INTO accounts VALUES($id,'trade:Alpha ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "trade:Alpha ")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);");
            Assert.False(AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }

        // (5) Sole trailing-space owner 'Beta ' with exact RTRIM stash 'Beta ' and village 'Beta ' stays Writable=true.
        {
            string d = Path.Combine(root, "sole-trim");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Beta ',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Beta ")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_saves; DROP TABLE IF EXISTS village_towns;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                    "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'Beta ',0,1,10);" +
                    "INSERT INTO village_towns VALUES('Beta ','Standard',50);");
            Assert.True(AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }

        // (6) STRICT ANY FK affinity on dynamic and known child tables + items FK affinities (with writable INTEGER control).
        const string recreateItemChildren =
            "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;" +
            "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;";
        foreach (var (name, ddl, expected) in new[]
        {
            ("dyn_strict_any", "CREATE TABLE character_delve(save ANY PRIMARY KEY REFERENCES character_saves(id),depth INTEGER) STRICT;", false),
            ("known_cos_strict_any", "DROP TABLE IF EXISTS character_cosmetics; CREATE TABLE character_cosmetics(save ANY PRIMARY KEY REFERENCES character_saves(id),slot TEXT NOT NULL) STRICT;", false),
            ("items_int_control", "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" + recreateItemChildren, true),
            ("items_stash_text", "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash TEXT REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" + recreateItemChildren, false),
            ("items_char_text", "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; CREATE TABLE items(id INTEGER PRIMARY KEY,character TEXT REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" + recreateItemChildren, false),
            ("items_parent_text", "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent TEXT REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" + recreateItemChildren, false),
        })
        {
            string d = Path.Combine(root, "aff18-" + name);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" + ddl);
            Assert.Equal(expected, AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }

        // (8) Merchant revision includes item_mods and item_skin_transfers.
        {
            string d = Path.Combine(root, "rev-mods");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);" +
                    "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);" +
                    "INSERT INTO item_mods VALUES(50,0,'mod_a',0,'[10]');" +
                    "INSERT INTO item_skin_transfers VALUES(50,'skin_a');");
            string v1 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            using (var db = OpenRaw(c))
                Exec(db, "UPDATE item_mods SET stat_values='[99]' WHERE item=50 AND ord=0;");
            Assert.Contains("changed after", Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("Delete", alphaId, v1, Name: "Alpha"), a)).Message);
            string v2 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            using (var db = OpenRaw(c))
                Exec(db, "UPDATE item_skin_transfers SET source='skin_b' WHERE target=50;");
            Assert.Contains("changed after", Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("Rename", alphaId, v2, Name: "Gamma"), a)).Message);
        }

        // (9) Merchant revision distinguishes BLOB X'61' from TEXT 'YQ=='.
        {
            string d = Path.Combine(root, "blob-rev");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);" +
                    "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value,PRIMARY KEY(stash,key));" +
                    "INSERT INTO stash_module_data VALUES(1,'k',X'61');");
            string revBlob = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            using (var db = OpenRaw(c))
                Exec(db, "UPDATE stash_module_data SET value='YQ==' WHERE stash=1 AND key='k';");
            string revText = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            Assert.NotEqual(revBlob, revText);
        }

        // (10) Incomplete items(character, stash) table with owned merchant stash browses read-only without error.
        {
            string d = Path.Combine(root, "incomp-items");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items;" +
                    "CREATE TABLE items(character INTEGER, stash INTEGER);" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);");
            var view = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.False(view.Writable);
            Assert.Single(view.Accounts);
        }

        // (12) Headerless orphaned bad-tab ('Ghost', 2147483648, '[]') does not crash.
        {
            string orphanDb = Path.Combine(root, "orphan-bad-tab.db");
            using (var db = OpenRaw(orphanDb))
            {
                Exec(db, """
                    CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                    INSERT INTO meta VALUES('accounts_imported','fixture');
                    INSERT INTO stash_tabs VALUES('Ghost',2147483648,'[]');
                    """);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            var view = AccountStore.Run(orphanDb, root, new("List", "", ""));
            Assert.Single(view.Accounts);
        }
    }

    [Fact]
    public void Round19_reserved_namespaces_fallback_guild_meta_delims_rtrim_dyn_rev_chunking_and_real_fk()
    {
        string root = Path.Combine(_temp, "round19-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        static string AcctJson(string id, string name) => JsonSerializer.Serialize(new
        {
            Id = id, Name = name, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
        });

        // (0) Registration reserved-name guard parity (including guild: / (x) wrappers and ASCII-only folding).
        foreach (var (candidate, expected) in new[]
        {
            ("__guilds__", true),
            ("__GUILDS__", true),
            ("__guilds__ (x)", true),
            ("__GUILDS__ (Standard) ", true),
            ("guild-hideout:1", true),
            ("GUILD-HIDEOUT:1", true),
            ("league:Standard", true),
            ("LEAGUE:Hardcore", true),
            ("guild:g:42", true),
            ("guild:g:42 ", true),
            ("guild:g:1 (Standard)", true),
            ("g:1", true),
            ("G:1", true),
            ("g:1 ", true),
            ("g:1 (Standard)", true),
            ("g:007", false),
            ("g:solo", false),
            ("g:18446744073709551616", false),
            ("guild:g:007", false),
            ("guild:g:solo", false),
            ("guild:g:Alpha", false),
            ("Alice", false),
            // Non-ASCII case-folding must NOT match SQLite NOCASE (ASCII-only Fold).
            ("__guild\u017f__", false),
            ("__guild\u017f__ (x)", false),
            ("gu\u0131ld:g:1", false),
            ("gu\u0130ld-hideout:1", false),
        })
        {
            Assert.Equal(expected, AccountTools.IsReservedName(candidate));
        }
        Assert.NotNull(LocalExileReleases.AccountProblem("__guilds__", "pw1234", "pw1234"));

        // (1) guild-hideout:1, league:Standard, guild:g:42, __guilds__ are reserved.
        foreach (var (tag, reserved) in new[] { ("gh", "guild-hideout:1"), ("lg", "league:Standard"), ("gg", "guild:g:42"), ("root", "__guilds__") })
        {
            string d = Path.Combine(root, "res19-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", alphaId), ("$n", reserved), ("$a", AcctJson(alphaId, reserved)));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
                Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,10)", ("$k", reserved));
            }
            var view = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.False(view.Writable, reserved);
            Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("Delete", alphaId, view.Accounts.Single().Revision, Name: reserved), a));
            using var read = OpenRaw(c);
            Assert.Equal(1L, Scalar(read, "SELECT COUNT(*) FROM stash_saves"));
        }

        // (2) Fallback account-specific guild storage guild:g:solo / guild:g:Alpha / guild:g:007 survives direct Duplicate & Rename.
        foreach (var (tag, fb) in new[] { ("solo", "g:solo"), ("alpha", "g:Alpha"), ("z007", "g:007") })
        {
            string d = Path.Combine(root, "fbg-dup-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", alphaId), ("$n", fb), ("$a", AcctJson(alphaId, fb)));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
                Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,10)", ("$k", "guild:" + fb));
            }
            var v = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.True(v.Writable, fb);
            AccountStore.Run(c, root, new("Duplicate", alphaId, v.Accounts.Single().Revision, Name: "CopiedAcct", Password: "pw1234", IncludeCharacters: true, IncludeStash: true), a);
            using (var read = OpenRaw(c))
                Assert.Equal(2L, Scalar(read, "SELECT COUNT(*) FROM stash_saves"));
            var v2 = AccountStore.Run(c, root, new("List", "", ""), a);
            string origRev = v2.Accounts.Single(x => x.Id == alphaId).Revision;
            AccountStore.Run(c, root, new("Rename", alphaId, origRev, Name: "RenamedAcct"), a);
            using (var read = OpenRaw(c))
                Assert.Equal("guild:RenamedAcct", Scalar(read, "SELECT account FROM stash_saves WHERE id=1"));
        }

        // (3) Adjacent table constraints rejected; single-quoted identifiers accepted.
        {
            string d = Path.Combine(root, "meta19");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a)) Exec(db, AuthDdl);
            using (var db = OpenRaw(c)) Exec(db, RelationalCharactersDdl);
            foreach (var (ddl, expect) in new[]
            {
                ("CREATE TABLE meta(key TEXT,value TEXT,UNIQUE(key) PRIMARY KEY(value) ON CONFLICT REPLACE);", false),
                ("CREATE TABLE meta('key' TEXT PRIMARY KEY ON CONFLICT REPLACE,value TEXT NOT NULL);", true),
                ("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,'extra' TEXT UNIQUE ON CONFLICT REPLACE DEFAULT NULL);", true),
            })
            {
                using (var db = OpenRaw(c))
                    Exec(db, "DROP TABLE meta;" + ddl);
                Assert.Equal(expect, AccountStore.Run(c, root, new("List", "", ""), a).CanRegister);
            }
        }

        // (4) 50,000 ' (' delimiters key completes without quadratic allocation.
        {
            string d = Path.Combine(root, "delim19");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
                string hugeKey = string.Concat(Enumerable.Repeat(" (", 50000)) + "x)";
                Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,10)", ("$k", hugeKey));
            }
            Assert.True(AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }

        // (5) RTRIM probing uses actual competing spelling: 'Beta ' + 'beta' stays Writable=true.
        {
            string d = Path.Combine(root, "rtrim19");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, UpdatesDdl + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;");
                Exec(db, "INSERT INTO accounts VALUES($id,'Beta ',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Beta ")));
                Exec(db, "INSERT INTO accounts VALUES($id,'beta',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "beta")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_saves; DROP TABLE IF EXISTS village_towns;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                    "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'Beta ',0,1,10);" +
                    "INSERT INTO village_towns VALUES('Beta ','Standard',50);");
            Assert.True(AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }

        // (6) Literal 'trade:Alpha' revision, dynamic children, and per-stash shape independence.
        {
            string d = Path.Combine(root, "rev19");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'trade:Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "trade:Alpha")));
                Exec(db, "INSERT INTO accounts VALUES($id,'Beta',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Beta")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "CREATE TABLE stash_affinities(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,affinity INTEGER NOT NULL,PRIMARY KEY(stash,tab)) STRICT;" +
                    "CREATE TABLE item_crucible_nodes(item INTEGER NOT NULL REFERENCES items(id),node INTEGER NOT NULL,PRIMARY KEY(item,node)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);" +
                    "INSERT INTO stash_saves VALUES(2,'trade:Beta',0,1,10);");
            var v0 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.ToDictionary(x => x.Id, x => x.Revision);
            using (var db = OpenRaw(c))
                Exec(db, "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,2,0,'placed',NULL,0,100);");
            var v1 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.ToDictionary(x => x.Id, x => x.Revision);
            Assert.Equal(v0[alphaId], v1[alphaId]);
            Assert.NotEqual(v0[betaId], v1[betaId]);
            using (var db = OpenRaw(c))
                Exec(db, "INSERT INTO stash_affinities VALUES(1,0,3);");
            var v2 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.ToDictionary(x => x.Id, x => x.Revision);
            Assert.NotEqual(v1[alphaId], v2[alphaId]);
            using (var db = OpenRaw(c))
                Exec(db, "INSERT INTO item_crucible_nodes VALUES(50,7);");
            var v3 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.ToDictionary(x => x.Id, x => x.Revision);
            Assert.NotEqual(v2[betaId], v3[betaId]);
        }

        // (7) >500 merchant stashes, headers (including batch 2), and >500 merchant items stay bounded in SQLite.
        {
            string d = Path.Combine(root, "chunk19");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(stash,key)) STRICT;");
                using var tx = db.BeginTransaction();
                for (int i = 1; i <= 502; i++)
                {
                    Exec(db, "INSERT INTO stash_saves VALUES($i,$k,0,1,10);", ("$i", i), ("$k", $"trade:Alpha (L{i})"));
                    Exec(db, "INSERT INTO stash_tab_headers VALUES($i,0,'T',0);", ("$i", i));
                    Exec(db, "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES($i,NULL,$i,0,'placed',NULL,0,100);", ("$i", i));
                    Exec(db, "INSERT INTO item_mods VALUES($i,0,'m',0,'[]');", ("$i", i));
                }
                tx.Commit();
            }
            var selects = new List<string>();
            using (var db = AccountStore.OpenSaves(c, a, write: false))
            {
                SQLitePCL.raw.sqlite3_trace(db.Handle, (_, stmt) =>
                {
                    if (stmt is not null && stmt.TrimStart().StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase))
                        selects.Add(stmt);
                }, null);
                var (accts, w, _) = AccountStore.Snapshot(db);
                Assert.True(w);
                Assert.Single(accts);
            }
            var modQ = selects.Where(s => s.Contains("\"stash_module_data\"", StringComparison.Ordinal)).ToList();
            var itemQ = selects.Where(s => s.Contains("\"items\" AS c", StringComparison.Ordinal)).ToList();
            var modsQ = selects.Where(s => s.Contains("\"item_mods\" AS c", StringComparison.Ordinal)).ToList();
            var hdrQ = selects.Where(s => s.Contains("\"stash_tab_headers\"", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, modQ.Count);
            Assert.Equal(2, itemQ.Count);
            Assert.Equal(2, modsQ.Count);
            Assert.Equal(2, hdrQ.Count);
            Assert.All(modQ.Concat(itemQ).Concat(modsQ).Concat(hdrQ), s => Assert.Contains(" IN (", s));
            Assert.DoesNotContain(selects, s => s.Contains("SELECT * FROM \"main\".\"items\"", StringComparison.Ordinal));
            Assert.DoesNotContain(selects, s => s.Contains("SELECT * FROM \"main\".\"stash_module_data\"", StringComparison.Ordinal));
            Assert.DoesNotContain(selects, s => s.Contains("SELECT * FROM \"main\".\"item_mods\"", StringComparison.Ordinal));
            Assert.DoesNotContain(selects, s => s.Contains("SELECT * FROM \"main\".\"stash_tab_headers\"", StringComparison.Ordinal));
            var v1 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single();
            Assert.Equal(502, v1.StashTabs);
            using (var db = OpenRaw(c))
                Exec(db, "UPDATE stash_tab_headers SET name='T502' WHERE stash=502 AND tab=0;");
            var v2 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single();
            Assert.NotEqual(v1.Revision, v2.Revision);
        }

        // (8) REAL -9223372036854775808.0 FK matching INTEGER PRIMARY KEY long.MinValue invalidates revision.
        {
            string d = Path.Combine(root, "real-fk19");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE item_mods;" +
                    "CREATE TABLE item_mods(item NUMERIC NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord));" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);");
                Exec(db, "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES($id,NULL,1,0,'placed',NULL,0,100)", ("$id", long.MinValue));
                Exec(db, "PRAGMA foreign_keys=OFF;");
                Exec(db, "INSERT INTO item_mods VALUES($id,0,'m',0,'[1]')", ("$id", (double)long.MinValue));
            }
            string r1 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            using (var db = OpenRaw(c)) Exec(db, "UPDATE item_mods SET stat_values='[2]';");
            string r2 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            Assert.NotEqual(r1, r2);
        }

        // (9) Reserved target name rejected on Rename and Duplicate.
        {
            string d = Path.Combine(root, "ren-res19");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
            string rev = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            Assert.Contains("reserved", Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("Rename", alphaId, rev, Name: "__guilds__"), a)).Message);
            Assert.Contains("reserved", Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("Duplicate", alphaId, rev, Name: "__guilds__", Password: "pw1234", IncludeCharacters: false, IncludeStash: false), a)).Message);
        }
    }

    [Fact]
    public void Round20_canonical_guild_empty_login_raw_row_nocase_nul_rtrim_league_nullable_family_and_shared_digest()
    {
        string root = Path.Combine(_temp, "round20-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string alphaId = Guid.NewGuid().ToString("D");
        string betaId = Guid.NewGuid().ToString("D");
        static string AcctJson(string id, string name) => JsonSerializer.Serialize(new
        {
            Id = id, Name = name, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
        });

        // (1) Imported account 'g:42' collides with canonical shared guild namespace -> Writable=false.
        {
            string d = Path.Combine(root, "g42");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'g:42',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "g:42")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "INSERT INTO stash_saves VALUES(1,'guild:g:42',0,1,10);");
            Assert.False(AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }

        // (2) Empty imported account "" preserves zero-length prefix: ambiguous with literal " (Hardcore)".
        {
            string d = Path.Combine(root, "empty-ambig");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "")));
                Exec(db, "INSERT INTO accounts VALUES($id,' (Hardcore)',$a)", ("$id", betaId), ("$a", AcctJson(betaId, " (Hardcore)")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "INSERT INTO stash_saves VALUES(1,' (Hardcore)',0,1,10);");
            Assert.Contains("ambiguous account ownership", Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("List", "", ""), a)).Message);
        }

        // (3) Extra account_characters.item_count column is preserved in BOTH revision and Duplicate.
        {
            string d = Path.Combine(root, "raw-row20");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            string cid = Guid.NewGuid().ToString("D");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "ALTER TABLE account_characters ADD COLUMN item_count INTEGER NOT NULL DEFAULT 37;");
                Exec(db, "INSERT INTO account_characters(id,account_id,name,class,level,league,area_id,created_utc,last_played_utc) VALUES($c,$a,'Hero',1,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z')", ("$c", cid), ("$a", alphaId));
            }
            string v1 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            using (var db = OpenRaw(c)) Exec(db, "UPDATE account_characters SET item_count=41 WHERE id=$c", ("$c", cid));
            string v2 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            Assert.NotEqual(v1, v2);
            AccountStore.Run(c, root, new("Duplicate", alphaId, v2, Name: "Beta", Password: "pw1234", IncludeCharacters: true, IncludeStash: false, CharacterNames: new() { [cid] = "HeroCopy" }), a);
            using (var read = OpenRaw(c))
                Assert.Equal(41L, Scalar(read, "SELECT item_count FROM account_characters WHERE name='HeroCopy'"));
        }

        // (4) NOCASE embedded-NUL: header 'A\0h001' + malformed tab 'a\0t001' (tab=2147483648) throws.
        {
            string nulDb = Path.Combine(root, "nocase-nul20.db");
            using (var db = OpenRaw(nulDb))
            {
                Exec(db, """
                    CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                    INSERT INTO meta VALUES('accounts_imported','fixture');
                    """);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
                Exec(db, "INSERT INTO stashes VALUES($k,'{}')", ("$k", "A\0h001"));
                Exec(db, "INSERT INTO stash_tabs VALUES($k,2147483648,'[]')", ("$k", "a\0t001"));
            }
            Assert.Contains("not an integer", Assert.Throws<AccountStoreException>(() => AccountStore.Run(nulDb, root, new("List", "", ""))).Message);
        }

        // (5) League-qualified RTRIM probe uses actual competing account spelling: 'Beta (Hardcore) ' + 'beta' stays Writable=true.
        {
            string d = Path.Combine(root, "rtrim-lg20");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'beta',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "beta")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'Beta (Hardcore) ',0,1,10);" +
                    "INSERT INTO stash_saves VALUES(2,'trade:Beta (Hardcore) ',0,1,20);");
            Assert.True(AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }

        // (6) Read-only items.stash TEXT ('1') with item_mods browses cleanly.
        {
            string d = Path.Combine(root, "text-fk20");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items;" +
                    "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash TEXT REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" +
                    "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;" +
                    "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);" +
                    "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,'1',0,'placed',NULL,0,100);" +
                    "INSERT INTO item_mods VALUES(50,0,'m',0,'[1]');");
            var v = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.False(v.Writable);
            Assert.Single(v.Accounts);
        }

        // (8) Shared expected-digest parity fixture: nullable family, REAL (1.0/-0.0/1e20), BLOB vs TEXT, Unicode, dynamic children.
        {
            string d = Path.Combine(root, "digest20");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            const string fixedAid = "00000000-0000-0000-0000-000000000001";
            const string fixedCid = "00000000-0000-0000-0000-000000000002";
            const string fixedAcct = "{\"CreatedUtc\":\"2026-01-01T00:00:00Z\",\"Id\":\"00000000-0000-0000-0000-000000000001\",\"Name\":\"Alpha\",\"PasswordHash\":\"h\",\"PasswordSalt\":\"s\"}";
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", fixedAid), ("$a", fixedAcct));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE character_ascendancies;" +
                    "CREATE TABLE character_ascendancies(save INTEGER PRIMARY KEY REFERENCES character_saves(id),family TEXT,ascendancy TEXT,revision TEXT) STRICT;" +
                    "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value,PRIMARY KEY(stash,key));" +
                    "CREATE TABLE stash_affinities(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,affinity,PRIMARY KEY(stash,tab));" +
                    "CREATE TABLE item_crucible_nodes(item INTEGER NOT NULL REFERENCES items(id),node INTEGER NOT NULL,note TEXT,PRIMARY KEY(item,node));" +
                    "DROP TABLE IF EXISTS village_towns;" +
                    "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;" +
                    "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(10,'Hero',NULL,1);" +
                    "INSERT INTO character_ascendancies VALUES(10,NULL,'Slayer',NULL);" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);" +
                    "INSERT INTO stash_tab_headers VALUES(1,0,'Привет <>&'' 世界',0);" +
                    "INSERT INTO stash_affinities VALUES(1,0,1.0),(1,1,-0.0),(1,2,1e20);" +
                    "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);" +
                    "INSERT INTO item_mods VALUES(50,0,'mod_ü',0,'[10]');" +
                    "INSERT INTO item_skin_transfers VALUES(50,'skin_世界');" +
                    "INSERT INTO item_crucible_nodes VALUES(50,7,'<&>');" +
                    "INSERT INTO village_towns VALUES('Alpha','Standard',42);");
                Exec(db, "INSERT INTO account_characters(id,account_id,name,class,level,league,area_id,created_utc,last_played_utc) VALUES($c,$a,'Hero',1,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z')", ("$c", fixedCid), ("$a", fixedAid));
                Exec(db, "INSERT INTO stash_module_data VALUES(1,'b',X'61')");
                Exec(db, "INSERT INTO stash_module_data VALUES(1,'t','YQ==')");
                Exec(db, "INSERT INTO stash_module_data VALUES(1,'u','Привет 世界 <>&''')");
                Exec(db, "INSERT INTO stash_module_data VALUES(1,'n',NULL)");
                Exec(db, "INSERT INTO stash_module_data VALUES(1,'f1',1.0),(1,'f2',-0.0),(1,'f3',1e20)");
            }
            string digest = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single().Revision;
            Assert.Equal("71ccb81a613dd108a4cc76d6e4cbb1c758b56ccfab2b5b07ba18a1fdd7094519", digest);
        }
    }

    [Fact]
    public void Round21_reserved_shapes_empty_delete_guild_id_bounds_dup_stash_id_gen_headers_and_canon_prefix()
    {
        string root = Path.Combine(_temp, "round21-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        string alphaId = Guid.NewGuid().ToString("D");
        static string AcctJson(string id, string name) => JsonSerializer.Serialize(new
        {
            Id = id, Name = name, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
        });

        // (1) League-qualified reserved-prefix accounts -> Writable=false (relational & legacy).
        foreach (var (tag, reserved) in new[] { ("g42", "g:42 (alt) v2"), ("gg42", "guild:g:42 (x)y"), ("guilds", "__guilds__ (x)y") })
        {
            string d = Path.Combine(root, "res21-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", alphaId), ("$n", reserved), ("$a", AcctJson(alphaId, reserved)));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
            Assert.False(AccountStore.Run(c, root, new("List", "", ""), a).Writable, reserved);

            string legDb = Path.Combine(d, "saves.db");
            using (var db = OpenRaw(legDb))
            {
                Exec(db, """
                    CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;
                    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
                    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
                    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
                    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
                    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
                    INSERT INTO meta VALUES('accounts_imported','fixture');
                    """);
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", alphaId), ("$n", reserved), ("$a", AcctJson(alphaId, reserved)));
            }
            Assert.False(AccountStore.Run(legDb, root, new("List", "", "")).Writable, "leg-" + reserved);
        }

        // (2) Empty imported login "": Delete refused, Rename works.
        {
            string d = Path.Combine(root, "empty-del21");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "INSERT INTO stash_saves VALUES(1,' (Hardcore)',0,1,10);");
            var view = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.True(view.Writable);
            string rev = view.Accounts.Single().Revision;
            Assert.Contains("Empty account names cannot be deleted", Assert.Throws<AccountStoreException>(() => AccountStore.Run(c, root, new("Delete", alphaId, rev, Name: ""), a)).Message);
            AccountStore.Run(c, root, new("Rename", alphaId, rev, Name: "RenamedEmpty"), a);
            using var read = OpenRaw(c);
            Assert.Equal("RenamedEmpty (Hardcore)", Scalar(read, "SELECT account FROM stash_saves WHERE id=1"));
        }

        // (3) Canonical guild-ID parser boundary parity.
        Assert.True(AccountTools.IsReservedName("guild:g:0"));
        Assert.True(AccountTools.IsReservedName("guild:g:18446744073709551615"));
        Assert.False(AccountTools.IsReservedName("guild:g:18446744073709551616"));
        Assert.False(AccountTools.IsReservedName("guild:g:" + new string('9', 4301)));
        Assert.False(AccountTools.IsReservedName("guild:g:42\0"));

        // (4) Duplicate non-PK stash_saves.id=1 (2 owned rows AND 1 owned + 1 unowned) -> no crash, exact StashTabs.
        foreach (var (tag, secondOwner) in new[] { ("two-owned", "trade:Alpha"), ("owned-orphan", "Orphan") })
        {
            string d = Path.Combine(root, "dup-sid21-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; DROP TABLE stash_tab_headers; DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER NOT NULL,account TEXT NOT NULL COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0);" +
                    "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL,tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;" +
                    "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER,inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" +
                    "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;" +
                    "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10);" +
                    "INSERT INTO stash_tab_headers VALUES(1,0,'Tab0',0);" +
                    "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);");
                Exec(db, "INSERT INTO stash_saves VALUES(1,$k,0,1,20)", ("$k", secondOwner));
            }
            var v = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.False(v.Writable);
            Assert.Equal(1, v.Accounts.Single().StashTabs);
        }

        // (5) Generated column hidden INTEGER GENERATED ALWAYS AS (tab <> 0) VIRTUAL in stash_tab_headers.
        {
            string d = Path.Combine(root, "gen-hdr21");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_tab_headers;" +
                    "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER GENERATED ALWAYS AS (tab <> 0) VIRTUAL,PRIMARY KEY(stash,tab)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);" +
                    "INSERT INTO stash_tab_headers(stash,tab,name) VALUES(1,0,'Visible'),(1,1,'Hidden');");
            var v1 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single();
            Assert.Equal(1, v1.StashTabs);
            using (var db = OpenRaw(c))
                Exec(db, "UPDATE stash_tab_headers SET name='Hidden2' WHERE stash=1 AND tab=1;");
            var v2 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.Single();
            Assert.NotEqual(v1.Revision, v2.Revision);
        }

        // (6) Prefixed RTRIM probe uses canonical lowercase prefix: login 'beta' + sole row 'TRADE:beta (Hardcore) ' -> Writable=true,
        //     and Rename/Duplicate Alpha -> beta succeeds.
        {
            string d = Path.Combine(root, "canon-prefix21");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'beta',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "beta")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'TRADE:beta (Hardcore) ',0,1,10);");
            Assert.True(AccountStore.Run(c, root, new("List", "", ""), a).Writable);
        }
        foreach (string action in new[] { "Rename", "Duplicate" })
        {
            string d = Path.Combine(root, "dest-canon22-" + action);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'TRADE:beta (Hardcore) ',0,1,10);");
            var v = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.True(v.Writable);
            var req = action == "Rename"
                ? new AccountDataRequest("Rename", alphaId, v.Accounts.Single().Revision, Name: "beta")
                : new AccountDataRequest("Duplicate", alphaId, v.Accounts.Single().Revision, Name: "beta", Password: "pw1234", IncludeCharacters: false, IncludeStash: true);
            AccountStore.Run(c, root, req, a);
        }
    }

    [Fact]
    public void Round22_hidden_validation_shared_merchant_id_join_reorder_and_guild_id_db()
    {
        string root = Path.Combine(_temp, "round22-cases");
        Directory.CreateDirectory(root);
        WriteSourcePasswordContract(root);
        const string alphaId = "00000000-0000-0000-0000-000000000001";
        const string betaId = "00000000-0000-0000-0000-000000000002";
        static string AcctJson(string id, string name) => JsonSerializer.Serialize(new
        {
            Id = id, Name = name, PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z",
        });

        // (1) Malformed generated hidden ('0', 'false', out-of-range integers 2, -1, and SQL NULL) -> Writable=false, no exception, StashTabs=1 (only integer 1 hides).
        foreach (var (tag, colDef) in new[]
        {
            ("zero", "TEXT GENERATED ALWAYS AS ('0') VIRTUAL"),
            ("false", "TEXT GENERATED ALWAYS AS ('false') VIRTUAL"),
            ("int_two", "INTEGER GENERATED ALWAYS AS (2) VIRTUAL"),
            ("int_neg_one", "INTEGER GENERATED ALWAYS AS (-1) VIRTUAL"),
            ("int_null", "INTEGER GENERATED ALWAYS AS (NULL) VIRTUAL"),
        })
        {
            string d = Path.Combine(root, "hidden22-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_tab_headers;" +
                    $"CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,hidden {colDef},PRIMARY KEY(stash,tab)) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10);" +
                    "INSERT INTO stash_tab_headers(stash,tab,name) VALUES(1,0,'Tab0');");
            var v = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.False(v.Writable, tag);
            Assert.Equal(1, v.Accounts.Single().StashTabs);
        }

        // (1b) Legacy absent hidden column stays Writable=true and visible; mixed-case Hidden=1 hides & stays writable; Hidden=2 stays visible & read-only.
        foreach (var (tag, tableSql, insertSql, expectWritable, expectTabs) in new[]
        {
            (
                "legacy_absent",
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,PRIMARY KEY(stash,tab)) STRICT;",
                "INSERT INTO stash_tab_headers(stash,tab,name) VALUES(1,0,'Tab0');",
                true,
                1
            ),
            (
                "mixed_case_one",
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,Hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;",
                "INSERT INTO stash_tab_headers(stash,tab,name,Hidden) VALUES(1,0,'Tab0',1);",
                true,
                0
            ),
            (
                "mixed_case_two",
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,Hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;",
                "INSERT INTO stash_tab_headers(stash,tab,name,Hidden) VALUES(1,0,'Tab0',2);",
                false,
                1
            ),
        })
        {
            string d = Path.Combine(root, "hidden24-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE stash_tab_headers;" +
                    tableSql +
                    "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10);" +
                    insertSql);
            var v = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.Equal(expectWritable, v.Writable);
            Assert.Equal(expectTabs, v.Accounts.Single().StashTabs);
        }

        // (2) Non-PK shared merchant stash id=1 across Alpha & Beta distributes items to BOTH owners' revisions.
        {
            string d = Path.Combine(root, "shared-m22");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
                Exec(db, "INSERT INTO accounts VALUES($id,'Beta',$a)", ("$id", betaId), ("$a", AcctJson(betaId, "Beta")));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; DROP TABLE stash_tab_headers; DROP TABLE stash_saves;" +
                    "CREATE TABLE stash_saves(id INTEGER NOT NULL,account TEXT NOT NULL COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0);" +
                    "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL,tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;" +
                    "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER,inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" +
                    "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;" +
                    "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;" +
                    "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10),(1,'trade:Beta',0,1,10);" +
                    "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);");
            var v1 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.ToDictionary(x => x.Name, x => x.Revision);
            using (var db = OpenRaw(c)) Exec(db, "UPDATE items SET type=200 WHERE id=50;");
            var v2 = AccountStore.Run(c, root, new("List", "", ""), a).Accounts.ToDictionary(x => x.Name, x => x.Revision);
            Assert.NotEqual(v1["Alpha"], v2["Alpha"]);
            Assert.NotEqual(v1["Beta"], v2["Beta"]);
        }

        // (3) EXPLAIN QUERY PLAN on the ACTUAL traced production snapshot query with TEXT items.stash reorders items before s.
        {
            string d = Path.Combine(root, "eqp22");
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", AcctJson(alphaId, "Alpha")));
            }
            using (var db = OpenRaw(c))
            {
                Exec(db, RelationalCharactersDdl +
                    "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" +
                    "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items;" +
                    "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER,stash TEXT,inventory INTEGER,role TEXT NOT NULL,parent INTEGER,ord INTEGER NOT NULL,type INTEGER NOT NULL);" +
                    "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord));" +
                    "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL);");
                using (var tx = db.BeginTransaction())
                {
                    for (int i = 1; i <= 500; i++)
                        Exec(db, "INSERT INTO stash_saves VALUES($i,$k,0,1,10);", ("$i", i), ("$k", $"trade:Alpha (L{i})"));
                    for (int i = 1; i <= 1000; i++)
                        Exec(db, "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES($i,NULL,$s,0,'placed',NULL,0,100);", ("$i", i), ("$s", ((i % 500) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                    tx.Commit();
                }
                Exec(db, "ANALYZE;");
            }
            var selects = new List<string>();
            using (var db = AccountStore.OpenSaves(c, a, write: false))
            {
                SQLitePCL.raw.sqlite3_trace(db.Handle, (_, stmt) =>
                {
                    if (stmt is not null && stmt.TrimStart().StartsWith("SELECT ", StringComparison.OrdinalIgnoreCase))
                        selects.Add(stmt);
                }, null);
                try
                {
                    AccountStore.Snapshot(db);
                }
                finally
                {
                    SQLitePCL.raw.sqlite3_trace(db.Handle, (SQLitePCL.strdelegate_trace?)null, null);
                }
                var modsQ = selects.Where(s => s.Contains("\"item_mods\" AS c", StringComparison.Ordinal) && s.Contains("\"items\" AS p", StringComparison.Ordinal) && s.Contains("\"stash_saves\"", StringComparison.Ordinal)).ToList();
                Assert.Single(modsQ);
                var plan = new List<string>();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "EXPLAIN QUERY PLAN " + modsQ[0];
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(modsQ[0], @"\$p(\d+)"))
                    cmd.Parameters.AddWithValue(m.Value, long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) + 1);
                using var r = cmd.ExecuteReader();
                while (r.Read()) plan.Add(r.GetString(3));
                int pIdx = plan.FindIndex(l => l.Contains("SCAN p", StringComparison.Ordinal));
                int sIdx = plan.FindIndex(l => l.Contains("SEARCH s", StringComparison.Ordinal) || l.Contains("SCAN s", StringComparison.Ordinal));
                int cIdx = plan.FindIndex(l => l.Contains("SEARCH c", StringComparison.Ordinal));
                Assert.True(pIdx >= 0 && pIdx < sIdx && sIdx < cIdx, string.Join(" | ", plan));
            }
        }

        // (4) Database-level List with huge non-canonical guild ID and NUL-suffixed guild ID stays Writable=true.
        foreach (var (tag, name) in new[] { ("huge", "guild:g:" + new string('9', 4301)), ("nul", "guild:g:42\0") })
        {
            string d = Path.Combine(root, "gid-db22-" + tag);
            Directory.CreateDirectory(d);
            string c = Path.Combine(d, "characters.db");
            string a = Path.Combine(d, "auth.db");
            using (var db = OpenRaw(a))
            {
                Exec(db, AuthDdl);
                Exec(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", alphaId), ("$n", name), ("$a", AcctJson(alphaId, name)));
            }
            using (var db = OpenRaw(c))
                Exec(db, RelationalCharactersDdl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');");
            var v = AccountStore.Run(c, root, new("List", "", ""), a);
            Assert.True(v.Writable, tag);
            Assert.Single(v.Accounts);
        }
    }

    [Theory]
    [InlineData("VIRTUAL")]
    [InlineData("STORED")]
    public void Legacy_json_stash_tabs_with_generated_column_is_read_only(string kind)
    {
        string root = Path.Combine(_temp, "legacy-gen-" + kind);
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");

        string acctJson = JsonSerializer.Serialize(new
        {
            Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z", ScionUnlocked = false,
        });
        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", acctJson));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, SplitJsonCharactersDdl
                + "INSERT INTO meta VALUES('accounts_imported','fixture');"
                + "DROP TABLE stash_tabs;"
                + $"CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,extra TEXT GENERATED ALWAYS AS (account) {kind},PRIMARY KEY(account,tab));"
                + "INSERT INTO stashes VALUES('Alpha','{}');"
                + "INSERT INTO stash_tabs(account,tab,items) VALUES('Alpha',0,'[]');");
        }

        var v = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.False(v.Writable);
        Assert.Single(v.Accounts);
    }

    [Fact]
    public void Relational_unique_category_subpages_excluded_from_visible_stash_tabs()
    {
        string root = Path.Combine(_temp, "unique-cat-tabs");
        Directory.CreateDirectory(root);
        string chars = Path.Combine(root, "characters.db");
        string auth = Path.Combine(root, "auth.db");
        string alphaId = Guid.NewGuid().ToString("D");
        string acctJson = JsonSerializer.Serialize(new
        {
            Id = alphaId, Name = "Alpha", PasswordHash = "h", PasswordSalt = "s", CreatedUtc = "2026-01-01T00:00:00Z", ScionUnlocked = false,
        });

        using (var db = OpenRaw(auth))
        {
            Exec(db, AuthDdl);
            Exec(db, "INSERT INTO accounts VALUES($id,'Alpha',$a)", ("$id", alphaId), ("$a", acctJson));
        }
        using (var db = OpenRaw(chars))
        {
            Exec(db, RelationalCharactersDdl
                + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                + "DROP TABLE stash_tab_headers;"
                + "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,unique_category INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;"
                + "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,0);"
                + "INSERT INTO stash_tab_headers(stash,tab,name,hidden,unique_category) VALUES(1,0,'Main',0,0),(1,1,'HiddenTab',1,0),(1,2,'UniqueArmour',0,7),(1,3,'UniqueWeapon',0,12);");
        }

        var v = AccountStore.Run(chars, root, new("List", "", ""), auth);
        Assert.True(v.Writable);
        Assert.Equal(1, Assert.Single(v.Accounts).StashTabs);
    }
}
