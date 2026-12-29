"""Disposable account/storage integration. Never opens the owner's game database."""
import base64
from contextlib import closing, contextmanager
import hashlib
import importlib.util
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest
import uuid

spec = importlib.util.spec_from_file_location("account_data", Path(__file__).resolve().parents[1] / "scripts" / "AccountData.py")
data = importlib.util.module_from_spec(spec)
spec.loader.exec_module(data)


@contextmanager
def connect(path):
    with closing(sqlite3.connect(path)) as db:
        with db:
            yield db


class AccountDataTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="waypoint-accounts-")
        self.root = Path(self.temp.name)
        self.path = self.root / "saves #test.db"
        service = self.root / "src/GameServer.Core/Accounts/AccountService.cs"
        service.parent.mkdir(parents=True)
        service.write_text("Pbkdf2(pw, Convert.FromBase64String(salt), 50_000, HashAlgorithmName.SHA256, 32)\n"
                           "SHA256.HashData(Encoding.Unicode.GetBytes(password))\nHash(Convert.ToHexString(digest), salt)", encoding="utf-8")
        table = self.root / "data/tables/Ascendancy.json"
        table.parent.mkdir(parents=True)
        table.write_text(json.dumps([{"Id": "Witch3", "Name": "Elementalist", "LeagueName": "Harbinger"}]), encoding="utf-8")
        self.account, self.other, self.char = (str(uuid.uuid4()) for _ in range(3))
        with connect(self.path) as db:
            db.executescript('''CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT UNIQUE COLLATE NOCASE,account TEXT);
                CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT,name TEXT UNIQUE COLLATE NOCASE,created_utc TEXT,character TEXT);
                CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,PRIMARY KEY(account,tab));
                CREATE TABLE deleted_characters(name TEXT,deleted_utc TEXT,save TEXT);
                CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT);
                INSERT INTO meta VALUES('accounts_imported','fixture');''')
            for identity, name in ((self.account, "Alpha"), (self.other, "AlphaOther")):
                record = {"Id": identity, "Name": name, "PasswordHash": "private-verifier", "PasswordSalt": "private-salt", "CreatedUtc": "2026-01-01T00:00:00Z", "ClientDigestHash": None}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (identity, name, json.dumps(record)))
            char = {"Id": self.char, "AccountId": self.account, "Name": "OriginalHero", "Class": 3, "Level": 77,
                    "League": "Hardcore SSF Allflame", "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-02-01T00:00:00Z", "HardcoreDeath": None}
            db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (self.char, self.account, char["Name"], char["CreatedUtc"], json.dumps(char)))
            save = {"Inventories": {"1": [{"Id": 12, "Item": {"Type": 9}}]}, "MainAscendancy": {"Selection": {"Family": "Normal", "Id": "Witch3", "Revision": "3.29.3b"}},
                    "VitalsOwner": {"CharacterId": self.char, "SessionId": str(uuid.uuid4())}, "FutureModData": {"keep": [1, 2, 3]}}
            db.execute("INSERT INTO characters VALUES(?,?)", (char["Name"], json.dumps(save)))
            for key in ("Alpha", "Alpha (Allflame)", "guild:Alpha", "guild:Alpha (Hardcore SSF Allflame)", "AlphaOther"):
                db.execute("INSERT INTO stashes VALUES(?,?)", (key, '{"Gold":123,"CustomHeader":true}'))
                db.execute("INSERT INTO stash_tabs VALUES(?,?,?)", (key, 0, '[{"Item":{"Type":999}}]'))

    def tearDown(self):
        self.temp.cleanup()

    def query(self):
        return data.run(self.path, self.root, {"Action": "List"})

    def account_view(self):
        return next(a for a in self.query()["Accounts"] if a["Id"] == self.account)

    def change(self, action, **extras):
        request = {"Action": action, "AccountId": self.account, "ExpectedRevision": self.account_view()["Revision"]}
        request.update(extras)
        return data.run(self.path, self.root, request)

    def logical(self):
        with connect(self.path) as db:
            return {name: db.execute('SELECT * FROM "' + name + '" ORDER BY 1').fetchall() for name in data.SCHEMA}

    def test_read_only_listing_and_no_credential_exposure(self):
        before = self.path.read_bytes()
        view = self.query()
        self.assertTrue(view["Writable"])
        self.assertEqual(view["Accounts"][0]["Characters"][0]["Ascendancy"], "Elementalist")
        self.assertEqual(view["Accounts"][0]["Characters"][0]["Class"], "Witch")
        self.assertEqual(view["Accounts"][0]["Characters"][0]["Level"], 77)
        self.assertNotIn("private-verifier", json.dumps(view))
        self.assertNotIn("PasswordSalt", json.dumps(view))
        self.assertEqual(before, self.path.read_bytes())

    def test_missing_database_is_not_created(self):
        path = self.root / "missing.db"
        self.assertFalse(data.run(path, self.root, {"Action": "List"})["Exists"])
        self.assertFalse(path.exists())

    def test_ascendancy_fallback_and_phrecia(self):
        with connect(self.path) as db:
            value = json.loads(db.execute("SELECT save FROM characters").fetchone()[0])
            value["MainAscendancy"]["Selection"]["Family"] = "Phrecia"
            db.execute("UPDATE characters SET save=?", (json.dumps(value),))
        self.assertEqual(self.account_view()["Characters"][0]["Ascendancy"], "Harbinger")
        (self.root / "data/tables/Ascendancy.json").unlink()
        self.assertEqual(self.account_view()["Characters"][0]["Ascendancy"], "Witch3")
        with connect(self.path) as db:
            db.execute("UPDATE characters SET save='{}'")
        self.assertEqual(self.account_view()["Characters"][0]["Ascendancy"], "")

    def test_rename_moves_all_owned_league_and_guild_stashes_only(self):
        before = self.logical()
        self.change("Rename", Name="Renamed")
        after = self.logical()
        self.assertEqual({r[0] for r in after["stashes"]}, {"Renamed", "Renamed (Allflame)", "guild:Renamed", "guild:Renamed (Hardcore SSF Allflame)", "AlphaOther"})
        self.assertEqual(before["characters"], after["characters"])
        self.assertEqual(before["account_characters"], after["account_characters"])
        self.assertEqual(self.account_view()["Name"], "Renamed")

    def test_case_only_rename_is_supported(self):
        self.change("Rename", Name="aLPHA")
        self.assertEqual(self.account_view()["Name"], "aLPHA")

    def test_duplicate_full_copies_progress_and_stash_with_fresh_identities(self):
        original = self.logical()
        view = self.change("Duplicate", Name="Copy", Password="new password", IncludeCharacters=True, IncludeStash=True,
                           CharacterNames={self.char: "CopiedHero"})
        copy = next(a for a in view["Accounts"] if a["Name"] == "Copy")
        self.assertNotEqual(copy["Id"], self.account)
        self.assertNotEqual(copy["Characters"][0]["Id"], self.char)
        self.assertEqual(copy["Characters"][0]["Level"], 77)
        self.assertEqual(copy["Characters"][0]["Ascendancy"], "Elementalist")
        self.assertEqual(copy["StashTabs"], 4)
        with connect(self.path) as db:
            progress = json.loads(db.execute("SELECT save FROM characters WHERE name='CopiedHero'").fetchone()[0])
            source = json.loads(db.execute("SELECT save FROM characters WHERE name='OriginalHero'").fetchone()[0])
        self.assertIsNone(progress["VitalsOwner"])
        self.assertEqual(progress["FutureModData"], source["FutureModData"])
        self.assertEqual(progress["Inventories"], source["Inventories"])
        self.assertTrue(all(row in self.logical()["accounts"] for row in original["accounts"]))

    def test_duplicate_empty(self):
        view = self.change("Duplicate", Name="Empty", Password="another", IncludeCharacters=False, IncludeStash=False)
        copy = next(a for a in view["Accounts"] if a["Name"] == "Empty")
        self.assertEqual(copy["Characters"], [])
        self.assertEqual(copy["StashTabs"], 0)

    def test_password_matches_both_upstream_verifier_formats(self):
        password = "Тест 🔑 password"
        self.change("Password", Password=password)
        with connect(self.path) as db:
            account = json.loads(db.execute("SELECT account FROM accounts WHERE id=?", (self.account,)).fetchone()[0])
        salt = base64.b64decode(account["PasswordSalt"])
        expected = base64.b64encode(hashlib.pbkdf2_hmac("sha256", password.encode(), salt, 50000, 32)).decode()
        digest = hashlib.sha256(password.encode("utf-16le")).hexdigest().upper().encode()
        client = base64.b64encode(hashlib.pbkdf2_hmac("sha256", digest, salt, 50000, 32)).decode()
        self.assertEqual(account["PasswordHash"], expected)
        self.assertEqual(account["ClientDigestHash"], client)

    def test_delete_removes_owned_data_but_archives_progress(self):
        self.change("Delete", Name="Alpha")
        remaining = self.logical()
        self.assertEqual(len(remaining["accounts"]), 1)
        self.assertEqual(remaining["accounts"][0][0], self.other)
        self.assertEqual(remaining["account_characters"], [])
        self.assertEqual(remaining["characters"], [])
        self.assertEqual([r[0] for r in remaining["stashes"]], ["AlphaOther"])
        self.assertEqual(remaining["deleted_characters"][0][0], "OriginalHero")

    def test_stale_revision_rolls_back(self):
        revision = self.account_view()["Revision"]
        with connect(self.path) as db:
            db.execute("UPDATE characters SET save='{}'")
        before = self.logical()
        with self.assertRaisesRegex(data.AccountError, "changed after"):
            data.run(self.path, self.root, {"Action": "Delete", "AccountId": self.account, "Name": "Alpha", "ExpectedRevision": revision})
        self.assertEqual(before, self.logical())

    def test_collision_or_bad_confirmation_never_changes_data(self):
        for action, values in (("Rename", {"Name": "AlphaOther"}), ("Delete", {"Name": "alpha"}),
                               ("Duplicate", {"Name": "Copy", "Password": "abcd", "IncludeCharacters": True, "CharacterNames": {self.char: "OriginalHero"}})):
            with self.subTest(action=action):
                before = self.logical()
                with self.assertRaises(data.AccountError):
                    self.change(action, **values)
                self.assertEqual(before, self.logical())

    def test_unsupported_storage_and_credentials_are_read_only(self):
        with connect(self.path) as db:
            db.execute("CREATE TABLE future_account_links(account TEXT)")
        self.assertFalse(self.query()["Writable"])
        with self.assertRaises(data.AccountError):
            self.change("Delete", Name="Alpha")

    def test_single_file_saves_never_had_updates_verified(self):
        self.assertTrue(data.run(self.path, self.root, {"Action": "List"})["Writable"])
        with connect(self.path) as db:
            db.executescript(UPDATES_VERIFIED)
        self.assertFalse(data.run(self.path, self.root, {"Action": "List"})["Writable"])

    def test_unfamiliar_password_contract_does_not_write(self):
        (self.root / "src/GameServer.Core/Accounts/AccountService.cs").write_text("new credential format", encoding="utf-8")
        before = self.logical()
        with self.assertRaisesRegex(data.AccountError, "format is unfamiliar"):
            self.change("Password", Password="password")
        self.assertEqual(before, self.logical())

    def test_duplicate_rolls_back_if_late_stash_insert_fails(self):
        # The transaction must undo the inserted account/characters if a later write fails.
        original = data.change
        def fail_late(db, accounts, request, root, schema_info=None):
            original(db, accounts, request, root, schema_info)
            raise data.AccountError("simulated commit failure")
        before = self.logical()
        data.change = fail_late
        try:
            with self.assertRaises(data.AccountError):
                self.change("Duplicate", Name="Rollback", Password="password", IncludeCharacters=True,
                            IncludeStash=True, CharacterNames={self.char: "RollbackHero"})
        finally:
            data.change = original
        self.assertEqual(before, self.logical())

    def test_rollback_guard_preserves_primary_error_on_auto_rollback_and_rollback_failure(self):
        # 1. Real SQLite ON CONFLICT ROLLBACK ends the transaction before the IntegrityError returns.
        with connect(self.path) as db:
            db.execute("CREATE TABLE rollback_probe(id INTEGER PRIMARY KEY ON CONFLICT ROLLBACK)")
            db.execute("INSERT INTO rollback_probe VALUES(1)")
        original_snapshot = data._snapshot
        def trigger_auto_rollback(db):
            try:
                db.execute("INSERT INTO rollback_probe VALUES(1)")
            finally:
                self.assertFalse(db.in_transaction)
        data._snapshot = trigger_auto_rollback
        try:
            with self.assertRaisesRegex(sqlite3.IntegrityError, "UNIQUE constraint failed"):
                data.run(self.path, self.root, {"Action": "Rename"})
        finally:
            data._snapshot = original_snapshot
            with connect(self.path) as db:
                db.execute("DROP TABLE rollback_probe")

        # 2. Explicit prior rollback leaves in_transaction False; primary error propagates unmasked.
        def auto_rolled_back(db):
            db.execute("ROLLBACK")
            self.assertFalse(db.in_transaction)
            raise data.AccountError("primary auto-rollback error")
        data._snapshot = auto_rolled_back
        try:
            with self.assertRaisesRegex(data.AccountError, "primary auto-rollback error"):
                self.query()
        finally:
            data._snapshot = original_snapshot

        # 3. Closed connection inside the transaction does not mask the primary error with ProgrammingError.
        def closed_db(db):
            db.close()
            raise data.AccountError("primary closed-db error")
        data._snapshot = closed_db
        try:
            with self.assertRaisesRegex(data.AccountError, "primary closed-db error"):
                self.query()
        finally:
            data._snapshot = original_snapshot

        # 4. Failing ROLLBACK while in_transaction is True does not mask the primary error.
        original_open = data.open_saves
        rollback_attempted = False
        class FailingRollbackConnection:
            def __init__(self, inner):
                self._inner = inner
            def __getattr__(self, name):
                return getattr(self._inner, name)
            @property
            def row_factory(self):
                return self._inner.row_factory
            @row_factory.setter
            def row_factory(self, value):
                self._inner.row_factory = value
            @property
            def in_transaction(self):
                return self._inner.in_transaction
            def execute(self, sql, *args):
                nonlocal rollback_attempted
                if sql == "ROLLBACK":
                    rollback_attempted = True
                    raise sqlite3.OperationalError("simulated rollback failure")
                return self._inner.execute(sql, *args)
            def close(self):
                self._inner.close()

        def open_failing_rollback(path, auth=None, write=False):
            return FailingRollbackConnection(original_open(path, auth, write))

        def fail_primary(db):
            raise data.AccountError("primary failure before rollback")

        data.open_saves = open_failing_rollback
        data._snapshot = fail_primary
        try:
            with self.assertRaisesRegex(data.AccountError, "primary failure before rollback"):
                self.query()
            self.assertTrue(rollback_attempted)
        finally:
            data.open_saves = original_open
            data._snapshot = original_snapshot

    def test_sql_names_are_parameters(self):
        before = self.logical()
        with self.assertRaises(data.AccountError):
            self.change("Rename", Name="'; DROP TABLE accounts; --")
        self.assertEqual(before, self.logical())

    def test_live_wal_browsing_and_writer_lock(self):
        with connect(self.path) as writer:
            writer.execute("PRAGMA journal_mode=WAL")
            writer.execute("BEGIN IMMEDIATE")
            self.assertTrue(self.query()["Writable"])
            before = self.logical()
            with self.assertRaisesRegex(sqlite3.OperationalError, "locked"):
                self.change("Delete", Name="Alpha")
            self.assertEqual(before, self.logical())

    def test_orphaned_destination_stash_is_never_overwritten(self):
        with connect(self.path) as db:
            db.execute("INSERT INTO stash_tabs VALUES('Copy',0,'[]')")
        before = self.logical()
        with self.assertRaisesRegex(data.AccountError, "retained stash"):
            self.change("Duplicate", Name="Copy", Password="password", IncludeCharacters=False, IncludeStash=True)
        self.assertEqual(before, self.logical())

    def test_pending_legacy_import_disables_writes(self):
        with connect(self.path) as db:
            db.execute("DELETE FROM meta")
        self.assertFalse(self.query()["Writable"])
        with self.assertRaises(data.AccountError):
            self.change("Rename", Name="Changed")

    def test_mismatched_identity_is_not_treated_as_an_empty_account(self):
        with connect(self.path) as db:
            db.execute("UPDATE accounts SET account='{}' WHERE id=?", (self.account,))
        with self.assertRaisesRegex(data.AccountError, "disagree"):
            self.query()

    def test_ignored_archive_insert_aborts_delete_and_preserves_live_save(self):
        with connect(self.path) as db:
            db.executescript("""
                DROP TABLE deleted_characters;
                CREATE TABLE deleted_characters(name TEXT, deleted_utc TEXT, save TEXT, UNIQUE(name) ON CONFLICT IGNORE);
                INSERT INTO deleted_characters VALUES('OriginalHero', '2025-01-01T00:00:00Z', '{}');
            """)
        self.assertTrue(self.query()["Writable"])
        before = self.logical()
        with self.assertRaisesRegex(data.AccountError, "Could not archive character progress"):
            self.change("Delete", Name="Alpha")
        self.assertEqual(before, self.logical())

    def test_non_text_save_blob_rejected(self):
        with connect(self.path) as db:
            db.execute("UPDATE characters SET save = X'010203'")
        with self.assertRaisesRegex(data.AccountError, "not text"):
            self.query()
        # In SQLite TEXT affinity, numeric literal 123 is stored as text "123" (not a JSON object).
        with connect(self.path) as db:
            db.execute("UPDATE characters SET save = 123")
        with self.assertRaisesRegex(data.AccountError, "not an object"):
            self.query()
        # In non-STRICT SQLite, ANY has NUMERIC affinity (no TEXT coercion), so numeric 123 stays non-text.
        with connect(self.path) as db:
            db.executescript("DROP TABLE characters; CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE, save ANY); INSERT INTO characters VALUES('OriginalHero', 123);")
        with self.assertRaisesRegex(data.AccountError, "not text"):
            self.query()

    def test_archive_replace_conflict_and_cascading_fk_preserve_live_saves(self):
        # Two characters sharing the same deleted_utc under UNIQUE(deleted_utc) ON CONFLICT REPLACE.
        char2 = str(uuid.uuid4())
        with connect(self.path) as db:
            c2 = {"Id": char2, "AccountId": self.account, "Name": "SecondHero", "Class": 3, "Level": 10,
                  "League": "Standard", "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-02-01T00:00:00Z", "HardcoreDeath": None}
            db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (char2, self.account, "SecondHero", c2["CreatedUtc"], json.dumps(c2)))
            db.execute("INSERT INTO characters VALUES(?,?)", ("SecondHero", "{}"))
            db.executescript("""
                DROP TABLE deleted_characters;
                CREATE TABLE deleted_characters(name TEXT, deleted_utc TEXT, save TEXT, UNIQUE(deleted_utc) ON CONFLICT REPLACE);
            """)
        real_dt = data.dt.datetime
        class FrozenDatetime(real_dt):
            @classmethod
            def now(cls, tz=None):
                return real_dt(2026, 6, 1, 0, 0, 0, tzinfo=tz)
        data.dt.datetime = FrozenDatetime
        try:
            self.assertTrue(self.query()["Writable"])
            before = self.logical()
            with self.assertRaisesRegex(data.AccountError, "Could not archive character progress"):
                self.change("Delete", Name="Alpha")
            self.assertEqual(before, self.logical())
        finally:
            data.dt.datetime = real_dt

        # Cascading FK on deleted_characters marks the layout read-only and blocks Delete.
        with connect(self.path) as db:
            db.executescript("""
                DROP TABLE deleted_characters;
                CREATE TABLE deleted_characters(name TEXT REFERENCES characters(name) ON DELETE CASCADE, deleted_utc TEXT, save TEXT);
            """)
        before = self.logical()
        self.assertFalse(self.query()["Writable"])
        with self.assertRaises(data.AccountError):
            self.change("Delete", Name="Alpha")
        self.assertEqual(before, self.logical())

    def test_non_text_account_character_and_stash_owner_rejected(self):
        cases = (
            ("UPDATE accounts SET account = X'010203' WHERE id = '" + self.account + "'", "accounts.account"),
            ("UPDATE accounts SET id = X'010203' WHERE id = '" + self.account + "'", "accounts.id"),
            ("UPDATE account_characters SET character = X'010203' WHERE id = '" + self.char + "'", "account_characters"),
            ("UPDATE stashes SET account = X'010203' WHERE account = 'Alpha'", "stashes"),
            ("UPDATE stash_tabs SET account = X'010203' WHERE account = 'Alpha'", "stash_tabs"),
        )
        for sql, label in cases:
            with self.subTest(table=label):
                with tempfile.TemporaryDirectory(prefix="waypoint-nontext-") as tmp:
                    copy_path = Path(tmp) / "saves.db"
                    copy_path.write_bytes(self.path.read_bytes())
                    with connect(copy_path) as db:
                        db.execute(sql)
                    with self.assertRaisesRegex(data.AccountError, "not text"):
                        data.run(copy_path, self.root, {"Action": "List"})

    def test_symlink_database_is_rejected(self):
        alias = self.root / "alias.db"
        try:
            alias.symlink_to(self.path)
        except OSError:
            self.skipTest("Creating symlinks is unavailable without changing Windows settings")
        with self.assertRaisesRegex(data.AccountError, "Redirected"):
            data.run(alias, self.root, {"Action": "List"})


# LocalExile's sql/base/ from the database split on (LocalExile/LocalExile#758), with the updates table its SqlUpdater keeps.
UPDATES = "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL,state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL) STRICT;"
# Its cache of the SQL files already hashed, in each database once a server that keeps one has started (LocalExile d22ffecab).
UPDATES_VERIFIED = "CREATE TABLE updates_verified(name TEXT PRIMARY KEY,path TEXT NOT NULL,size INTEGER NOT NULL,mtime_ticks INTEGER NOT NULL,hash TEXT NOT NULL,verified_utc INTEGER NOT NULL) STRICT;"


def changed_updates_verified():
    """The table with one thing changed: a column more, a type, the key, a generated column more, a foreign key, a column
    generated, the order. None is the one Waypoint knows."""
    return (UPDATES_VERIFIED.replace(") STRICT", ",future TEXT) STRICT"), UPDATES_VERIFIED.replace("size INTEGER", "size TEXT"),
            UPDATES_VERIFIED.replace("name TEXT PRIMARY KEY,path TEXT NOT NULL", "name TEXT NOT NULL,path TEXT PRIMARY KEY"),
            UPDATES_VERIFIED.replace(") STRICT", ",g TEXT GENERATED ALWAYS AS (hash) VIRTUAL) STRICT"),
            UPDATES_VERIFIED.replace("path TEXT NOT NULL", "path TEXT NOT NULL REFERENCES updates(name)"),
            UPDATES_VERIFIED.replace("hash TEXT NOT NULL", "hash TEXT NOT NULL AS (path) STORED"),
            UPDATES_VERIFIED.replace("path TEXT NOT NULL,size INTEGER NOT NULL", "size INTEGER NOT NULL,path TEXT NOT NULL"))


def check_changed_auth_tables(test):
    """Another column type in accounts or updates of auth.db stops changes and registration."""
    def remake(table, ddl):
        with connect(test.auth) as db:
            db.executescript(f"ALTER TABLE {table} RENAME TO kept;{ddl};INSERT INTO {table} SELECT * FROM kept;DROP TABLE kept;")
    for table, column in (("accounts", "account TEXT"), ("updates", "speed_ms INTEGER")):
        with connect(test.auth) as db:
            ddl = db.execute("SELECT sql FROM sqlite_master WHERE name=?", (table,)).fetchone()[0]
        with test.subTest(table=table):
            remake(table, ddl.replace(column, column.split()[0] + " ANY"))
            view = test.run_request({"Action": "List"})
            test.assertFalse(view["Writable"])
            test.assertFalse(view["CanRegister"])
            remake(table, ddl)
            test.assertTrue(test.run_request({"Action": "List"})["Writable"])


def check_missing_column(test, path, table, column):
    with test.subTest(table=table):
        with connect(path) as db:
            db.execute(f"ALTER TABLE {table} RENAME COLUMN {column} TO other")
        with test.assertRaisesRegex(data.AccountError, "layout is not supported"):
            test.run_request({"Action": "List"})
        with connect(path) as db:
            db.execute(f"ALTER TABLE {table} RENAME COLUMN other TO {column}")


AUTH_SCHEMA = UPDATES + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
CHARACTERS_SCHEMA = UPDATES + '''
    CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;
    CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,PRIMARY KEY(owner,friend),CHECK(owner<>friend)) STRICT;
    CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;
    CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;
    CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;
    CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;
    CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;'''


class SplitLayoutTests(unittest.TestCase):
    """characters.db with the accounts in auth.db, as the servers keep them after the split."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="waypoint-split-")
        self.root = Path(self.temp.name)
        (self.root / "data").mkdir()
        self.characters, self.auth = self.root / "data/characters.db", self.root / "data/auth.db"
        self.account, self.other, self.char = (str(uuid.uuid4()) for _ in range(3))
        with connect(self.auth) as db:
            db.executescript(AUTH_SCHEMA)
            for identity, name in ((self.account, "Alpha"), (self.other, "Beta")):
                record = {"Id": identity, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (identity, name, json.dumps(record)))
        with connect(self.characters) as db:
            db.executescript(CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture');")
            char = {"Id": self.char, "AccountId": self.account, "Name": "Hero", "Class": 3, "Level": 12, "League": "Standard",
                    "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-01-02T00:00:00Z", "PortraitFrame": 2}
            db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (self.char, self.account, "Hero", char["CreatedUtc"], json.dumps(char)))
            db.execute("INSERT INTO characters VALUES(?,?)", ("Hero", json.dumps({"MainAscendancy": {"Selection": {"Family": "Normal", "Id": "Witch3"}}})))
            db.execute("INSERT INTO stashes VALUES(?,?)", ("Alpha", '{"Gold":1}'))
            db.execute("INSERT INTO stash_tabs VALUES(?,?,?)", ("Alpha", 0, "[]"))
            db.execute("INSERT INTO account_friends VALUES(?,?)", (self.account, self.other))
            db.execute("INSERT INTO account_friends VALUES(?,?)", (self.other, self.account))
        # The client tables are in client.db; data/tables/ comes only from a full extraction.
        with connect(self.root / "data/client.db") as db:
            db.execute("CREATE TABLE Ascendancy(_row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, LeagueName TEXT)")
            db.execute("INSERT INTO Ascendancy VALUES(0,'Witch3','Elementalist','Harbinger')")

    def tearDown(self):
        self.temp.cleanup()

    def run_request(self, request):
        return data.run(self.characters, self.root, request, self.auth)

    def test_listing_and_changes_span_both_databases(self):
        before = (self.characters.read_bytes(), self.auth.read_bytes())
        view = self.run_request({"Action": "List"})
        self.assertEqual(before, (self.characters.read_bytes(), self.auth.read_bytes()))
        self.assertTrue(view["Writable"], view["Notice"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        self.assertEqual(alpha["Characters"][0]["Ascendancy"], "Elementalist")
        alpha = next(a for a in self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"],
                                                  "Name": "Gamma"})["Accounts"] if a["Id"] == self.account)
        with connect(self.auth) as db:
            self.assertEqual(db.execute("SELECT name FROM accounts WHERE id=?", (self.account,)).fetchone()[0], "Gamma")
        with connect(self.characters) as db:
            self.assertEqual([r[0] for r in db.execute("SELECT account FROM stashes UNION ALL SELECT account FROM stash_tabs")], ["Gamma", "Gamma"])
        self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
        with connect(self.auth) as db:
            self.assertEqual([r[0] for r in db.execute("SELECT name FROM accounts")], ["Beta"])
        with connect(self.characters) as db:
            for table in ("account_characters", "characters", "stashes", "stash_tabs", "account_friends"):
                self.assertEqual(db.execute('SELECT count(*) FROM "' + table + '"').fetchone()[0], 0, table)
            self.assertEqual(db.execute("SELECT name FROM deleted_characters").fetchone()[0], "Hero")

    def test_only_the_known_updates_verified_table_stays_writable(self):
        for path in (self.auth, self.characters):
            with connect(path) as db:
                db.executescript(UPDATES_VERIFIED)
            view = self.run_request({"Action": "List"})
            self.assertTrue(view["Writable"], view["Notice"])
            self.assertTrue(view["CanRegister"])
        # In auth.db another shape also stops registration, which writes there.
        for path, can_register in ((self.auth, False), (self.characters, True)):
            for changed in changed_updates_verified():
                with self.subTest(database=path.name, ddl=changed):
                    with connect(path) as db:
                        db.executescript("DROP TABLE updates_verified;" + changed)
                    view = self.run_request({"Action": "List"})
                    self.assertFalse(view["Writable"])
                    self.assertEqual(view["CanRegister"], can_register)
            with connect(path) as db:
                db.executescript("DROP TABLE updates_verified;" + UPDATES_VERIFIED)
        self.assertTrue(self.run_request({"Action": "List"})["Writable"])

    def test_changed_auth_tables_are_read_only(self):
        check_changed_auth_tables(self)

    def test_missing_account_or_character_column_is_not_supported(self):
        check_missing_column(self, self.auth, "accounts", "account")
        check_missing_column(self, self.characters, "characters", "save")

    def test_unfamiliar_split_layout_is_read_only(self):
        with connect(self.auth) as db:
            db.execute("CREATE TABLE future_sessions(id TEXT)")
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        with self.assertRaises(data.AccountError):
            self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"})
        with connect(self.characters) as db:
            db.execute("CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT,account TEXT)")
        with self.assertRaisesRegex(data.AccountError, "not supported"):
            self.run_request({"Action": "List"})

    def test_misplaced_main_table_in_auth_allows_read_only_inspection(self):
        for table in ("account_characters", "characters"):
            with self.subTest(table=table):
                with connect(self.characters) as db:
                    ddl = db.execute("SELECT sql FROM sqlite_master WHERE type='table' AND name=?", (table,)).fetchone()[0]
                    rows = db.execute('SELECT * FROM "' + table + '"').fetchall()
                    db.execute('DROP TABLE "' + table + '"')
                with connect(self.auth) as db:
                    db.execute(ddl)
                    if rows:
                        placeholders = ",".join("?" for _ in rows[0])
                        db.executemany('INSERT INTO "' + table + '" VALUES(' + placeholders + ')', rows)
                try:
                    before = (self.characters.read_bytes(), self.auth.read_bytes())
                    view = self.run_request({"Action": "List"})
                    self.assertFalse(view["Writable"])
                    self.assertFalse(view["CanRegister"])
                    alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
                    self.assertEqual([c["Name"] for c in alpha["Characters"]], ["Hero"])
                    self.assertTrue(alpha["Characters"][0]["HasProgress"])
                    with self.assertRaises(data.AccountError):
                        self.run_request({"Action": "Rename", "AccountId": self.account,
                                          "ExpectedRevision": alpha["Revision"], "Name": "Blocked"})
                    self.assertEqual(before, (self.characters.read_bytes(), self.auth.read_bytes()))
                finally:
                    with connect(self.auth) as db:
                        db.execute('DROP TABLE "' + table + '"')
                    with connect(self.characters) as db:
                        db.execute(ddl)
                        if rows:
                            placeholders = ",".join("?" for _ in rows[0])
                            db.executemany('INSERT INTO "' + table + '" VALUES(' + placeholders + ')', rows)

    def test_missing_optional_main_table_keeps_read_only_inspection(self):
        with connect(self.characters) as db:
            db.execute("DROP TABLE account_friends")
        before = (self.characters.read_bytes(), self.auth.read_bytes())
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertTrue(view["CanRegister"])
        self.assertEqual(before, (self.characters.read_bytes(), self.auth.read_bytes()))

    def test_misplaced_main_table_missing_required_column_rejected_even_with_zero_characters(self):
        with connect(self.characters) as db:
            db.execute("DELETE FROM account_characters")
            db.execute("DELETE FROM characters")
        for table, ddl in (
            ("characters", "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE, other TEXT) STRICT"),
            ("account_characters", "CREATE TABLE account_characters(id TEXT PRIMARY KEY, account_id TEXT NOT NULL, name TEXT NOT NULL, created_utc TEXT NOT NULL, league TEXT NOT NULL) STRICT"),
        ):
            with self.subTest(table=table):
                with connect(self.characters) as db:
                    orig_ddl = db.execute("SELECT sql FROM sqlite_master WHERE type='table' AND name=?", (table,)).fetchone()[0]
                    db.execute('DROP TABLE "' + table + '"')
                with connect(self.auth) as db:
                    db.execute(ddl)
                try:
                    with self.assertRaisesRegex(data.AccountError, "layout is not supported"):
                        self.run_request({"Action": "List"})
                finally:
                    with connect(self.auth) as db:
                        db.execute('DROP TABLE "' + table + '"')
                    with connect(self.characters) as db:
                        db.execute(orig_ddl)

    def test_shadowing_view_or_case_variant_rejected(self):
        cases = (
            ("main_accounts_table", None,
             "CREATE TABLE Accounts(id TEXT PRIMARY KEY, name TEXT, account TEXT) STRICT",
             "DROP TABLE Accounts"),
            ("main_accounts_view", None,
             "CREATE VIEW accounts AS SELECT '' AS id, '' AS name, '{}' AS account WHERE 0",
             "DROP VIEW accounts"),
            ("main_characters_view_shadowing_auth", "characters",
             "CREATE VIEW characters AS SELECT '' AS name, '{}' AS save WHERE 0",
             "DROP VIEW characters"),
            ("main_account_characters_case_variant_shadowing_auth", "account_characters",
             "CREATE TABLE Account_Characters(id TEXT PRIMARY KEY, account_id TEXT, name TEXT, created_utc TEXT, character TEXT) STRICT",
             "DROP TABLE Account_Characters"),
        )
        for label, move_table, main_ddl, main_drop in cases:
            with self.subTest(case=label):
                orig_ddl, rows = None, []
                if move_table:
                    with connect(self.characters) as db:
                        orig_ddl = db.execute("SELECT sql FROM sqlite_master WHERE type='table' AND name=?", (move_table,)).fetchone()[0]
                        rows = db.execute('SELECT * FROM "' + move_table + '"').fetchall()
                        db.execute('DROP TABLE "' + move_table + '"')
                    with connect(self.auth) as db:
                        db.execute(orig_ddl)
                        if rows:
                            db.executemany('INSERT INTO "' + move_table + '" VALUES(' + ",".join("?" for _ in rows[0]) + ')', rows)
                with connect(self.characters) as db:
                    db.execute(main_ddl)
                try:
                    with self.assertRaisesRegex(data.AccountError, "layout is not supported"):
                        self.run_request({"Action": "List"})
                finally:
                    with connect(self.characters) as db:
                        db.execute(main_drop)
                    if move_table:
                        with connect(self.auth) as db:
                            db.execute('DROP TABLE "' + move_table + '"')
                        with connect(self.characters) as db:
                            db.execute(orig_ddl)
                            if rows:
                                db.executemany('INSERT INTO "' + move_table + '" VALUES(' + ",".join("?" for _ in rows[0]) + ')', rows)

    def test_sqlite_prefix_user_table_is_not_ignored_as_internal(self):
        with connect(self.characters) as db:
            db.execute("CREATE TABLE sqliteAudit(id INTEGER PRIMARY KEY)")
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertTrue(view["CanRegister"])
        with connect(self.characters) as db:
            db.execute("DROP TABLE sqliteAudit")
        with connect(self.auth) as db:
            db.execute("CREATE TABLE sqliteAudit(id INTEGER PRIMARY KEY)")
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertFalse(view["CanRegister"])

    def test_meta_missing_key_column_degrades_to_read_only(self):
        with connect(self.characters) as db:
            db.executescript("DROP TABLE meta; CREATE TABLE meta(other TEXT NOT NULL) STRICT;")
        before = (self.characters.read_bytes(), self.auth.read_bytes())
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertFalse(view["CanRegister"])
        self.assertEqual(len(view["Accounts"]), 2)
        self.assertEqual(before, (self.characters.read_bytes(), self.auth.read_bytes()))

    def test_auth_incoming_fk_marks_layout_and_can_register_false(self):
        with connect(self.auth) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE updates;"
                "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL REFERENCES accounts(missing_column),state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL) STRICT;"
            )
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertFalse(view["CanRegister"])

    def test_metadata_queries_are_not_duplicated_on_read_only_split_json_list(self):
        import collections
        with connect(self.auth) as db:
            db.executescript(UPDATES_VERIFIED)
        with connect(self.characters) as db:
            db.executescript(UPDATES_VERIFIED + "CREATE TABLE future_unknown(id INTEGER PRIMARY KEY) STRICT;")
        counts = collections.Counter()
        can_reg_queries = []
        active = {"can_reg": False}
        with closing(data.open_saves(self.characters, self.auth, write=False)) as db:
            db.row_factory = sqlite3.Row
            db.execute("BEGIN")
            def cb(sql):
                norm = " ".join(sql.split())
                if active["can_reg"]:
                    can_reg_queries.append(norm)
                if any(k in norm for k in ("sqlite_master", "table_info", "foreign_key_list", "table_list", "table_xinfo", "index_list", "index_info", "index_xinfo", "accounts_imported")):
                    counts[norm] += 1
            db.set_trace_callback(cb)
            try:
                accounts, writable, schema_info = data._snapshot(db)
                self.assertFalse(writable)
                active["can_reg"] = True
                can_reg = data.can_register_accounts(db, accounts, writable, schema_info)
                active["can_reg"] = False
                self.assertTrue(can_reg)
            finally:
                db.set_trace_callback(None)
                db.execute("ROLLBACK")
        self.assertTrue(counts, "expected metadata queries to be traced")
        self.assertEqual(can_reg_queries, [], f"expected 0 SQL queries in can_register_accounts: {can_reg_queries}")
        dups = {k: v for k, v in counts.items() if v > 1}
        self.assertEqual(dups, {}, f"duplicate metadata queries on read-only split JSON List: {dups}")

    def test_stashes_missing_required_column_raises_account_error(self):
        for table, bad_ddl in (
            ("stashes", "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE) STRICT"),
            ("stash_tabs", "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE, tab INTEGER NOT NULL) STRICT"),
            ("stash_tabs", "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE, items TEXT NOT NULL) STRICT"),
        ):
            with self.subTest(table=table, ddl=bad_ddl):
                with connect(self.characters) as db:
                    orig_ddl = db.execute("SELECT sql FROM sqlite_master WHERE type='table' AND name=?", (table,)).fetchone()[0]
                    rows = db.execute('SELECT * FROM "' + table + '"').fetchall()
                    db.execute('DROP TABLE "' + table + '"')
                    db.execute(bad_ddl)
                try:
                    with self.assertRaisesRegex(data.AccountError, "layout is not supported"):
                        self.run_request({"Action": "List"})
                finally:
                    with connect(self.characters) as db:
                        db.execute('DROP TABLE "' + table + '"')
                        db.execute(orig_ddl)
                        if rows:
                            db.executemany('INSERT INTO "' + table + '" VALUES(' + ",".join("?" for _ in rows[0]) + ')', rows)


RELATIONAL_CHARACTERS_SCHEMA = UPDATES + '''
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
    CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;'''


class RelationalLayoutTests(unittest.TestCase):
    """Relational characters.db with accounts in auth.db (2026_11_11_181109_relational_saves.sql)."""

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix="waypoint-relational-")
        self.root = Path(self.temp.name)
        (self.root / "data").mkdir()
        service = self.root / "src/GameServer.Core/Accounts/AccountService.cs"
        service.parent.mkdir(parents=True)
        service.write_text("Pbkdf2(pw, Convert.FromBase64String(salt), 50_000, HashAlgorithmName.SHA256, 32)\n"
                           "SHA256.HashData(Encoding.Unicode.GetBytes(password))\nHash(Convert.ToHexString(digest), salt)", encoding="utf-8")
        self.characters, self.auth = self.root / "data/characters.db", self.root / "data/auth.db"
        self.account, self.other, self.char = (str(uuid.uuid4()) for _ in range(3))
        with connect(self.auth) as db:
            db.executescript(AUTH_SCHEMA)
            for identity, name in ((self.account, "Alpha"), (self.other, "Beta")):
                record = {"Id": identity, "Name": name, "PasswordHash": "private-verifier", "PasswordSalt": "private-salt", "CreatedUtc": "2026-01-01T00:00:00Z", "ScionUnlocked": False}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (identity, name, json.dumps(record)))
        with connect(self.characters) as db:
            db.executescript(RELATIONAL_CHARACTERS_SCHEMA +
                             "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
            db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                       (self.char, self.account, "Hero", 3, 77, "Standard", "1_1_1",
                        "2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z", "1_1_town", 0, 2, None, None, None))
            # Deleted save with the same name (different casing) and an older ascendancy must not shadow the active save.
            old_save = db.execute("INSERT INTO character_saves(name,deleted_utc,has_inventories) VALUES(?,?,1)",
                                  ("hero", "2025-12-31T00:00:00Z")).lastrowid
            db.execute("INSERT INTO character_ascendancies VALUES(?,?,?,?)", (old_save, "Normal", "Witch1", "3.29.3c"))
            save_id = db.execute("INSERT INTO character_saves(name,deleted_utc,has_inventories,vitals_character,vitals_session,vitals_retired,future_col) VALUES(?,NULL,1,?,?,0,?)",
                                 ("Hero", self.char, str(uuid.uuid4()), "keep-me")).lastrowid
            db.execute("INSERT INTO character_ascendancies VALUES(?,?,?,?)", (save_id, "Normal", "Witch3", "3.29.3c"))
            db.execute("INSERT INTO character_module_data VALUES(?,?,?)", (save_id, "Core/Game", '{"x":1}'))
            body_id = db.execute("INSERT INTO items(character,stash,inventory,role,parent,ord,type) VALUES(?,NULL,1,'placed',NULL,0,100)", (save_id,)).lastrowid
            gem_id = db.execute("INSERT INTO items(character,stash,inventory,role,parent,ord,type) VALUES(?,NULL,1,'socketed',?,0,200)", (save_id, body_id)).lastrowid
            db.execute("INSERT INTO item_mods VALUES(?,?,?,?,?)", (body_id, 0, "ModA", 0, "[1]"))
            db.execute("INSERT INTO item_skin_transfers VALUES(?,?)", (body_id, '{"Type":999}'))
            self.assertGreater(gem_id, body_id)
            for acct_key in ("Alpha", "Alpha (Allflame)", "guild:Alpha", "Beta"):
                sid = db.execute("INSERT INTO stash_saves(account,last_tab,next_item_id,gold) VALUES(?,0,2,50)", (acct_key,)).lastrowid
                db.execute("INSERT INTO stash_tab_headers VALUES(?,0,'Main',0)", (sid,))
                if acct_key == "Alpha":
                    db.execute("INSERT INTO stash_tab_headers VALUES(?,1,'DeletedFolder',1)", (sid,))
                    s_item = db.execute("INSERT INTO items(character,stash,inventory,role,parent,ord,type) VALUES(NULL,?,0,'placed',NULL,0,300)", (sid,)).lastrowid
                    db.execute("INSERT INTO item_mods VALUES(?,?,?,?,?)", (s_item, 0, "StashMod", 0, "[7]"))
            db.execute("INSERT INTO account_friends VALUES(?,?)", (self.account, self.other))
        with connect(self.root / "data/client.db") as db:
            db.execute("CREATE TABLE Ascendancy(_row INTEGER PRIMARY KEY, Id TEXT, Name TEXT, LeagueName TEXT)")
            db.execute("INSERT INTO Ascendancy VALUES(0,'Witch1','Occultist','BogShaman'),(1,'Witch3','Elementalist','Harbinger')")

    def tearDown(self):
        self.temp.cleanup()

    def run_request(self, request):
        return data.run(self.characters, self.root, request, self.auth)

    def test_relational_list_rename_duplicate_and_delete(self):
        before = (self.characters.read_bytes(), self.auth.read_bytes())
        view = self.run_request({"Action": "List"})
        self.assertEqual(before, (self.characters.read_bytes(), self.auth.read_bytes()))
        self.assertTrue(view["Writable"], view["Notice"])
        self.assertTrue(view["CanRegister"])
        serialized = json.dumps(view)
        self.assertNotIn("private-verifier", serialized)
        self.assertNotIn("private-salt", serialized)
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        self.assertEqual(alpha["Characters"][0]["Ascendancy"], "Elementalist")
        self.assertEqual(alpha["Characters"][0]["Level"], 77)
        self.assertEqual(alpha["StashTabs"], 3)

        # Duplicate with characters, nested socketed items, mods, skin transfers, and stash.
        dup_view = self.run_request({
            "Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"],
            "Name": "Copy", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": True,
            "CharacterNames": {self.char: "CopiedHero"},
        })
        copy = next(a for a in dup_view["Accounts"] if a["Name"] == "Copy")
        self.assertEqual(copy["Characters"][0]["Ascendancy"], "Elementalist")
        self.assertEqual(copy["StashTabs"], 3)
        with connect(self.characters) as db:
            row = db.execute("SELECT id, vitals_character, vitals_session, future_col FROM character_saves WHERE name='CopiedHero' AND deleted_utc IS NULL").fetchone()
            self.assertIsNotNone(row)
            self.assertIsNone(row[1])
            self.assertIsNone(row[2])
            self.assertEqual(row[3], "keep-me")
            items = db.execute("SELECT id, role, parent FROM items WHERE character=? ORDER BY id", (row[0],)).fetchall()
            self.assertEqual(len(items), 2)
            self.assertEqual(items[1][2], items[0][0])
            self.assertEqual(db.execute("SELECT count(*) FROM item_mods WHERE item=?", (items[0][0],)).fetchone()[0], 1)
            self.assertEqual(db.execute("SELECT count(*) FROM item_skin_transfers WHERE target=?", (items[0][0],)).fetchone()[0], 1)

        # Rename moves all owned stashes.
        alpha = next(a for a in dup_view["Accounts"] if a["Id"] == self.account)
        renamed_view = self.run_request({
            "Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma",
        })
        with connect(self.characters) as db:
            stashes = {r[0] for r in db.execute("SELECT account FROM stash_saves")}
            self.assertTrue({"Gamma", "Gamma (Allflame)", "guild:Gamma", "Copy", "Beta"} <= stashes)

        # Delete archives character_saves via deleted_utc and removes account/stash/friends.
        gamma = next(a for a in renamed_view["Accounts"] if a["Id"] == self.account)
        self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": gamma["Revision"], "Name": "Gamma"})
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM account_characters WHERE account_id=?", (self.account,)).fetchone()[0], 0)
            self.assertIsNotNone(db.execute("SELECT deleted_utc FROM character_saves WHERE name='Hero'").fetchone()[0])
            self.assertEqual(db.execute("SELECT count(*) FROM stash_saves WHERE account LIKE 'Gamma%' OR account LIKE 'guild:Gamma%'").fetchone()[0], 0)
            self.assertEqual(db.execute("SELECT count(*) FROM account_friends").fetchone()[0], 0)

    def test_relational_updates_verified_table_stays_writable(self):
        for path in (self.characters, self.auth):
            with connect(path) as db:
                db.executescript(UPDATES_VERIFIED + "INSERT INTO updates_verified VALUES('a.sql','sql/a.sql',1,2,'h',3);")
        view = self.run_request({"Action": "List"})
        self.assertTrue(view["Writable"], view["Notice"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
        for path in (self.characters, self.auth):
            with connect(path) as db:
                self.assertEqual(db.execute("SELECT * FROM updates_verified").fetchall(), [("a.sql", "sql/a.sql", 1, 2, "h", 3)])

    def test_relational_updates_verified_of_another_shape_is_read_only(self):
        # In auth.db it also stops registration, which writes there.
        for path, can_register in ((self.characters, True), (self.auth, False)):
            for changed in changed_updates_verified():
                with self.subTest(database=path.name, ddl=changed):
                    with connect(path) as db:
                        db.executescript(changed)
                    view = self.run_request({"Action": "List"})
                    self.assertFalse(view["Writable"])
                    self.assertEqual(view["CanRegister"], can_register)
                    with connect(path) as db:
                        db.execute("DROP TABLE updates_verified")
        self.assertTrue(self.run_request({"Action": "List"})["Writable"])

    def test_relational_changed_auth_tables_are_read_only(self):
        check_changed_auth_tables(self)

    def test_relational_missing_account_column_is_not_supported(self):
        check_missing_column(self, self.auth, "accounts", "account")

    def test_view_named_like_an_sqlite_function_is_only_an_unknown_view(self):
        with connect(self.characters) as db:
            db.executescript(UPDATES_VERIFIED + "CREATE VIEW pragma_table_xinfo AS SELECT 1 a;")
        view = self.run_request({"Action": "List"})
        self.assertTrue(view["Accounts"])
        self.assertFalse(view["Writable"])

    def test_updates_verified_does_not_stand_in_for_updates_in_auth(self):
        with connect(self.auth) as db:
            db.executescript("DROP TABLE updates;" + UPDATES_VERIFIED)
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertFalse(view["CanRegister"])

    def test_relational_single_database_accepts_only_the_known_updates_verified(self):
        with connect(self.auth) as db:
            accounts = db.execute("SELECT * FROM accounts").fetchall()
        with connect(self.characters) as db:
            db.executescript("CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;" + UPDATES_VERIFIED)
            db.executemany("INSERT INTO accounts VALUES(?,?,?)", accounts)
        view = data.run(self.characters, self.root, {"Action": "List"})
        self.assertTrue(view["Writable"], view["Notice"])
        for changed in changed_updates_verified():
            with self.subTest(ddl=changed):
                with connect(self.characters) as db:
                    db.executescript("DROP TABLE updates_verified;" + changed)
                view = data.run(self.characters, self.root, {"Action": "List"})
                self.assertFalse(view["Writable"])
                self.assertFalse(view["CanRegister"])

    def test_relational_missing_migration_or_unknown_table_is_read_only(self):
        # Fresh relational DB created by GameServer.Host (accounts_imported set, no legacy JSON rows) stays writable
        # before Gateway first runs SaveRows.Migrate.
        with connect(self.characters) as db:
            db.execute("DELETE FROM meta WHERE key='relational_saves'")
        fresh = self.run_request({"Action": "List"})
        self.assertTrue(fresh["Writable"])
        self.assertTrue(fresh["CanRegister"])

        # Pending migration (unmigrated legacy JSON row present without relational_saves marker) degrades to read-only
        # and refuses writes without touching either database file.
        with connect(self.characters) as db:
            db.execute("INSERT INTO characters VALUES('LegacyHero','{}')")
        ro = self.run_request({"Action": "List"})
        self.assertFalse(ro["Writable"])
        alpha = next(a for a in ro["Accounts"] if a["Id"] == self.account)
        before = (self.characters.read_bytes(), self.auth.read_bytes())
        with self.assertRaises(data.AccountError):
            self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Blocked"})
        self.assertEqual(before, (self.characters.read_bytes(), self.auth.read_bytes()))

        with connect(self.characters) as db:
            db.execute("DELETE FROM characters")
            db.execute("INSERT INTO meta VALUES('relational_saves','1')")
            db.execute("CREATE TABLE future_unknown(id INTEGER PRIMARY KEY)")
        unknown_view = self.run_request({"Action": "List"})
        self.assertFalse(unknown_view["Writable"])
        # Creating a new account delegates to LocalExile itself and only writes to auth.db, so unfamiliar
        # characters.db tables do not disable registration while auth.db and accounts_imported are valid.
        self.assertTrue(unknown_view["CanRegister"])

        # An unfamiliar table in auth.db disables both direct writes and registration.
        with connect(self.auth) as db:
            db.execute("CREATE TABLE future_auth(id TEXT PRIMARY KEY)")
        bad_auth = self.run_request({"Action": "List"})
        self.assertFalse(bad_auth["Writable"])
        self.assertFalse(bad_auth["CanRegister"])

        # Tables starting with 'sqlite' without the reserved 'sqlite_' prefix are also unfamiliar.
        with connect(self.auth) as db:
            db.execute("DROP TABLE future_auth")
        with connect(self.characters) as db:
            db.execute("DROP TABLE future_unknown")
            db.execute("CREATE TABLE sqliteAudit(id INTEGER PRIMARY KEY)")
        sq_main = self.run_request({"Action": "List"})
        self.assertFalse(sq_main["Writable"])
        self.assertTrue(sq_main["CanRegister"])
        with connect(self.characters) as db:
            db.execute("DROP TABLE sqliteAudit")
            db.executescript("DROP TABLE meta; CREATE TABLE meta(other TEXT NOT NULL) STRICT;")
        no_key = self.run_request({"Action": "List"})
        self.assertFalse(no_key["Writable"])
        self.assertFalse(no_key["CanRegister"])
        with connect(self.characters) as db:
            db.executescript("DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT; INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
            db.execute("CREATE VIEW accounts AS SELECT '' AS id, '' AS name, '{}' AS account WHERE 0")
        with self.assertRaisesRegex(data.AccountError, "layout is not supported"):
            self.run_request({"Action": "List"})

    def test_relational_accounts_fk_blocks_delete_and_preserves_other_account(self):
        # Single-file relational DB where accounts.name has ON DELETE CASCADE to account_characters(name).
        single = self.root / "data/single-rel-fk.db"
        alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
        alpha_char, beta_char = str(uuid.uuid4()), str(uuid.uuid4())
        with connect(single) as db:
            db.executescript(RELATIONAL_CHARACTERS_SCHEMA +
                             "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                             "CREATE TABLE accounts(id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE REFERENCES account_characters(name) ON DELETE CASCADE, account TEXT NOT NULL) STRICT;")
            for cid, aid, cname in ((alpha_char, alpha_id, "Alpha"), (beta_char, beta_id, "Beta")):
                db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                           (cid, aid, cname, 3, 10, "Standard", "1_1_1",
                            "2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z", "1_1_town", 0, 0, None, None, None))
            for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
        view = data.run(single, self.root, {"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertFalse(view["CanRegister"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
        with self.assertRaises(data.AccountError):
            data.run(single, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"})
        with connect(single) as db:
            self.assertEqual([r[0] for r in db.execute("SELECT name FROM accounts ORDER BY name")], ["Alpha", "Beta"])

    def test_relational_delete_accounts_rowcount_guard_rolls_back(self):
        # Exercise change_relational directly when the DELETE FROM accounts affects 0 rows.
        with closing(data.open_saves(self.characters, self.auth, write=True)) as db:
            db.row_factory = sqlite3.Row
            db.execute("PRAGMA foreign_keys=ON")
            db.execute("BEGIN IMMEDIATE")
            try:
                accounts, writable = data.snapshot(db)
                self.assertTrue(writable)
                alpha = next(a for a in accounts if a["id"] == self.account)
                db.execute('DELETE FROM "auth"."accounts" WHERE id=?', (self.account,))
                with self.assertRaisesRegex(data.AccountError, "no longer exists"):
                    data.change_relational(db, alpha, "Delete", {"Name": "Alpha"}, "Alpha", "2026-06-01T00:00:00Z", None, None)
            finally:
                if db.in_transaction:
                    db.execute("ROLLBACK")
        with connect(self.auth) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM accounts").fetchone()[0], 2)
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM account_characters").fetchone()[0], 1)

    def test_relational_non_text_account_id_character_fields_and_stash_owner_rejected(self):
        # BLOB accounts.id in relational layout (recreate non-STRICT so SQLite stores the BLOB).
        with tempfile.TemporaryDirectory(prefix="waypoint-rel-blob-acct-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            c_copy.write_bytes(self.characters.read_bytes())
            a_copy.write_bytes(self.auth.read_bytes())
            with connect(a_copy) as db:
                rows = db.execute("SELECT * FROM accounts").fetchall()
                db.executescript("DROP TABLE accounts; CREATE TABLE accounts(id, name, account);")
                db.executemany("INSERT INTO accounts VALUES(?,?,?)", rows)
                db.execute("UPDATE accounts SET id = X'010203' WHERE id = ?", (self.account,))
            with self.assertRaisesRegex(data.AccountError, "not text"):
                data.run(c_copy, self.root, {"Action": "List"}, a_copy)

        non_strict_ac = """
            DROP TABLE account_characters;
            CREATE TABLE account_characters(id, account_id, name, class, level, league, area_id, created_utc, last_played_utc, last_town, portrait, portrait_frame, hardcore_death_league, hardcore_death_utc, hardcore_death_permanent);
        """
        for col, value in (
            ("name", "NULL"),
            ("name", "X'010203'"),
            ("id", "X'010203'"),
            ("account_id", "X'010203'"),
            ("league", "X'010203'"),
            ("created_utc", "X'010203'"),
            ("last_played_utc", "X'010203'"),
            ("area_id", "NULL"),
            ("area_id", "X'010203'"),
        ):
            with self.subTest(col=col, value=value):
                with tempfile.TemporaryDirectory(prefix="waypoint-rel-ac-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    c_copy.write_bytes(self.characters.read_bytes())
                    a_copy.write_bytes(self.auth.read_bytes())
                    with connect(c_copy) as db:
                        rows = db.execute("SELECT * FROM account_characters").fetchall()
                        db.executescript(non_strict_ac)
                        db.executemany("INSERT INTO account_characters VALUES(" + ",".join("?" for _ in rows[0]) + ")", rows)
                        db.execute(f"UPDATE account_characters SET {col} = {value}")
                    with self.assertRaisesRegex(data.AccountError, "not text"):
                        data.run(c_copy, self.root, {"Action": "List"}, a_copy)

        # BLOB stash_saves.account in relational layout (recreate non-STRICT so SQLite stores the BLOB).
        with tempfile.TemporaryDirectory(prefix="waypoint-rel-stash-owner-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            c_copy.write_bytes(self.characters.read_bytes())
            a_copy.write_bytes(self.auth.read_bytes())
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                rows = db.execute("SELECT * FROM stash_saves").fetchall()
                db.executescript("DROP TABLE stash_saves; CREATE TABLE stash_saves(id, account, last_tab, next_item_id, gold);")
                db.executemany("INSERT INTO stash_saves VALUES(?,?,?,?,?)", rows)
                db.execute("UPDATE stash_saves SET account = X'010203' WHERE account = 'Alpha'")
            with self.assertRaisesRegex(data.AccountError, "not text"):
                data.run(c_copy, self.root, {"Action": "List"}, a_copy)

    def test_relational_non_integer_character_saves_and_stash_saves_id_rejected(self):
        for table, remake_sql, bad_val in (
            ("character_saves",
             "CREATE TABLE character_saves(id, name, deleted_utc, has_inventories, vitals_character, vitals_session, vitals_retired, future_col);",
             "NULL"),
            ("character_saves",
             "CREATE TABLE character_saves(id, name, deleted_utc, has_inventories, vitals_character, vitals_session, vitals_retired, future_col);",
             "'abc'"),
            ("character_saves",
             "CREATE TABLE character_saves(id, name, deleted_utc, has_inventories, vitals_character, vitals_session, vitals_retired, future_col);",
             "X'010203'"),
            ("character_saves",
             "CREATE TABLE character_saves(id, name, deleted_utc, has_inventories, vitals_character, vitals_session, vitals_retired, future_col);",
             "'123'"),
            ("stash_saves",
             "CREATE TABLE stash_saves(id, account, last_tab, next_item_id, gold);",
             "NULL"),
            ("stash_saves",
             "CREATE TABLE stash_saves(id, account, last_tab, next_item_id, gold);",
             "'abc'"),
            ("stash_saves",
             "CREATE TABLE stash_saves(id, account, last_tab, next_item_id, gold);",
             "X'010203'"),
            ("stash_saves",
             "CREATE TABLE stash_saves(id, account, last_tab, next_item_id, gold);",
             "'123'"),
        ):
            with self.subTest(table=table, bad_val=bad_val):
                with tempfile.TemporaryDirectory(prefix="waypoint-rel-bad-id-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    c_copy.write_bytes(self.characters.read_bytes())
                    a_copy.write_bytes(self.auth.read_bytes())
                    with connect(c_copy) as db:
                        db.execute("PRAGMA foreign_keys=OFF")
                        rows = db.execute(f'SELECT * FROM "{table}"').fetchall()
                        db.executescript(f'DROP TABLE "{table}"; {remake_sql}')
                        db.executemany(f'INSERT INTO "{table}" VALUES(' + ",".join("?" for _ in rows[0]) + ")", rows)
                        db.execute(f'UPDATE "{table}" SET id = {bad_val}')
                    with self.assertRaisesRegex(data.AccountError, "not an integer"):
                        data.run(c_copy, self.root, {"Action": "List"}, a_copy)

    def test_relational_multiple_active_character_saves_rejected(self):
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript("DROP TABLE character_saves; CREATE TABLE character_saves(id, name, deleted_utc, has_inventories, vitals_character, vitals_session, vitals_retired, future_col);")
            db.execute("INSERT INTO character_saves VALUES(1, 'Hero', NULL, 1, NULL, NULL, 0, NULL)")
            db.execute("INSERT INTO character_saves VALUES(X'02', 'hero', NULL, 1, NULL, NULL, 0, NULL)")
        with self.assertRaisesRegex(data.AccountError, "Multiple active character saves"):
            self.run_request({"Action": "List"})
        with self.assertRaisesRegex(data.AccountError, "Multiple active character saves"):
            self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": "stale", "Name": "Alpha"})

    def test_relational_nullable_character_text_fields_reject_non_text(self):
        non_strict_ac = """
            DROP TABLE account_characters;
            CREATE TABLE account_characters(id, account_id, name, class, level, league, area_id, created_utc, last_played_utc, last_town, portrait, portrait_frame, hardcore_death_league, hardcore_death_utc, hardcore_death_permanent);
        """
        # NULL values stay accepted for all three nullable columns.
        with connect(self.characters) as db:
            rows = db.execute("SELECT * FROM account_characters").fetchall()
            db.executescript(non_strict_ac)
            db.executemany("INSERT INTO account_characters VALUES(" + ",".join("?" for _ in rows[0]) + ")", rows)
            db.execute("UPDATE account_characters SET last_town = NULL, hardcore_death_league = NULL, hardcore_death_utc = NULL")
        self.assertTrue(self.run_request({"Action": "List"})["Accounts"])

        for col in ("last_town", "hardcore_death_league", "hardcore_death_utc"):
            for bad_sql in ("123", "X'010203'"):
                with self.subTest(col=col, val=bad_sql):
                    with connect(self.characters) as db:
                        db.execute("UPDATE account_characters SET last_town = NULL, hardcore_death_league = NULL, hardcore_death_utc = NULL")
                        db.execute(f"UPDATE account_characters SET {col} = {bad_sql}")
                    with self.assertRaisesRegex(data.AccountError, "not text"):
                        self.run_request({"Action": "List"})

    def test_relational_without_rowid_with_extra_whitespace_marked_unknown(self):
        with connect(self.characters) as db:
            db.execute("CREATE TABLE custom_wr(id INTEGER PRIMARY KEY, save INTEGER NOT NULL REFERENCES character_saves(id)) WITHOUT  ROWID")
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertTrue(view["CanRegister"])

    def test_relational_pk_index_surrogate_pk_marked_read_only(self):
        with connect(self.characters) as db:
            save_id = db.execute("SELECT id FROM character_saves WHERE name='Hero' AND deleted_utc IS NULL").fetchone()[0]
            db.execute(
                "CREATE TABLE custom_pk_desc("
                "id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE DEFAULT 7, "
                "save INTEGER NOT NULL REFERENCES character_saves(id), "
                "payload TEXT DEFAULT 'WITHOUT ROWID')"
            )
            db.execute("INSERT INTO custom_pk_desc(save, payload) VALUES(?, 'keep-me')", (save_id,))
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertTrue(view["CanRegister"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        with self.assertRaisesRegex(data.AccountError, "Account changes are disabled"):
            self.run_request({
                "Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"],
                "Name": "CopyPkDesc", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": True,
                "CharacterNames": {self.char: "CopiedPkDesc"},
            })
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT id, save, payload FROM custom_pk_desc").fetchall(), [(7, save_id, "keep-me")])

    def test_relational_core_pk_index_surrogate_tables_marked_read_only(self):
        for table in ("stash_saves", "character_saves", "items"):
            with self.subTest(table=table):
                with tempfile.TemporaryDirectory(prefix=f"waypoint-core-pk-{table}-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    alpha_id, beta_id, char_id = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                            rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                            db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
                    with connect(c_copy) as db:
                        db.execute("PRAGMA foreign_keys=OFF")
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                        )
                        db.execute(
                            "INSERT INTO account_characters VALUES(?,?,?,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                            (char_id, alpha_id, "Hero"),
                        )
                        db.execute("INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(101,'Hero',NULL,1)")
                        db.execute("INSERT INTO stash_saves(id,account,last_tab,next_item_id,gold) VALUES(101,'Alpha',0,1,10),(7,'Beta',0,1,77)")
                        db.execute("INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(101,101,NULL,1,'placed',NULL,0,100),(102,NULL,101,0,'placed',NULL,0,200)")
                        if table == "stash_saves":
                            db.executescript(
                                "DROP TABLE stash_saves;"
                                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE DEFAULT 7,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0);"
                                "INSERT INTO stash_saves VALUES(101,'Alpha',0,1,10),(7,'Beta',0,1,77);"
                            )
                        elif table == "character_saves":
                            db.executescript(
                                "DROP TABLE character_saves;"
                                "CREATE TABLE character_saves(id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE DEFAULT 7,name TEXT NOT NULL COLLATE NOCASE,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT);"
                                "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;"
                                "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(101,'Hero',NULL,1),(7,'BetaHero',NULL,1);"
                            )
                        else:
                            db.executescript(
                                "DROP TABLE items;"
                                "CREATE TABLE items(id INTEGER PRIMARY KEY DESC ON CONFLICT REPLACE DEFAULT 7,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL)));"
                                "INSERT INTO items VALUES(101,101,NULL,1,'placed',NULL,0,100),(102,NULL,101,0,'placed',NULL,0,200),(7,NULL,7,0,'placed',NULL,0,999);"
                            )
                        self.assertEqual(db.execute("PRAGMA foreign_key_check").fetchall(), [], f"fixture FK violations in {table}")
                    view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertFalse(view["Writable"], table)
                    self.assertTrue(view["CanRegister"], table)
                    alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
                    with self.assertRaisesRegex(data.AccountError, "Account changes are disabled"):
                        data.run(c_copy, self.root, {
                            "Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"],
                            "Name": "CopyCorePk", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": True,
                            "CharacterNames": {char_id: "CopiedCorePk"},
                        }, a_copy)
                    with connect(c_copy) as db:
                        if table == "stash_saves":
                            self.assertEqual(db.execute("SELECT id, account, gold FROM stash_saves WHERE id=7").fetchall(), [(7, "Beta", 77)])
                        elif table == "character_saves":
                            self.assertEqual(db.execute("SELECT id, name FROM character_saves WHERE id=7").fetchall(), [(7, "BetaHero")])
                        else:
                            self.assertEqual(db.execute("SELECT id, type FROM items WHERE id=7").fetchall(), [(7, 999)])

    def test_relational_clone_aborts_on_unique_ignore_and_replace_conflicts(self):
        for policy in ("IGNORE", "REPLACE"):
            with self.subTest(policy=policy):
                with tempfile.TemporaryDirectory(prefix=f"waypoint-clone-conflict-{policy.lower()}-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    alpha_id, beta_id, char_id = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                            rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                            db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
                    with connect(c_copy) as db:
                        db.execute("PRAGMA foreign_keys=OFF")
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "DROP TABLE stash_saves;"
                            + f"CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(gold) ON CONFLICT {policy}) STRICT;"
                            + "INSERT INTO stash_saves VALUES(7,'Beta',0,1,77),(101,'Alpha',0,1,88);"
                            + "INSERT INTO stash_tab_headers VALUES(101,0,'AlphaTab',0);"
                            + "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(102,NULL,101,0,'placed',NULL,0,200);"
                        )
                        # Put the same gold on both rows via a trigger/bypass isn't possible with UNIQUE;
                        # test the clone's self-collision by duplicating Alpha (gold=88 collides with Alpha's gold=88!).
                        db.execute(
                            "INSERT INTO account_characters VALUES(?,?,?,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                            (char_id, alpha_id, "Hero"),
                        )
                    view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertTrue(view["Writable"])
                    alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
                    with self.assertRaisesRegex(sqlite3.IntegrityError, "UNIQUE constraint failed"):
                        data.run(c_copy, self.root, {
                            "Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"],
                            "Name": "CopyConflict", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True,
                        }, a_copy)
                    with connect(a_copy) as db:
                        self.assertEqual(db.execute("SELECT count(*) FROM accounts").fetchone()[0], 2)
                    with connect(c_copy) as db:
                        self.assertEqual(db.execute("SELECT id, account, gold FROM stash_saves ORDER BY id").fetchall(), [(7, "Beta", 77), (101, "Alpha", 88)])
                        self.assertEqual(db.execute("SELECT count(*) FROM stash_tab_headers WHERE stash=7").fetchone()[0], 0)
                        self.assertEqual(db.execute("SELECT count(*) FROM items WHERE stash=7").fetchone()[0], 0)

    def test_relational_meta_nocase_accounts_imported_preserves_collation(self):
        with connect(self.characters) as db:
            db.executescript(
                "DROP TABLE meta;"
                "CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE NOCASE, value TEXT NOT NULL) STRICT;"
                "INSERT INTO meta VALUES('ACCOUNTS_IMPORTED','fixture'),('relational_saves','1');"
            )
        view = self.run_request({"Action": "List"})
        # Uniform SaveDatabase.GetMeta collation rule: clean schema is both Writable and CanRegister.
        self.assertTrue(view["Writable"], view["Notice"])
        self.assertTrue(view["CanRegister"])
        # With an unfamiliar main table, Writable is False while CanRegister stays True.
        with connect(self.characters) as db:
            db.execute("CREATE TABLE future_unknown(id INTEGER PRIMARY KEY) STRICT")
        ro = self.run_request({"Action": "List"})
        self.assertFalse(ro["Writable"])
        self.assertTrue(ro["CanRegister"])

    def test_relational_meta_ambiguous_and_non_utf8_and_empty_store(self):
        # Unrelated non-UTF-8 TEXT value in meta.value must never fail browsing or writes.
        with connect(self.characters) as db:
            db.execute("INSERT INTO meta VALUES('other', CAST(X'80' AS TEXT))")
        ok = self.run_request({"Action": "List"})
        self.assertTrue(ok["Writable"], ok["Notice"])
        self.assertTrue(ok["CanRegister"])

        # Ambiguous relational_saves with retained legacy rows rejects writes.
        with connect(self.characters) as db:
            db.executescript(
                "INSERT INTO characters VALUES('LegacyHero','{}');"
                "DROP TABLE meta;"
                "CREATE TABLE meta(key TEXT COLLATE NOCASE, value TEXT, PRIMARY KEY(key COLLATE BINARY)) STRICT;"
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('RELATIONAL_SAVES',NULL),('Relational_Saves','1');"
            )
        ambig_rel = self.run_request({"Action": "List"})
        self.assertFalse(ambig_rel["Writable"])
        self.assertTrue(ambig_rel["CanRegister"])
        with closing(data.open_saves(self.characters, self.auth, write=False)) as db:
            db.row_factory = sqlite3.Row
            _, sinfo = data._inspect_schema(db, check_import=False)
            self.assertTrue(data.can_register_accounts(db, [], False, sinfo))
            self.assertTrue(data.can_register_accounts(db, [], False, None))

        # Ambiguous accounts_imported rejects both writes and registration.
        with connect(self.characters) as db:
            db.executescript(
                "DELETE FROM meta;"
                "INSERT INTO meta VALUES('ACCOUNTS_IMPORTED',NULL),('Accounts_Imported','fixture'),('relational_saves','1');"
            )
        ambig_imp = self.run_request({"Action": "List"})
        self.assertFalse(ambig_imp["Writable"])
        self.assertFalse(ambig_imp["CanRegister"])

        # Empty accounts table + unreadable meta (missing value or unavailable collation) disables CanRegister.
        with connect(self.auth) as db:
            db.execute("DELETE FROM accounts")
        with connect(self.characters) as db:
            db.execute("DELETE FROM account_characters")
        for setup_fn in (
            lambda db: db.executescript("DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY) STRICT; INSERT INTO meta VALUES('accounts_imported');"),
            lambda db: (
                db.create_collation("CUSTOM_MISSING", lambda a, b: (a > b) - (a < b)),
                db.executescript("DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE CUSTOM_MISSING, value TEXT NOT NULL) STRICT, WITHOUT ROWID; INSERT INTO meta VALUES('accounts_imported','fixture');"),
            ),
        ):
            with connect(self.characters) as db:
                setup_fn(db)
            empty_view = self.run_request({"Action": "List"})
            self.assertFalse(empty_view["Writable"])
            self.assertFalse(empty_view["CanRegister"])

    def test_relational_meta_nocase_null_or_missing_value_disables_write_and_register(self):
        for ddl in (
            "DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE NOCASE, value TEXT) STRICT; INSERT INTO meta VALUES('ACCOUNTS_IMPORTED', NULL),('relational_saves','1');",
            "DROP TABLE meta; CREATE TABLE meta(key TEXT PRIMARY KEY) STRICT; INSERT INTO meta VALUES('accounts_imported'),('relational_saves');",
        ):
            with self.subTest(ddl=ddl):
                with connect(self.characters) as db:
                    db.executescript(ddl)
                view = self.run_request({"Action": "List"})
                self.assertFalse(view["Writable"])
                self.assertFalse(view["CanRegister"])
                alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
                with self.assertRaisesRegex(data.AccountError, "Account changes are disabled"):
                    self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})

    def test_relational_meta_unavailable_custom_collation_preserves_read_only_browsing(self):
        cases = (
            "CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE CUSTOM_MISSING, value TEXT NOT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE CUSTOM_MISSING, value TEXT NOT NULL) STRICT, WITHOUT ROWID;",
            "CREATE TABLE meta(key TEXT, value TEXT NOT NULL, PRIMARY KEY(key COLLATE CUSTOM_MISSING)) STRICT, WITHOUT ROWID;",
        )
        for ddl in cases:
            with self.subTest(ddl=ddl):
                with connect(self.characters) as db:
                    db.create_collation("CUSTOM_MISSING", lambda a, b: (a > b) - (a < b))
                    db.executescript(
                        "DROP TABLE meta;"
                        + ddl
                        + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    )
                # Reopen without registering CUSTOM_MISSING: browsing must succeed read-only.
                view = self.run_request({"Action": "List"})
                self.assertFalse(view["Writable"])
                self.assertFalse(view["CanRegister"])
                self.assertEqual(len(view["Accounts"]), 2)

    def test_relational_character_saves_fk_cascade_marks_read_only(self):
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            rows = db.execute("SELECT * FROM character_saves").fetchall()
            db.executescript(
                "DROP TABLE character_saves;"
                "CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE REFERENCES account_characters(name) ON DELETE CASCADE,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT) STRICT;"
                "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;"
            )
            db.executemany("INSERT INTO character_saves VALUES(?,?,?,?,?,?,?,?)", rows)
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        with self.assertRaisesRegex(data.AccountError, "Account changes are disabled"):
            self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"})
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM character_saves WHERE deleted_utc IS NULL").fetchone()[0], 1)

    def test_relational_delete_aborts_on_items_parent_null_replace_conflict(self):
        with tempfile.TemporaryDirectory(prefix="waypoint-del-items-gen-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                    rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                    db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE items;"
                    + "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,parent_key INTEGER GENERATED ALWAYS AS (coalesce(parent,0)) STORED,CHECK((character IS NULL)<>(stash IS NULL)),UNIQUE(parent_key,ord) ON CONFLICT REPLACE) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,0),(2,'Beta',0,1,0);"
                    + "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(10,NULL,1,0,'placed',NULL,0,100),(11,NULL,1,0,'socketed',10,1,101),(20,NULL,2,0,'placed',NULL,1,200);"
                )
            view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(sqlite3.IntegrityError, "UNIQUE constraint failed"):
                data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"}, a_copy)
            with connect(c_copy) as db:
                self.assertEqual(db.execute("SELECT id, stash, type FROM items WHERE id=20").fetchall(), [(20, 2, 200)])
            with connect(a_copy) as db:
                self.assertEqual(db.execute("SELECT count(*) FROM accounts").fetchone()[0], 2)

    def test_duplicate_active_save_ownership_marks_read_only(self):
        with connect(self.auth) as db:
            beta_id = db.execute("SELECT id FROM accounts WHERE name='Beta'").fetchone()[0]
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            rows = db.execute("SELECT * FROM account_characters").fetchall()
            db.executescript(
                "DROP TABLE account_characters;"
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;"
            )
            db.executemany("INSERT INTO account_characters VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)", rows)
            db.execute(
                "INSERT INTO account_characters VALUES(?,?,?,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                (str(uuid.uuid4()), beta_id, "hero"),
            )
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        with self.assertRaisesRegex(data.AccountError, "Account changes are disabled"):
            self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"})
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM character_saves WHERE deleted_utc IS NULL").fetchone()[0], 1)

    def test_destination_rtrim_collision_and_full_namespace_checks(self):
        # (a) COLLATE RTRIM collision on accounts and stash_saves.
        with tempfile.TemporaryDirectory(prefix="waypoint-rtrim-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(
                    UPDATES
                    + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE RTRIM,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;"
                )
                for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta ")):
                    rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                    db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                )
            view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "already in use"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Beta"}, a_copy)

        # (b) Rename adopts guild:gAmMa (Hardcore), Start-Empty Duplicate adopts village-only Gamma,
        # and case-only Rename rejects RTRIM-colliding village & league-stash rows.
        with connect(self.characters) as db:
            db.executescript(
                "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;"
                "INSERT INTO stash_saves(account,last_tab,next_item_id,gold) VALUES('guild:gAmMa (Hardcore)',0,1,777);"
            )
        view = self.run_request({"Action": "List"})
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        with self.assertRaisesRegex(data.AccountError, "retained stash"):
            self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
        with self.assertRaisesRegex(data.AccountError, "retained stash"):
            self.run_request({"Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": False})

        # Independent village-only retained data check (no blocking stash row for Gamma).
        with connect(self.characters) as db:
            db.execute("DELETE FROM stash_saves WHERE account='guild:gAmMa (Hardcore)'")
            db.execute("INSERT INTO village_towns VALUES('Gamma','Standard',555)")
        view = self.run_request({"Action": "List"})
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        with self.assertRaisesRegex(data.AccountError, "retained village"):
            self.run_request({"Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": False})

        # COLLATE RTRIM league-stash DISTINCT collapse, Duplicate, case-only Rename, and case-only village check.
        with tempfile.TemporaryDirectory(prefix="waypoint-rtrim-league-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id = str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                rec = {"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps(rec)))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "CREATE INDEX idx_ss_rtrim ON stash_saves(account COLLATE RTRIM);"
                    + "INSERT INTO stash_saves VALUES(1,'Alpha (Hardcore)',0,1,10),(2,'Gamma (Hardcore) ',0,1,999),(3,'Gamma (Hardcore)',0,1,888);"
                )
            v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            a_rec = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "retained stash"):
                data.run(c_copy, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": a_rec["Revision"], "Name": "Gamma", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True}, a_copy)
            with self.assertRaisesRegex(data.AccountError, "retained stash"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": a_rec["Revision"], "Name": "Gamma"}, a_copy)
            # Case-only Rename with non-matching RTRIM-collated league stash and village rows stays writable
            # on List and rejects Rename with 'retained stash' / 'retained village' (no synthetic competing case).
            with connect(c_copy) as db:
                db.executescript(
                    "DELETE FROM stash_saves WHERE id IN (2,3);"
                    "INSERT INTO stash_saves VALUES(4,'ALPHA (Hardcore) ',0,1,777);"
                )
            v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertTrue(v["Writable"])
            a_rec = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "retained stash"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": a_rec["Revision"], "Name": "ALPHA"}, a_copy)
            with connect(c_copy) as db:
                db.executescript(
                    "DELETE FROM stash_saves;"
                    "DROP TABLE IF EXISTS village_towns;"
                    "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;"
                    "INSERT INTO village_towns VALUES('Alpha','Standard',100),('ALPHA ','Standard',555);"
                )
            v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertTrue(v["Writable"])
            a_rec = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "retained village"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": a_rec["Revision"], "Name": "ALPHA"}, a_copy)

        # (c) Duplicate character-name COLLATE NOCASE preflight under COLLATE BINARY.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            rows = db.execute("SELECT * FROM account_characters").fetchall()
            db.executescript(
                "DROP TABLE account_characters;"
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;"
            )
            db.executemany("INSERT INTO account_characters VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)", rows)
            db.execute("DELETE FROM character_saves")
        view = self.run_request({"Action": "List"})
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        with self.assertRaisesRegex(data.AccountError, "character name is already in use"):
            self.run_request({
                "Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"],
                "Name": "CopyCharCol", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": False,
                "CharacterNames": {self.char: "hero"},
            })

    def test_items_and_meta_outgoing_fks_and_rtrim_save_ownership_guards(self):
        # (a) items outgoing FK ON DELETE CASCADE to account_characters must mark layout read-only.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE items;"
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,owner TEXT REFERENCES account_characters(id) ON DELETE CASCADE,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
            )
        self.assertFalse(self.run_request({"Action": "List"})["Writable"])

        # (b) meta outgoing FK ON DELETE CASCADE to stash_saves:
        # already-imported valid marker keeps CanRegister=True while Writable=False;
        # unimported/empty meta with outgoing FK disables both Writable and CanRegister.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE items;"
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
                "DROP TABLE meta;"
                "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE) STRICT;"
                "INSERT INTO meta VALUES('accounts_imported','fixture',NULL),('relational_saves','1',NULL);"
            )
        mv = self.run_request({"Action": "List"})
        self.assertFalse(mv["Writable"])
        self.assertTrue(mv["CanRegister"])

        # (c) Relational RTRIM save-ownership disagreement ('hero ' vs 'Hero' vs 'Hero ') marks read-only
        # and displays HasProgress strictly from the declared-collation match.
        with tempfile.TemporaryDirectory(prefix="waypoint-rtrim-save-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                    rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                    db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE account_characters;"
                    + "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;"
                    + "DROP TABLE character_saves;"
                    + "CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE RTRIM,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT) STRICT;"
                    + "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;"
                    + "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(1,'Hero ',NULL,1);"
                )
                for aid, cname in ((alpha_id, "hero "), (beta_id, "Hero")):
                    db.execute(
                        "INSERT INTO account_characters VALUES(?,?,?,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                        (str(uuid.uuid4()), aid, cname),
                    )
            rv = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertFalse(rv["Writable"])
            alpha_ch = next(a for a in rv["Accounts"] if a["Id"] == alpha_id)["Characters"][0]
            beta_ch = next(a for a in rv["Accounts"] if a["Id"] == beta_id)["Characters"][0]
            self.assertFalse(alpha_ch["HasProgress"])
            self.assertTrue(beta_ch["HasProgress"])

        # (d) Non-relational duplicate active save ownership ('Hero' vs 'hero') marks read-only.
        with tempfile.TemporaryDirectory(prefix="waypoint-legacy-dup-save-") as tmp:
            db_path = Path(tmp) / "saves.db"
            alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO characters VALUES('Hero','{}');"
                )
                for aid, aname, cname in ((alpha_id, "Alpha", "Hero"), (beta_id, "Beta", "hero")):
                    cid = str(uuid.uuid4())
                    db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps({"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                    db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (cid, aid, cname, "2026-01-01T00:00:00Z", json.dumps({"Id": cid, "AccountId": aid, "Name": cname, "Class": 3, "Level": 10, "League": "Standard", "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-01-02T00:00:00Z"})))
            lv = data.run(db_path, self.root, {"Action": "List"})
            self.assertFalse(lv["Writable"])

    def test_empty_store_meta_casing_view_keyless_ambiguous_and_unprobed(self):
        with connect(self.auth) as db:
            db.execute("DELETE FROM accounts")
        with connect(self.characters) as db:
            db.execute("DELETE FROM account_characters")
        # Invalid empty-store meta shapes must disable CanRegister.
        bad_ddls = (
            "CREATE TABLE META(key TEXT PRIMARY KEY) STRICT;",
            "CREATE VIEW meta AS SELECT 1 AS bad;",
            "CREATE TABLE meta(key TEXT COLLATE NOCASE, value TEXT) STRICT; INSERT INTO meta VALUES('ACCOUNTS_IMPORTED',NULL),('accounts_imported','fixture');",
            "CREATE TABLE meta(key TEXT, value TEXT NOT NULL, PRIMARY KEY(key COLLATE CUSTOM_MISSING)) STRICT, WITHOUT ROWID;",
            "CREATE TABLE meta(key TEXT, value TEXT NOT NULL, PRIMARY KEY(key COLLATE CUSTOM_MISSING)) STRICT;",
            "CREATE TABLE meta(key INTEGER PRIMARY KEY, value TEXT NOT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value INTEGER NOT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT UNIQUE, value INTEGER PRIMARY KEY);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL DEFAULT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL DEFAULT (NULL)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL GENERATED ALWAYS AS (NULL) VIRTUAL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, CHECK(key != 'x' COLLATE CUSTOM_MISSING)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT; CREATE INDEX idx_meta_p ON meta(value) WHERE value = 'a' COLLATE CUSTOM_MISSING;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT; CREATE INDEX idx_meta_e ON meta((key = 'a' COLLATE CUSTOM_MISSING));",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT; CREATE INDEX idx_meta_u ON meta(value COLLATE B\u0131NARY);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, CHECK(key != 'x' COLLATE BINARY\u0131)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, CHECK(key != 'x' COLLATE BINARY\u00a0)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, CHECK(key != 'x' COLLATE BINARY\u00e9)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL DEFAULT (/*c*/ NULL)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL DEFAULT (-- c\nNULL)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL DEFAULT (CAST(NULL AS TEXT))) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL DEFAULT (+NULL)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL DEFAULT (NULLIF('a','a'))) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT NOT NULL DEFAULT (1/0)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT 'not-an-int') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT ('abc')) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER GENERATED ALWAYS AS (key) STORED) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, ref INTEGER REFERENCES missing_parent(id)) STRICT;",
            "CREATE TABLE IF NOT EXISTS fk_bad_parent(a INT); CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, x INT REFERENCES fk_bad_parent(a)) STRICT;",
            "CREATE VIRTUAL TABLE meta USING fts5(key, value);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, x TEXT DEFAULT (no_such_fn())) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT; CREATE TRIGGER tr_meta_block BEFORE INSERT ON meta BEGIN SELECT RAISE(ABORT, 'blocked'); END;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT; CREATE TRIGGER tr_meta_upper BEFORE INSERT ON META BEGIN SELECT RAISE(ABORT, 'blocked'); END;",
            "CREATE TABLE \"META\"(key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT; CREATE TRIGGER tr_meta_lower BEFORE INSERT ON meta BEGIN SELECT RAISE(ABORT, 'blocked'); END;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, CHECK(my_fn(key))) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, CHECK(0)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, CHECK(key <> 'accounts_imported')) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER DEFAULT 'abc') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT DEFAULT (json('{'))) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT 9223372036854775808) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT -0x8000000000000000) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT 0x10000000000000000) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT " + ("9" * 4301) + ") STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL,\ufeffCHECK(0)) STRICT;",
            "CREATE TABLE meta(key TEXT UNIQUE, value INTEGER PRIMARY KEY DESC, extra INTEGER UNIQUE ON CONFLICT REPLACE DEFAULT 0);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, UNIQUE(key COLLATE RTRIM) ON CONFLICT REPLACE);",
            "CREATE TABLE meta(key TEXT, value TEXT, PRIMARY KEY(key COLLATE RTRIM));",
            "CREATE TABLE meta(key TEXT COLLATE BINARY, value TEXT NOT NULL, UNIQUE(key COLLATE RTRIM));",
            "CREATE TABLE meta(key TEXT COLLATE BINARY, value TEXT NOT NULL, UNIQUE(key COLLATE NOCASE));",
            "CREATE TABLE meta(key TEXT, value TEXT, extra TEXT UNIQUE, UNIQUE(key COLLATE RTRIM));",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT UNIQUE ON CONFLICT REPLACE DEFAULT 'x');",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT -9223372036854775809) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT -9223372036854775808.0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT '-9223372036854775808.0') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT '-9223372036854775900.0') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT 9223372036854775807.0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT 0.99999999999999994449) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT -0.0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT '-0.0') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT -1e-400) STRICT;",
        )
        def drop_meta(db):
            for obj_type, obj_name in db.execute("SELECT type, name FROM sqlite_master WHERE lower(name)='meta'").fetchall():
                db.execute(f'DROP {"VIEW" if obj_type == "view" else "TABLE"} "{obj_name}"')
            db.execute("DROP TABLE IF EXISTS fk_bad_parent")
        for ddl in bad_ddls:
            with self.subTest(ddl=ddl):
                with connect(self.characters) as db:
                    if "CUSTOM_MISSING" in ddl:
                        db.create_collation("CUSTOM_MISSING", lambda a, b: (a > b) - (a < b))
                    if "B\u0131NARY" in ddl:
                        db.create_collation("B\u0131NARY", lambda a, b: (a > b) - (a < b))
                    if "BINARY\u0131" in ddl:
                        db.create_collation("BINARY\u0131", lambda a, b: (a > b) - (a < b))
                    if "BINARY\u00a0" in ddl:
                        db.create_collation("BINARY\u00a0", lambda a, b: (a > b) - (a < b))
                    if "BINARY\u00e9" in ddl:
                        db.create_collation("BINARY\u00e9", lambda a, b: (a > b) - (a < b))
                    if "no_such_fn" in ddl:
                        db.create_function("no_such_fn", 0, lambda: "x")
                    if "my_fn" in ddl:
                        db.create_function("my_fn", 1, lambda x: 1)
                    drop_meta(db)
                    db.executescript(ddl)
                view = self.run_request({"Action": "List"})
                self.assertFalse(view["Writable"])
                self.assertFalse(view["CanRegister"])
                # Unprobed SchemaInfo (check_import=False) must still fall through to read_meta_markers!
                with closing(data.open_saves(self.characters, self.auth, write=False)) as db:
                    db.row_factory = sqlite3.Row
                    _, sinfo = data._inspect_schema(db, check_import=False)
                    self.assertFalse(data.can_register_accounts(db, [], False, sinfo))
        # Valid case-variant column names meta(Key, Value) keep CanRegister=True.
        with connect(self.characters) as db:
            drop_meta(db)
            db.executescript("CREATE TABLE meta(Key TEXT PRIMARY KEY, Value TEXT NOT NULL) STRICT; INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
        view = self.run_request({"Action": "List"})
        self.assertTrue(view["CanRegister"])

        # Valid STRICT defaults (including high-bit hex literals and affinity-before-type conversions) keep CanRegister=True.
        good_ddls = (
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT 0x8000000000000000) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT 0xFFFFFFFFFFFFFFFF) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT DEFAULT 0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER DEFAULT '1') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra REAL DEFAULT '3.5') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER UNIQUE DEFAULT NULL) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT UNIQUE) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT -9223372036854775808) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT '-9223372036854775808') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT -0) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT '-0') STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY ON CONFLICT REPLACE, value TEXT NOT NULL);",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL ON CONFLICT REPLACE DEFAULT 'x');",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra TEXT UNIQUE ON CONFLICT REPLACE DEFAULT NULL);",
            "CREATE TABLE meta(key TEXT COLLATE NOCASE, value TEXT NOT NULL, PRIMARY KEY(key COLLATE NOCASE));",
            "CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL, extra INTEGER NOT NULL DEFAULT 1e" + ("0" * 4301) + ") STRICT;",
        )
        for ddl in good_ddls:
            with self.subTest(good_ddl=ddl):
                with connect(self.characters) as db:
                    drop_meta(db)
                    db.executescript(ddl)
                gv = self.run_request({"Action": "List"})
                self.assertTrue(gv["CanRegister"], ddl)

    def test_rename_collision_under_binary_name_and_conflict_policy_rejected(self):
        for policy in ("REPLACE", "IGNORE"):
            with self.subTest(policy=policy):
                with tempfile.TemporaryDirectory(prefix=f"waypoint-rename-col-{policy.lower()}-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
                    with connect(a_copy) as db:
                        db.executescript(
                            UPDATES
                            + f"CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE BINARY,account TEXT NOT NULL,UNIQUE(name COLLATE NOCASE) ON CONFLICT {policy}) STRICT;"
                        )
                        for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                            rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                            db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
                    with connect(c_copy) as db:
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "INSERT INTO stash_saves(account,last_tab,next_item_id,gold) VALUES('Alpha',0,1,10);"
                        )
                    view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
                    with self.assertRaisesRegex(data.AccountError, "already in use"):
                        data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "beta"}, a_copy)
                    with connect(a_copy) as db:
                        self.assertEqual(db.execute("SELECT name FROM accounts ORDER BY name").fetchall(), [("Alpha",), ("Beta",)])
                    with connect(c_copy) as db:
                        self.assertEqual(db.execute("SELECT account, gold FROM stash_saves").fetchall(), [("Alpha", 10)])

    def test_relational_delete_aborts_on_character_saves_conflict_policy(self):
        for policy in ("IGNORE", "REPLACE"):
            with self.subTest(policy=policy):
                with tempfile.TemporaryDirectory(prefix=f"waypoint-del-cs-conflict-{policy.lower()}-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    alpha_id = str(uuid.uuid4())
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        rec = {"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps(rec)))
                    with connect(c_copy) as db:
                        db.execute("PRAGMA foreign_keys=OFF")
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "DROP TABLE character_saves;"
                            + f"CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT,UNIQUE(deleted_utc) ON CONFLICT {policy}) STRICT;"
                            + "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;"
                        )
                        for cname in ("HeroOne", "HeroTwo"):
                            db.execute(
                                "INSERT INTO account_characters VALUES(?,?,?,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                                (str(uuid.uuid4()), alpha_id, cname),
                            )
                            db.execute("INSERT INTO character_saves(name,deleted_utc,has_inventories) VALUES(?,NULL,1)", (cname,))
                    real_dt = data.dt.datetime
                    class FrozenDatetime(real_dt):
                        @classmethod
                        def now(cls, tz=None):
                            return real_dt(2026, 6, 1, 12, 0, 0, tzinfo=tz or data.dt.timezone.utc)
                    view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
                    from unittest import mock
                    with mock.patch.object(data.dt, "datetime", FrozenDatetime):
                        with self.assertRaisesRegex(sqlite3.IntegrityError, "UNIQUE constraint failed"):
                            data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"}, a_copy)
                    with connect(a_copy) as db:
                        self.assertEqual(db.execute("SELECT count(*) FROM accounts").fetchone()[0], 1)
                    with connect(c_copy) as db:
                        self.assertEqual(db.execute("SELECT count(*) FROM character_saves WHERE deleted_utc IS NULL").fetchone()[0], 2)
                        self.assertEqual(db.execute("SELECT count(*) FROM account_characters").fetchone()[0], 2)

    def test_relational_meta_nocase_relational_saves_with_legacy_rows(self):
        with connect(self.characters) as db:
            db.executescript(
                "INSERT INTO characters VALUES('LegacyHero','{}');"
                "DROP TABLE meta;"
                "CREATE TABLE meta(key TEXT PRIMARY KEY COLLATE NOCASE, value TEXT) STRICT;"
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('RELATIONAL_SAVES','1');"
            )
        view = self.run_request({"Action": "List"})
        self.assertTrue(view["Writable"], view["Notice"])
        self.assertTrue(view["CanRegister"])
        with connect(self.characters) as db:
            db.execute("UPDATE meta SET value=NULL WHERE key='RELATIONAL_SAVES'")
        view_null = self.run_request({"Action": "List"})
        self.assertFalse(view_null["Writable"])
        self.assertTrue(view_null["CanRegister"])

    def test_relational_auth_incoming_fk_marks_layout_and_can_register_false(self):
        with connect(self.auth) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE updates;"
                "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL REFERENCES accounts(missing_column),state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL) STRICT;"
            )
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertFalse(view["CanRegister"])

    def test_incoming_accounts_fk_cascade_marks_layout_read_only(self):
        single = self.root / "data/single-incoming-fk.db"
        alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
        with connect(single) as db:
            db.executescript(RELATIONAL_CHARACTERS_SCHEMA +
                             "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                             "CREATE TABLE accounts(id TEXT PRIMARY KEY, name TEXT NOT NULL UNIQUE COLLATE NOCASE, account TEXT NOT NULL) STRICT;"
                             "DROP TABLE account_characters;"
                             "CREATE TABLE account_characters(id TEXT PRIMARY KEY, account_id TEXT NOT NULL, name TEXT NOT NULL UNIQUE COLLATE NOCASE REFERENCES accounts(name) ON DELETE CASCADE, class INTEGER NOT NULL, level INTEGER NOT NULL, league TEXT NOT NULL, area_id TEXT NOT NULL, created_utc TEXT NOT NULL, last_played_utc TEXT NOT NULL, last_town TEXT, portrait INTEGER NOT NULL DEFAULT 0, portrait_frame INTEGER NOT NULL DEFAULT 0, hardcore_death_league TEXT, hardcore_death_utc TEXT, hardcore_death_permanent INTEGER) STRICT;")
            for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
            # Beta owns a character named "Alpha" referencing Alpha's account name with ON DELETE CASCADE.
            db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)",
                       (str(uuid.uuid4()), beta_id, "Alpha", 3, 10, "Standard", "1_1_1",
                        "2026-01-01T00:00:00Z", "2026-01-02T00:00:00Z", "1_1_town", 0, 0, None, None, None))
        view = data.run(single, self.root, {"Action": "List"})
        self.assertFalse(view["Writable"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
        with self.assertRaises(data.AccountError):
            data.run(single, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"})
        with connect(single) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM account_characters WHERE name='Alpha'").fetchone()[0], 1)

    def test_metadata_queries_are_not_duplicated_across_list_and_clone(self):
        import collections

        def count_meta(fn, db, record_all=False):
            counts = collections.Counter()
            all_queries = []
            def cb(sql):
                norm = " ".join(sql.split())
                if record_all:
                    all_queries.append(norm)
                if any(k in norm for k in ("sqlite_master", "table_info", "foreign_key_list", "table_list", "table_xinfo", "index_list", "index_info", "index_xinfo", "accounts_imported")):
                    counts[norm] += 1
            db.set_trace_callback(cb)
            try:
                res = fn()
            finally:
                db.set_trace_callback(None)
            return res, counts, all_queries

        # (a) Read-only split relational List with updates_verified + surrogate-PK table + unfamiliar main table.
        with connect(self.auth) as db:
            db.executescript(UPDATES_VERIFIED)
        with connect(self.characters) as db:
            db.executescript(
                UPDATES_VERIFIED
                + "CREATE TABLE village_reward_items(id INTEGER PRIMARY KEY AUTOINCREMENT,account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,item_json TEXT NOT NULL) STRICT;"
                + "CREATE TABLE future_unknown(id INTEGER PRIMARY KEY) STRICT;"
            )
        with closing(data.open_saves(self.characters, self.auth, write=False)) as db:
            db.row_factory = sqlite3.Row
            db.execute("BEGIN")
            (accounts, writable, schema_info), counts, _ = count_meta(lambda: data._snapshot(db), db)
            self.assertFalse(writable)
            can_reg, _, can_reg_queries = count_meta(
                lambda: data.can_register_accounts(db, accounts, writable, schema_info), db, record_all=True
            )
            self.assertTrue(can_reg)
            db.execute("ROLLBACK")
        self.assertTrue(counts, "expected metadata queries to be traced")
        self.assertEqual(can_reg_queries, [], f"expected 0 SQL queries in can_register_accounts: {can_reg_queries}")
        idx_queries = {k: v for k, v in counts.items() if "index_list" in k}
        self.assertTrue(idx_queries, "expected index_list queries to run")
        xinfo_queries = {k: v for k, v in counts.items() if "table_xinfo" in k}
        self.assertEqual(sum(v for k, v in xinfo_queries.items() if '"meta"' in k or "(meta)" in k), 1,
                         f"expected exactly 1 table_xinfo query for meta: {xinfo_queries}")
        for core_t in ("character_saves", "stash_saves", "items", "village_reward_items"):
            self.assertEqual(
                sum(v for k, v in idx_queries.items() if f'"{core_t}"' in k or f"({core_t})" in k),
                1,
                f"expected exactly 1 index_list query for {core_t}: {idx_queries}",
            )
        dups = {k: v for k, v in counts.items() if v > 1}
        self.assertEqual(dups, {}, f"duplicate metadata queries on read-only List: {dups}")

        # Case-variant Meta table entering dynamic-child discovery must not repeat index_info or index_xinfo.
        with connect(self.characters) as db:
            db.execute("DROP TABLE meta")
            db.execute("CREATE TABLE Meta(id INTEGER PRIMARY KEY, key TEXT UNIQUE, value TEXT, save INTEGER REFERENCES character_saves(id)) STRICT")
            db.execute("INSERT INTO Meta(key,value,save) VALUES('accounts_imported','fixture',NULL),('relational_saves','1',NULL)")
        with closing(data.open_saves(self.characters, self.auth, write=False)) as db:
            db.row_factory = sqlite3.Row
            db.execute("BEGIN")
            (_, _, _), meta_counts, _ = count_meta(lambda: data._snapshot(db), db)
            db.execute("ROLLBACK")
        meta_dups = {k: v for k, v in meta_counts.items() if v > 1}
        self.assertEqual(meta_dups, {}, f"duplicate metadata queries with case-variant Meta: {meta_dups}")
        with connect(self.characters) as db:
            db.executescript("DROP TABLE Meta; CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT; INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")

        # (b) Multi-item clone reuses schema_info + col_cache (table_info called 0 extra times in change_relational).
        with connect(self.characters) as db:
            db.execute("DROP TABLE future_unknown")
            save_id = db.execute("SELECT id FROM character_saves WHERE name='Hero' AND deleted_utc IS NULL").fetchone()[0]
            for ord_idx in range(1, 6):
                item_id = db.execute("INSERT INTO items(character,stash,inventory,role,parent,ord,type) VALUES(?,NULL,1,'placed',NULL,?,100)",
                                     (save_id, ord_idx)).lastrowid
                db.execute("INSERT INTO item_mods VALUES(?,0,'ModX',0,'[1]')", (item_id,))
        with closing(data.open_saves(self.characters, self.auth, write=True)) as db:
            db.row_factory = sqlite3.Row
            db.execute("PRAGMA foreign_keys=ON")
            db.execute("BEGIN IMMEDIATE")
            try:
                accounts, writable, schema_info = data._snapshot(db)
                self.assertTrue(writable)
                req = {"Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": accounts[0]["revision"],
                       "Name": "ClonedMulti", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": True,
                       "CharacterNames": {self.char: "ClonedHero"}}
                _, change_counts, _ = count_meta(lambda: data.change(db, accounts, req, self.root, schema_info), db)
                self.assertEqual(change_counts, {}, f"unexpected metadata queries during change/clone: {change_counts}")
            finally:
                if db.in_transaction:
                    db.execute("ROLLBACK")

    def test_relational_meta_null_or_blob_keys_do_not_crash(self):
        # Recreate meta non-STRICT so NULL/BLOB keys can exist in a real SQLite table.
        with connect(self.characters) as db:
            db.executescript("DROP TABLE meta; CREATE TABLE meta(key, value); INSERT INTO meta VALUES(NULL, 'x'), (X'6163636F756E74735F696D706F72746564', 'y');")
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertFalse(view["CanRegister"])
        self.assertEqual(len(view["Accounts"]), 2)

    def test_relational_optional_tables_missing_queried_columns_raise_account_error(self):
        cases = (
            ("character_ascendancies", "CREATE TABLE character_ascendancies(save INTEGER PRIMARY KEY, other TEXT) STRICT"),
            ("items", "CREATE TABLE items(id INTEGER PRIMARY KEY, other TEXT) STRICT"),
            ("stash_saves", "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY, other TEXT) STRICT"),
            ("stash_tab_headers", "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL, other TEXT) STRICT"),
        )
        for table, bad_ddl in cases:
            with self.subTest(table=table):
                with tempfile.TemporaryDirectory(prefix="waypoint-rel-cols-") as tmp:
                    c_copy = Path(tmp) / "characters.db"
                    a_copy = Path(tmp) / "auth.db"
                    c_copy.write_bytes(self.characters.read_bytes())
                    a_copy.write_bytes(self.auth.read_bytes())
                    with connect(c_copy) as db:
                        db.executescript(f'DROP TABLE "{table}"; {bad_ddl};')
                    with self.assertRaisesRegex(data.AccountError, "layout is not supported"):
                        data.run(c_copy, self.root, {"Action": "List"}, a_copy)

    def test_relational_village_tables_list_duplicate_rename_delete_and_collisions(self):
        village_ddl = '''
            CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;
            CREATE TABLE village_resources(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,resource_id INTEGER NOT NULL,amount INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league,resource_id)) STRICT;
            CREATE TABLE village_farm_plots(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,plot_index INTEGER NOT NULL,crop_resource_id INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league,plot_index)) STRICT;
            CREATE TABLE village_workers(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,worker_id INTEGER NOT NULL,name TEXT NOT NULL,PRIMARY KEY(account,league,worker_id)) STRICT;
            CREATE TABLE village_recruits(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,slot_index INTEGER NOT NULL,name TEXT NOT NULL,PRIMARY KEY(account,league,slot_index)) STRICT;
            CREATE TABLE village_ships(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,ship_index INTEGER NOT NULL,state INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league,ship_index)) STRICT;
            CREATE TABLE village_port_quotas(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,port_id INTEGER NOT NULL,quota_index INTEGER NOT NULL,PRIMARY KEY(account,league,port_id,quota_index)) STRICT;
            CREATE TABLE village_map_devices(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,device_index INTEGER NOT NULL,state INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league,device_index)) STRICT;
            CREATE TABLE village_reward_items(id INTEGER PRIMARY KEY AUTOINCREMENT,account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,item_json TEXT NOT NULL) STRICT;
            CREATE INDEX village_reward_items_lookup ON village_reward_items(account,league);
            CREATE TABLE village_disenchant_queue(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,slot_index INTEGER NOT NULL,item_id INTEGER NOT NULL,PRIMARY KEY(account,league,slot_index)) STRICT;
        '''
        with connect(self.characters) as db:
            db.executescript(village_ddl)
            db.execute("INSERT INTO village_towns VALUES('Alpha','Standard',500),('Alpha','Allflame',900),('Beta','Standard',100)")
            db.execute("INSERT INTO village_resources VALUES('Alpha','Standard',1,42)")
            db.execute("INSERT INTO village_workers VALUES('Alpha','Standard',1,'Tujen')")
            db.execute("INSERT INTO village_reward_items(account,league,item_json) VALUES('Alpha','Standard','{\"Type\":1}'),('Beta','Standard','{\"Type\":2}')")
            db.execute("INSERT INTO village_disenchant_queue VALUES('Alpha','Standard',0,12)")

        view = self.run_request({"Action": "List"})
        self.assertTrue(view["Writable"], view["Notice"])
        self.assertTrue(view["CanRegister"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)

        # Village changes invalidate the account revision token.
        with connect(self.characters) as db:
            db.execute("UPDATE village_towns SET treasury_gold=501 WHERE account='Alpha' AND league='Standard'")
        with self.assertRaisesRegex(data.AccountError, "changed after"):
            self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})

        alpha = next(a for a in self.run_request({"Action": "List"})["Accounts"] if a["Id"] == self.account)
        # Full duplicate clones all village tables including AUTOINCREMENT reward items.
        dup_view = self.run_request({
            "Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"],
            "Name": "Copy", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": True,
            "CharacterNames": {self.char: "CopiedHero"},
        })
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT treasury_gold FROM village_towns WHERE account='Copy' AND league='Standard'").fetchone()[0], 501)
            self.assertEqual(db.execute("SELECT treasury_gold FROM village_towns WHERE account='Copy' AND league='Allflame'").fetchone()[0], 900)
            self.assertEqual(db.execute("SELECT amount FROM village_resources WHERE account='Copy'").fetchone()[0], 42)
            self.assertEqual(db.execute("SELECT name FROM village_workers WHERE account='Copy'").fetchone()[0], "Tujen")
            self.assertEqual(db.execute("SELECT count(*) FROM village_reward_items WHERE account='Copy'").fetchone()[0], 1)
            self.assertEqual(db.execute("SELECT item_id FROM village_disenchant_queue WHERE account='Copy'").fetchone()[0], 12)

        # Start-empty duplicate does not copy village data.
        alpha = next(a for a in dup_view["Accounts"] if a["Id"] == self.account)
        empty_view = self.run_request({
            "Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"],
            "Name": "EmptyCopy", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": False,
        })
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM village_towns WHERE account='EmptyCopy'").fetchone()[0], 0)

        # Orphaned village data at destination blocks Rename and Duplicate.
        with connect(self.characters) as db:
            db.execute("INSERT INTO village_towns VALUES('Occupied','Standard',1)")
        alpha = next(a for a in empty_view["Accounts"] if a["Id"] == self.account)
        with self.assertRaisesRegex(data.AccountError, "retained village"):
            self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Occupied"})

        # Case-only rename updates village account casing in place.
        cased_view = self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "aLPHA"})
        with connect(self.characters) as db:
            self.assertEqual({r[0] for r in db.execute("SELECT account FROM village_towns WHERE account='alpha' COLLATE NOCASE")}, {"aLPHA"})

        # Rename moves village rows to the new account name; Beta and Copy stay untouched.
        alpha = next(a for a in cased_view["Accounts"] if a["Id"] == self.account)
        renamed_view = self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM village_towns WHERE account='Gamma'").fetchone()[0], 2)
            self.assertEqual(db.execute("SELECT count(*) FROM village_towns WHERE account='aLPHA'").fetchone()[0], 0)
            self.assertEqual(db.execute("SELECT count(*) FROM village_reward_items WHERE account='Gamma'").fetchone()[0], 1)

        # Delete removes all village rows for the deleted account only.
        gamma = next(a for a in renamed_view["Accounts"] if a["Id"] == self.account)
        self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": gamma["Revision"], "Name": "Gamma"})
        with connect(self.characters) as db:
            for table in ("village_towns", "village_resources", "village_workers", "village_reward_items", "village_disenchant_queue"):
                self.assertEqual(db.execute('SELECT count(*) FROM "' + table + '" WHERE account=\'Gamma\' COLLATE NOCASE').fetchone()[0], 0, table)
            self.assertEqual(db.execute("SELECT count(*) FROM village_towns WHERE account IN ('Copy','Beta')").fetchone()[0], 3)

    def test_relational_dynamic_fk_child_tables_and_fail_closed_guards(self):
        with connect(self.characters) as db:
            db.executescript('''
                CREATE TABLE character_delve(save INTEGER PRIMARY KEY REFERENCES character_saves(id),depth INTEGER NOT NULL) STRICT;
                CREATE TABLE stash_affinities(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,affinity TEXT NOT NULL,PRIMARY KEY(stash,tab)) STRICT;
                CREATE TABLE item_crucible_nodes(id INTEGER PRIMARY KEY AUTOINCREMENT,item INTEGER NOT NULL REFERENCES items(id),node INTEGER NOT NULL) STRICT;
            ''')
            save_id = db.execute("SELECT id FROM character_saves WHERE name='Hero' AND deleted_utc IS NULL").fetchone()[0]
            stash_id = db.execute("SELECT id FROM stash_saves WHERE account='Alpha'").fetchone()[0]
            char_item_id = db.execute("SELECT id FROM items WHERE character=? ORDER BY id LIMIT 1", (save_id,)).fetchone()[0]
            stash_item_id = db.execute("SELECT id FROM items WHERE stash=? ORDER BY id LIMIT 1", (stash_id,)).fetchone()[0]
            db.execute("INSERT INTO character_delve VALUES(?,250)", (save_id,))
            db.execute("INSERT INTO stash_affinities VALUES(?,0,'currency')", (stash_id,))
            db.execute("INSERT INTO item_crucible_nodes(item,node) VALUES(?,11),(?,22)", (char_item_id, stash_item_id))

        view = self.run_request({"Action": "List"})
        self.assertTrue(view["Writable"], view["Notice"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        dup_view = self.run_request({
            "Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"],
            "Name": "Copy", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": True,
            "CharacterNames": {self.char: "CopiedHero"},
        })
        with connect(self.characters) as db:
            copy_save = db.execute("SELECT id FROM character_saves WHERE name='CopiedHero' AND deleted_utc IS NULL").fetchone()[0]
            copy_stash = db.execute("SELECT id FROM stash_saves WHERE account='Copy'").fetchone()[0]
            self.assertEqual(db.execute("SELECT depth FROM character_delve WHERE save=?", (copy_save,)).fetchone()[0], 250)
            self.assertEqual(db.execute("SELECT affinity FROM stash_affinities WHERE stash=?", (copy_stash,)).fetchone()[0], "currency")
            self.assertEqual(db.execute("SELECT count(*) FROM item_crucible_nodes WHERE item IN (SELECT id FROM items WHERE character=?)", (copy_save,)).fetchone()[0], 1)
            self.assertEqual(db.execute("SELECT count(*) FROM item_crucible_nodes WHERE item IN (SELECT id FROM items WHERE stash=?)", (copy_stash,)).fetchone()[0], 1)

        # Delete removes dynamic stash/item child rows cleanly without violating FKs.
        alpha = next(a for a in dup_view["Accounts"] if a["Id"] == self.account)
        self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"})
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM stash_affinities WHERE stash=?", (stash_id,)).fetchone()[0], 0)
            self.assertEqual(db.execute("SELECT count(*) FROM item_crucible_nodes WHERE item=?", (stash_item_id,)).fetchone()[0], 0)
            self.assertEqual(db.execute("SELECT depth FROM character_delve WHERE save=?", (save_id,)).fetchone()[0], 250)

        # Unsafe FK shapes fail closed (grandchild FK, multi-FK, global UNIQUE index omitting FK column).
        for bad_ddl in (
            "CREATE TABLE grandchild(node_id INTEGER PRIMARY KEY REFERENCES item_crucible_nodes(id)) STRICT",
            "CREATE TABLE multi_fk(save INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),PRIMARY KEY(save,stash)) STRICT",
            "CREATE TABLE unique_clash(save INTEGER PRIMARY KEY REFERENCES character_saves(id),token TEXT NOT NULL UNIQUE) STRICT",
        ):
            with self.subTest(ddl=bad_ddl):
                with connect(self.characters) as db:
                    db.execute(bad_ddl)
                ro = self.run_request({"Action": "List"})
                self.assertFalse(ro["Writable"])
                self.assertTrue(ro["CanRegister"])
                name = bad_ddl.split()[2].split("(")[0]
                with connect(self.characters) as db:
                    db.execute('DROP TABLE "' + name + '"')

    def test_release_install_allows_password_change_without_source_file(self):
        (self.root / "src/GameServer.Core/Accounts/AccountService.cs").unlink()
        (self.root / "LocalExile.exe").write_text("", encoding="utf-8")
        (self.root / "release.json").write_text('{"version":"0.7.3-beta"}', encoding="utf-8")
        alpha = next(a for a in self.run_request({"Action": "List"})["Accounts"] if a["Id"] == self.account)
        self.run_request({"Action": "Password", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Password": "release-password"})
        with connect(self.auth) as db:
            account = json.loads(db.execute("SELECT account FROM accounts WHERE id=?", (self.account,)).fetchone()[0])
        self.assertIn("ClientDigestHash", account)
        self.assertFalse(account["ScionUnlocked"])

    def test_legacy_without_rowid_shadowed_rowid_and_keyless_duplicates(self):
        # (a) WITHOUT ROWID characters table remains browsable.
        with tempfile.TemporaryDirectory(prefix="waypoint-legacy-wor-") as tmp:
            db_path = Path(tmp) / "saves.db"
            aid, cid = str(uuid.uuid4()), str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT, WITHOUT ROWID;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO characters VALUES('Hero','{}');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, "Alpha", json.dumps({"Id": aid, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (cid, aid, "Hero", "2026-01-01T00:00:00Z", json.dumps({"Id": cid, "AccountId": aid, "Name": "Hero", "Class": 3, "Level": 10, "League": "Standard", "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-01-02T00:00:00Z"})))
            view = data.run(db_path, self.root, {"Action": "List"})
            self.assertTrue(view["Accounts"][0]["Characters"][0]["HasProgress"])

        # (b) Generated rowid column shadowing rowid with RTRIM duplicate names marks read-only.
        with tempfile.TemporaryDirectory(prefix="waypoint-legacy-gen-rowid-") as tmp:
            db_path = Path(tmp) / "saves.db"
            aid, cid = str(uuid.uuid4()), str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT COLLATE RTRIM,save TEXT NOT NULL,rowid INTEGER GENERATED ALWAYS AS (0) VIRTUAL,PRIMARY KEY(name COLLATE BINARY)) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO characters(name,save) VALUES('Hero','{}'),('Hero ','{}');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, "Alpha", json.dumps({"Id": aid, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (cid, aid, "Hero", "2026-01-01T00:00:00Z", json.dumps({"Id": cid, "AccountId": aid, "Name": "Hero", "Class": 3, "Level": 10, "League": "Standard", "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-01-02T00:00:00Z"})))
            view = data.run(db_path, self.root, {"Action": "List"})
            self.assertFalse(view["Writable"])

        # (c) Browse-only characters table with non-integer rowid TEXT column lists cleanly (read-only).
        with tempfile.TemporaryDirectory(prefix="waypoint-legacy-text-rowid-") as tmp:
            db_path = Path(tmp) / "saves.db"
            aid, cid = str(uuid.uuid4()), str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL,rowid TEXT NOT NULL DEFAULT 'not-an-int') STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO characters VALUES('Hero','{}','not-an-int');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, "Alpha", json.dumps({"Id": aid, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (cid, aid, "Hero", "2026-01-01T00:00:00Z", json.dumps({"Id": cid, "AccountId": aid, "Name": "Hero", "Class": 3, "Level": 10, "League": "Standard", "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-01-02T00:00:00Z"})))
            view = data.run(db_path, self.root, {"Action": "List"})
            self.assertFalse(view["Writable"])
            self.assertTrue(view["Accounts"][0]["Characters"][0]["HasProgress"])

        # (d) Keyless characters table with identical duplicate name rows marks read-only.
        with tempfile.TemporaryDirectory(prefix="waypoint-legacy-keyless-dup-") as tmp:
            db_path = Path(tmp) / "saves.db"
            aid, cid = str(uuid.uuid4()), str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO characters VALUES('Hero','{}'),('Hero','{}');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, "Alpha", json.dumps({"Id": aid, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (cid, aid, "Hero", "2026-01-01T00:00:00Z", json.dumps({"Id": cid, "AccountId": aid, "Name": "Hero", "Class": 3, "Level": 10, "League": "Standard", "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-01-02T00:00:00Z"})))
            view = data.run(db_path, self.root, {"Action": "List"})
            self.assertFalse(view["Writable"])

    def test_relational_fk_actions_and_stash_account_characters_outgoing_fks(self):
        # (a) items.parent ON DELETE CASCADE marks read-only and blocks Delete from cascading into Beta's item.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE items;"
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id) ON DELETE CASCADE,ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
                "INSERT INTO items VALUES(100,NULL,1,0,'placed',NULL,0,100);"
                "INSERT INTO items VALUES(200,1,NULL,1,'socketed',100,0,101);"
            )
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        alpha = next(a for a in view["Accounts"] if a["Id"] == self.account)
        with self.assertRaises(data.AccountError):
            self.run_request({"Action": "Delete", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"})
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM items WHERE id=200").fetchone()[0], 1)

        # (b) Composite FK on items (isolated from endpoint allowlist using (character, character)).
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE items;"
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER,stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,FOREIGN KEY(character,character) REFERENCES character_saves(id,id),CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
            )
        self.assertFalse(self.run_request({"Action": "List"})["Writable"])

        # (b2) items.parent ON UPDATE CASCADE marks read-only.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE items;"
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id) ON UPDATE CASCADE,ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
            )
        self.assertFalse(self.run_request({"Action": "List"})["Writable"])

        # (b3) Known child extra FK (stash_tab_headers.other_stash / item_mods.other_item) ON DELETE CASCADE marks read-only.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE items;"
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
                "DROP TABLE stash_tab_headers;"
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,other_stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE,PRIMARY KEY(stash,tab)) STRICT;"
            )
        self.assertFalse(self.run_request({"Action": "List"})["Writable"])
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE stash_tab_headers;"
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL DEFAULT '',PRIMARY KEY(stash,tab)) STRICT;"
                "DROP TABLE item_mods;"
                "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,other_item INTEGER REFERENCES items(id) ON DELETE CASCADE,PRIMARY KEY(item,ord)) STRICT;"
            )
        self.assertFalse(self.run_request({"Action": "List"})["Writable"])
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE item_mods;"
                "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod_id TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;"
            )

        # (b4) Legacy characters.name REFERENCES stashes(account) ON DELETE CASCADE marks read-only.
        with tempfile.TemporaryDirectory(prefix="waypoint-legacy-char-fk-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE REFERENCES stashes(account) ON DELETE CASCADE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                )
            self.assertFalse(data.run(db_path, self.root, {"Action": "List"})["Writable"])

        # (c) stash_saves outgoing FK ON DELETE CASCADE marks read-only.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE items;"
                "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
                "DROP TABLE stash_saves;"
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,owner TEXT REFERENCES account_characters(id) ON DELETE CASCADE) STRICT;"
            )
        self.assertFalse(self.run_request({"Action": "List"})["Writable"])

        # (d) account_characters outgoing FK ON DELETE CASCADE marks read-only.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            db.executescript(
                "DROP TABLE stash_saves;"
                "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0) STRICT;"
                "DROP TABLE account_characters;"
                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER,stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE) STRICT;"
            )
        self.assertFalse(self.run_request({"Action": "List"})["Writable"])

    def test_duplicate_shared_ownership_rolls_back(self):
        with tempfile.TemporaryDirectory(prefix="waypoint-dup-rtrim-owner-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
            alpha_char = str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                    rec = {"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                    db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps(rec)))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE account_characters;"
                    + "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,class INTEGER NOT NULL,level INTEGER NOT NULL,league TEXT NOT NULL,area_id TEXT NOT NULL,created_utc TEXT NOT NULL,last_played_utc TEXT NOT NULL,last_town TEXT,portrait INTEGER NOT NULL DEFAULT 0,portrait_frame INTEGER NOT NULL DEFAULT 0,hardcore_death_league TEXT,hardcore_death_utc TEXT,hardcore_death_permanent INTEGER) STRICT;"
                    + "DROP TABLE character_saves;"
                    + "CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name TEXT NOT NULL COLLATE RTRIM,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT) STRICT;"
                    + "CREATE UNIQUE INDEX character_saves_name ON character_saves(name) WHERE deleted_utc IS NULL;"
                    + "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(1,'AlphaHero',NULL,1);"
                )
                db.execute("INSERT INTO account_characters VALUES(?,?,?,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                           (alpha_char, alpha_id, "AlphaHero"))
                # Beta owns 'Hero ' without a save row; copying AlphaHero -> 'Hero' would share ownership under RTRIM.
                db.execute("INSERT INTO account_characters VALUES(?,?,?,3,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-02T00:00:00Z','1_1_town',0,0,NULL,NULL,NULL)",
                           (str(uuid.uuid4()), beta_id, "Hero "))
            view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertTrue(view["Writable"], view["Notice"])
            alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "already in use"):
                data.run(c_copy, self.root, {
                    "Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"],
                    "Name": "Gamma", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": False,
                    "CharacterNames": {alpha_char: "Hero"},
                }, a_copy)
            with connect(a_copy) as db:
                self.assertEqual(db.execute("SELECT count(*) FROM accounts WHERE name='Gamma'").fetchone()[0], 0)
            with connect(c_copy) as db:
                self.assertEqual(db.execute("SELECT count(*) FROM character_saves WHERE name='Hero'").fetchone()[0], 0)

            # Unsaved source character duplicated to 'Hero' when Beta owns unsaved 'Hero ' must ALSO be refused.
            with connect(c_copy) as db:
                db.execute("DELETE FROM character_saves")
            view_unsaved = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            alpha_unsaved = next(a for a in view_unsaved["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "already in use"):
                data.run(c_copy, self.root, {
                    "Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha_unsaved["Revision"],
                    "Name": "Gamma", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": False,
                    "CharacterNames": {alpha_char: "Hero"},
                }, a_copy)

        # Legacy unsaved character duplicated to 'Hero' when Beta owns unsaved 'Hero ' under BINARY + RTRIM.
        with tempfile.TemporaryDirectory(prefix="waypoint-legacy-unsaved-rtrim-") as tmp:
            db_path = Path(tmp) / "saves.db"
            alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
            alpha_char = str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE BINARY,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE RTRIM,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                )
                for aid, aname in ((alpha_id, "Alpha"), (beta_id, "Beta")):
                    db.execute("INSERT INTO accounts VALUES(?,?,?)", (aid, aname, json.dumps({"Id": aid, "Name": aname, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                for cid, aid, cname in ((alpha_char, alpha_id, "AlphaHero"), (str(uuid.uuid4()), beta_id, "Hero ")):
                    db.execute("INSERT INTO account_characters VALUES(?,?,?,?,?)", (cid, aid, cname, "2026-01-01T00:00:00Z", json.dumps({"Id": cid, "AccountId": aid, "Name": cname, "Class": 3, "Level": 10, "League": "Standard", "AreaId": "1_1_1", "CreatedUtc": "2026-01-01T00:00:00Z", "LastPlayedUtc": "2026-01-02T00:00:00Z"})))
            lv = data.run(db_path, self.root, {"Action": "List"})
            alpha_l = next(a for a in lv["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "already in use"):
                data.run(db_path, self.root, {
                    "Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha_l["Revision"],
                    "Name": "Gamma", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": False,
                    "CharacterNames": {alpha_char: "Hero"},
                })

    def test_rewritten_source_stash_key_collisions_rejected(self):
        # (a) Relational stash_saves: Alpha (Hardcore) and ALPHA (Hardcore) both rewrite to Gamma (Hardcore).
        with tempfile.TemporaryDirectory(prefix="waypoint-rel-stash-selfcol-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id = str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                rec = {"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps(rec)))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE BINARY,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Alpha (Hardcore)',0,1,10),(2,'ALPHA (Hardcore)',0,1,20);"
                )
            view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "Multiple source stash"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"}, a_copy)
            with self.assertRaisesRegex(data.AccountError, "Multiple source stash"):
                data.run(c_copy, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True}, a_copy)

        # (b) Legacy stashes & stash_tabs rewritten collision.
        for target_table in ("stashes", "stash_tabs"):
            with self.subTest(table=target_table):
                with tempfile.TemporaryDirectory(prefix="waypoint-leg-stash-selfcol-") as tmp:
                    db_path = Path(tmp) / "saves.db"
                    alpha_id = str(uuid.uuid4())
                    with connect(db_path) as db:
                        db.executescript(
                            "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                            "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                            "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE BINARY,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE BINARY,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                            "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                            "INSERT INTO meta VALUES('accounts_imported','fixture');"
                        )
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                        if target_table == "stashes":
                            db.execute("INSERT INTO stashes VALUES('Alpha (Hardcore)','{}'),('ALPHA (Hardcore)','{}')")
                        else:
                            db.execute("INSERT INTO stash_tabs VALUES('Alpha (Hardcore)',0,'[]'),('ALPHA (Hardcore)',1,'[]')")
                    view = data.run(db_path, self.root, {"Action": "List"})
                    alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
                    with self.assertRaisesRegex(data.AccountError, "Multiple source stash"):
                        data.run(db_path, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
                    with self.assertRaisesRegex(data.AccountError, "Multiple source stash"):
                        data.run(db_path, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True})

        # (c) Legacy BINARY cross-collection header ('Alpha (Hardcore)') + unmatched tab ('ALPHA (Hardcore)') rejected.
        with tempfile.TemporaryDirectory(prefix="waypoint-leg-stash-cross-") as tmp:
            db_path = Path(tmp) / "saves.db"
            alpha_id = str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE BINARY,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE BINARY,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('Alpha (Hardcore)','{}');"
                    "INSERT INTO stash_tabs VALUES('ALPHA (Hardcore)',0,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
            view = data.run(db_path, self.root, {"Action": "List"})
            alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "Multiple source stash"):
                data.run(db_path, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
            with self.assertRaisesRegex(data.AccountError, "Multiple source stash"):
                data.run(db_path, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True})

        # (d) Valid stock NOCASE stash_tabs ('Alpha',0) + ('ALPHA',1) with header ('Alpha') succeeds on Rename & Duplicate.
        with tempfile.TemporaryDirectory(prefix="waypoint-leg-stash-nocase-ok-") as tmp:
            db_path = Path(tmp) / "saves.db"
            alpha_id = str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('Alpha','{}');"
                    "INSERT INTO stash_tabs VALUES('Alpha',0,'[]'),('ALPHA',1,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
            view = data.run(db_path, self.root, {"Action": "List"})
            alpha = next(a for a in view["Accounts"] if a["Id"] == alpha_id)
            dup_v = data.run(db_path, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Beta", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True})
            alpha = next(a for a in dup_v["Accounts"] if a["Id"] == alpha_id)
            data.run(db_path, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
            with connect(db_path) as db:
                self.assertEqual(db.execute("SELECT tab FROM stash_tabs WHERE account='Gamma' ORDER BY tab").fetchall(), [(0,), (1,)])
                self.assertEqual(db.execute("SELECT tab FROM stash_tabs WHERE account='Beta' ORDER BY tab").fetchall(), [(0,), (1,)])

    def test_ambiguous_relational_saves_empty_legacy_and_meta_post_import_registration(self):
        # (a) Ambiguous relational_saves with EMPTY legacy tables: Writable=False, CanRegister=True (probed & unprobed).
        with connect(self.characters) as db:
            db.executescript(
                "DELETE FROM characters;"
                "DELETE FROM deleted_characters;"
                "DELETE FROM stashes;"
                "DELETE FROM stash_tabs;"
                "DROP TABLE meta;"
                "CREATE TABLE meta(key TEXT NOT NULL COLLATE NOCASE,value TEXT,UNIQUE(key COLLATE BINARY)) STRICT;"
                "INSERT INTO meta VALUES('accounts_imported','fixture'),('RELATIONAL_SAVES',NULL),('Relational_Saves','1');"
            )
        view = self.run_request({"Action": "List"})
        self.assertFalse(view["Writable"])
        self.assertTrue(view["CanRegister"])
        with closing(data.open_saves(self.characters, self.auth, write=False)) as db:
            db.row_factory = sqlite3.Row
            _, sinfo = data._inspect_schema(db, check_import=False)
            self.assertTrue(data.can_register_accounts(db, [], False, sinfo))

        # (b) Already-imported extra NOT NULL column on meta keeps CanRegister=True, Writable=False.
        with connect(self.characters) as db:
            db.executescript(
                "DROP TABLE meta;"
                "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,extra TEXT NOT NULL) STRICT;"
                "INSERT INTO meta VALUES('accounts_imported','fixture','ok'),('relational_saves','1','ok');"
            )
        view_extra = self.run_request({"Action": "List"})
        self.assertFalse(view_extra["Writable"])
        self.assertTrue(view_extra["CanRegister"])

        # (c) Populated meta with CHECK/partial/expression/BıNARY/BINARYı custom collation marks Writable=False
        # while preserving CanRegister=True per docs/runtime-contract.md (valid text accounts_imported marker).
        for ddl in (
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key != 'x' COLLATE CUSTOM_MISSING)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(key != 'x' COLLATE BINARY\u0131)) STRICT;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_mp ON meta(value) WHERE value = 'a' COLLATE CUSTOM_MISSING;",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_me ON meta((key = 'a' COLLATE CUSTOM_MISSING));",
            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT; CREATE INDEX idx_mu ON meta(value COLLATE B\u0131NARY);",
        ):
            with self.subTest(ddl=ddl):
                with connect(self.characters) as db:
                    db.create_collation("CUSTOM_MISSING", lambda a, b: (a > b) - (a < b))
                    db.create_collation("B\u0131NARY", lambda a, b: (a > b) - (a < b))
                    db.create_collation("BINARY\u0131", lambda a, b: (a > b) - (a < b))
                    db.execute("DROP TABLE meta")
                    db.executescript(ddl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                cv = self.run_request({"Action": "List"})
                self.assertFalse(cv["Writable"])
                self.assertTrue(cv["CanRegister"])

        # (d) Valid non-ASCII column 'écollate', composite PK (value, key), and INTEGER PRIMARY KEY DESC stay Writable=True, CanRegister=True.
        for ddl, ins in (
            ("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,\u00e9collate TEXT) STRICT;",
             "INSERT INTO meta(key,value) VALUES('accounts_imported','fixture'),('relational_saves','1');"),
            ("CREATE TABLE meta(key TEXT UNIQUE,value INTEGER,PRIMARY KEY(value,key));",
             "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"),
            ("CREATE TABLE meta(key TEXT UNIQUE,value INTEGER PRIMARY KEY DESC);",
             "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"),
        ):
            with self.subTest(ok_ddl=ddl):
                with connect(self.characters) as db:
                    db.execute("DROP TABLE meta")
                    db.executescript(ddl + ins)
                okv = self.run_request({"Action": "List"})
                self.assertTrue(okv["Writable"], okv["Notice"])
                self.assertTrue(okv["CanRegister"])

        # (e) meta trigger and CHECK(my_fn(key)) both report Writable=False, CanRegister=True on List
        # and return clean AccountError on Rename instead of OperationalError.
        for ddl, post_ddl in (
            ("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;",
             "CREATE TRIGGER tr_m AFTER INSERT ON meta BEGIN INSERT INTO ghost_table VALUES(NEW.key); END;"),
            ("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,CHECK(my_fn(key))) STRICT;", ""),
        ):
            with self.subTest(rw_ddl=ddl + post_ddl):
                with connect(self.characters) as db:
                    db.create_function("my_fn", 1, lambda x: 1)
                    db.execute("DROP TABLE meta")
                    db.executescript(ddl + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" + post_ddl)
                rv = self.run_request({"Action": "List"})
                alpha = next(a for a in rv["Accounts"] if a["Id"] == self.account)
                self.assertFalse(rv["Writable"])
                self.assertTrue(rv["CanRegister"])
                with self.assertRaisesRegex(data.AccountError, "disabled"):
                    self.run_request({"Action": "Rename", "AccountId": self.account, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})

    def test_trailing_space_only_stash_namespace_isolation(self):
        # (a) Relational: ONLY 'Gamma (Hardcore) ' exists (no exact 'Gamma (Hardcore)' row).
        # Start-Empty Duplicate and cross-league Rename/Duplicate (source has only 'Alpha', no Hardcore stash).
        with tempfile.TemporaryDirectory(prefix="waypoint-rel-trail-only-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id = str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                rec = {"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps(rec)))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10),(2,'Gamma (Hardcore) ',0,1,999);"
                )
            v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            alpha = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "retained stash"):
                data.run(c_copy, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": False}, a_copy)
            with self.assertRaisesRegex(data.AccountError, "retained stash"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"}, a_copy)

        # (b) Legacy: ONLY 'Gamma (Hardcore) ' exists in stashes / stash_tabs.
        for tbl in ("stashes", "stash_tabs"):
            with self.subTest(table=tbl):
                with tempfile.TemporaryDirectory(prefix="waypoint-leg-trail-only-") as tmp:
                    db_path = Path(tmp) / "saves.db"
                    alpha_id = str(uuid.uuid4())
                    with connect(db_path) as db:
                        db.executescript(
                            "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                            "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                            "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE RTRIM,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE RTRIM,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                            "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                            "INSERT INTO meta VALUES('accounts_imported','fixture');"
                        )
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                        if tbl == "stashes":
                            db.execute("INSERT INTO stashes VALUES('Alpha','{}'),('Gamma (Hardcore) ','{}')")
                        else:
                            db.execute("INSERT INTO stash_tabs VALUES('Alpha',0,'[]'),('Gamma (Hardcore) ',0,'[]')")
                    v = data.run(db_path, self.root, {"Action": "List"})
                    alpha = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
                    with self.assertRaisesRegex(data.AccountError, "retained stash"):
                        data.run(db_path, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": False})
                    with self.assertRaisesRegex(data.AccountError, "retained stash"):
                        data.run(db_path, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})

    def test_round14_affinity_stash_association_tab_validation_friends_fk_and_rollback(self):
        # (a) sql_tokens extracts blob literal payload verbatim (Python/C# parity).
        self.assertEqual(data.sql_tokens("X'0102'"), [("blob", "0102")])
        self.assertEqual(data.sql_tokens("x'deadbeef'"), [("blob", "deadbeef")])

        # (b) character_saves.name INTEGER (non-TEXT affinity) marks relational layout read-only.
        with tempfile.TemporaryDirectory(prefix="waypoint-cs-int-name-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id = str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE character_saves;"
                    + "CREATE TABLE character_saves(id INTEGER PRIMARY KEY,name INTEGER NOT NULL,deleted_utc TEXT,has_inventories INTEGER NOT NULL DEFAULT 1,vitals_character TEXT,vitals_session TEXT,vitals_retired INTEGER,future_col TEXT);"
                )
            self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (c) account_friends outgoing FK ON DELETE CASCADE marks relational layout read-only.
        with tempfile.TemporaryDirectory(prefix="waypoint-af-fk-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id = str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE IF EXISTS account_friends;"
                    + "CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL,related_stash INTEGER REFERENCES stash_saves(id) ON DELETE CASCADE,PRIMARY KEY(owner,friend)) STRICT;"
                )
            self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (d) Legacy RTRIM stash_tabs: header 'Alpha' + tab 'Alpha ' marks read-only so tab isn't orphaned.
        with tempfile.TemporaryDirectory(prefix="waypoint-leg-rtrim-assoc-") as tmp:
            db_path = Path(tmp) / "saves.db"
            alpha_id = str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE RTRIM,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('Alpha','{}');"
                    "INSERT INTO stash_tabs VALUES('Alpha ',0,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
            self.assertFalse(data.run(db_path, self.root, {"Action": "List"})["Writable"])

        # (e) Legacy mixed-collation BINARY header 'Alpha' + NOCASE tab 'ALPHA' succeeds on Rename & Duplicate.
        with tempfile.TemporaryDirectory(prefix="waypoint-leg-mixed-coll-") as tmp:
            db_path = Path(tmp) / "saves.db"
            alpha_id = str(uuid.uuid4())
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE BINARY,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('Alpha','{}');"
                    "INSERT INTO stash_tabs VALUES('ALPHA',0,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
            v = data.run(db_path, self.root, {"Action": "List"})
            alpha = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
            dv = data.run(db_path, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Beta", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True})
            alpha = next(a for a in dv["Accounts"] if a["Id"] == alpha_id)
            data.run(db_path, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
            with connect(db_path) as db:
                self.assertEqual(sorted(r[0] for r in db.execute("SELECT account FROM stash_tabs")), ["Beta", "Gamma"])

        # (f) Legacy malformed stash_tabs.tab values ('bad', NULL, 1.5, BLOB) raise AccountError cleanly.
        for bad_tab_sql in ("'bad'", "NULL", "1.5", "X'01'"):
            with self.subTest(bad_tab=bad_tab_sql):
                with tempfile.TemporaryDirectory(prefix="waypoint-leg-bad-tab-") as tmp:
                    db_path = Path(tmp) / "saves.db"
                    alpha_id = str(uuid.uuid4())
                    with connect(db_path) as db:
                        db.executescript(
                            "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL);"
                            "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL);"
                            "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL);"
                            "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL);"
                            "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER,items TEXT NOT NULL,PRIMARY KEY(account,tab));"
                            "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL);"
                            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL);"
                            "INSERT INTO meta VALUES('accounts_imported','fixture');"
                            f"INSERT INTO stash_tabs VALUES('Alpha',{bad_tab_sql},'[]');"
                        )
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps({"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})))
                    with self.assertRaisesRegex(data.AccountError, "not an integer"):
                        data.run(db_path, self.root, {"Action": "List"})

        # (g) Independent late cross-DB failure rollback: auth.db & characters.db are both modified
        # before clone_items encounters an item parent cycle, and BOTH roll back cleanly.
        with connect(self.characters) as db:
            db.execute("PRAGMA foreign_keys=OFF")
            save_id = db.execute("SELECT id FROM character_saves WHERE name='Hero' AND deleted_utc IS NULL").fetchone()[0]
            db.execute("INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(9001,?,NULL,1,'socketed',9002,0,100)", (save_id,))
            db.execute("INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(9002,?,NULL,1,'socketed',9001,1,100)", (save_id,))
        alpha = next(a for a in self.run_request({"Action": "List"})["Accounts"] if a["Id"] == self.account)
        with self.assertRaisesRegex(data.AccountError, "cycle"):
            self.run_request({
                "Action": "Duplicate", "AccountId": self.account, "ExpectedRevision": alpha["Revision"],
                "Name": "LateFail", "Password": "new-password", "IncludeCharacters": True, "IncludeStash": True,
                "CharacterNames": {self.char: "LateHero"},
            })
        with connect(self.auth) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM accounts WHERE name='LateFail'").fetchone()[0], 0)
        with connect(self.characters) as db:
            self.assertEqual(db.execute("SELECT count(*) FROM account_characters WHERE name='LateHero'").fetchone()[0], 0)
            self.assertEqual(db.execute("SELECT count(*) FROM character_saves WHERE name='LateHero'").fetchone()[0], 0)

    def test_round15_strict_hex_rtrim_fk_and_tab_range(self):
        alpha_id = str(uuid.uuid4())
        acct_json = lambda aid, name: json.dumps({"Id": aid, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})

        # (a) Legacy RTRIM unowned header 'Alpha ' + owned tab 'Alpha' -> Writable=False.
        with tempfile.TemporaryDirectory(prefix="waypoint-r15-leg-h-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE RTRIM,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('Alpha ','{}');"
                    "INSERT INTO stash_tabs VALUES('Alpha',0,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            self.assertFalse(data.run(db_path, self.root, {"Action": "List"})["Writable"])

        # (b) Legacy RTRIM symmetric tab-only check: composite PK satisfies shape (control Writable=True),
        # adding unowned tab 'Alpha ' flips Writable=False.
        with tempfile.TemporaryDirectory(prefix="waypoint-r15-leg-t-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE RTRIM,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account COLLATE BINARY,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stash_tabs VALUES('Alpha',0,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            self.assertTrue(data.run(db_path, self.root, {"Action": "List"})["Writable"])
            with connect(db_path) as db:
                db.execute("INSERT INTO stash_tabs VALUES('Alpha ',1,'[]')")
            self.assertFalse(data.run(db_path, self.root, {"Action": "List"})["Writable"])

        # (c) Relational stash_saves unowned trailing-space key ('Alpha (Standard) ') with account 'Alpha' -> Writable=False.
        with tempfile.TemporaryDirectory(prefix="waypoint-r15-rel-rtrim-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.execute("PRAGMA foreign_keys=OFF")
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Alpha (Standard)',0,1,10),(2,'Alpha (Standard) ',0,1,20);"
                )
            self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (d) Legacy stash_tabs.tab Int32 overflow (2147483648) raises AccountError 'not an integer'.
        with tempfile.TemporaryDirectory(prefix="waypoint-r15-tab-ovf-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stash_tabs VALUES('Alpha',2147483648,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with self.assertRaisesRegex(data.AccountError, "not an integer"):
                data.run(db_path, self.root, {"Action": "List"})

        # (e) Relational outgoing FKs on known non-FK tables + auth.updates -> Writable=False.
        rel_fk_cases = (
            ("account_characters_json", "CREATE TABLE account_characters_json(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL,ref INTEGER REFERENCES character_saves(id)) STRICT;"),
            ("characters", "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL,ref INTEGER REFERENCES character_saves(id)) STRICT;"),
            ("deleted_characters", "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL,ref INTEGER REFERENCES character_saves(id)) STRICT;"),
            ("stashes", "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL,ref INTEGER REFERENCES stash_saves(id)) STRICT;"),
            ("stash_tabs", "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,ref INTEGER REFERENCES stash_saves(id),PRIMARY KEY(account,tab)) STRICT;"),
        )
        for tbl, ddl in rel_fk_cases:
            with self.subTest(rel_fk_table=tbl):
                with tempfile.TemporaryDirectory(prefix="waypoint-r15-rel-fk-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.execute("PRAGMA foreign_keys=OFF")
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + f"DROP TABLE IF EXISTS {tbl};"
                            + ddl
                        )
                    self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # Stock 5-column auth.updates with non-accounts FK disables BOTH Writable and CanRegister
        # in relational AND legacy split modes.
        for mode, chars_ddl in (
            ("relational", RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"),
            ("legacy_split", CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture');"),
        ):
            with self.subTest(auth_updates_fk_mode=mode):
                with tempfile.TemporaryDirectory(prefix="waypoint-r15-auth-upd-fk-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.execute("PRAGMA foreign_keys=OFF")
                        db.executescript(
                            "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                            "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL REFERENCES updates(name),state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL DEFAULT 0) STRICT;"
                        )
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(chars_ddl)
                    rv = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertFalse(rv["Writable"])
                    self.assertFalse(rv["CanRegister"])

        # (f) Legacy split account_friends self-cascading FK and stock 5-column updates FK -> Writable=False.
        for tbl, ddl in (
            ("account_friends", "CREATE TABLE account_friends(owner TEXT NOT NULL,friend TEXT NOT NULL REFERENCES account_friends(owner) ON DELETE CASCADE,PRIMARY KEY(owner,friend)) STRICT;"),
            ("updates", "CREATE TABLE updates(name TEXT PRIMARY KEY,hash TEXT NOT NULL REFERENCES updates(name),state TEXT NOT NULL,applied_utc TEXT NOT NULL,speed_ms INTEGER NOT NULL DEFAULT 0) STRICT;"),
        ):
            with self.subTest(leg_split_fk=tbl):
                with tempfile.TemporaryDirectory(prefix="waypoint-r15-leg-split-fk-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.execute("PRAGMA foreign_keys=OFF")
                        db.executescript(
                            CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture');"
                            + f"DROP TABLE IF EXISTS {tbl};"
                            + ddl
                        )
                    self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (g) Dynamic child table FK action rules & generated FK column guard.
        for name, ddl, expected in (
            ("character_delve", "CREATE TABLE character_delve(save INTEGER PRIMARY KEY REFERENCES character_saves(id) ON DELETE CASCADE,depth INTEGER NOT NULL) STRICT;", True),
            ("character_upd_restrict", "CREATE TABLE character_upd_restrict(save INTEGER PRIMARY KEY REFERENCES character_saves(id) ON UPDATE RESTRICT,depth INTEGER NOT NULL) STRICT;", True),
            ("stash_cascade_bad", "CREATE TABLE stash_cascade_bad(stash INTEGER PRIMARY KEY REFERENCES stash_saves(id) ON DELETE CASCADE,note TEXT NOT NULL) STRICT;", False),
            ("character_gen_fk", "CREATE TABLE character_gen_fk(owner INTEGER PRIMARY KEY,save INTEGER GENERATED ALWAYS AS (owner) STORED REFERENCES character_saves(id)) STRICT;", False),
        ):
            with self.subTest(dyn_child=name):
                with tempfile.TemporaryDirectory(prefix="waypoint-r15-dyn-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + ddl
                        )
                    self.assertEqual(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"], expected, name)

    def test_round16_header_self_collation_rtrim_fk_affinity_trade_and_village(self):
        alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
        acct_json = lambda aid, name: json.dumps({"Id": aid, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})

        # (a) Directly owned legacy stashes -> stashes RTRIM collision (no tabs) -> Writable=False & Delete refused.
        with tempfile.TemporaryDirectory(prefix="waypoint-r16-leg-hh-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT NOT NULL COLLATE RTRIM,save TEXT NOT NULL,PRIMARY KEY(account COLLATE BINARY)) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('Alpha','{}'),('Alpha ','{}');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Alpha ", acct_json(beta_id, "Alpha ")))
            v = data.run(db_path, self.root, {"Action": "List"})
            self.assertFalse(v["Writable"])
            alpha = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "disabled"):
                data.run(db_path, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Alpha"})

        # (b) Directly owned relational stash_saves -> stash_saves RTRIM collision -> Writable=False.
        with tempfile.TemporaryDirectory(prefix="waypoint-r16-rel-hh-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(UPDATES + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;")
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Alpha ", acct_json(beta_id, "Alpha ")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10),(2,'Alpha ',0,1,20);"
                )
            self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (c) Stock COLLATE NOCASE with accounts 'Alpha' & 'Alpha (Standard)' + unowned 'Alpha (Standard) ' does NOT crash List.
        with tempfile.TemporaryDirectory(prefix="waypoint-r16-nocase-ok-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Alpha (Standard)", acct_json(beta_id, "Alpha (Standard)")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "INSERT INTO stash_saves VALUES(1,'Alpha (Standard) ',0,1,10);"
                )
            self.assertTrue(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        with tempfile.TemporaryDirectory(prefix="waypoint-r16-leg-nocase-ok-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('Alpha (Standard) ','{}');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Alpha (Standard)", acct_json(beta_id, "Alpha (Standard)")))
            self.assertTrue(data.run(db_path, self.root, {"Action": "List"})["Writable"])

        # (d) Symmetric trailing-space account 'Beta ' under COLLATE RTRIM catches 'Beta', 'Beta  ', and 'trade:Beta'.
        for alias_key in ("Beta", "Beta  ", "trade:Beta"):
            with self.subTest(beta_alias=alias_key):
                with tempfile.TemporaryDirectory(prefix="waypoint-r16-sym-rtrim-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta ", acct_json(beta_id, "Beta ")))
                    with connect(c_copy) as db:
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "DROP TABLE stash_saves;"
                            + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                        )
                        db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,10)", (alias_key,))
                    self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (e) Dynamic child table TEXT FK referencing character_saves(id) ON DELETE CASCADE -> Writable=False.
        with tempfile.TemporaryDirectory(prefix="waypoint-r16-child-text-fk-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "CREATE TABLE character_delve(save TEXT PRIMARY KEY REFERENCES character_saves(id) ON DELETE CASCADE,depth INTEGER NOT NULL);"
                )
            self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (f) Legacy unmatched header 'Ghost' + matching unmatched tab ('Ghost', 2147483648) -> raises AccountError.
        with tempfile.TemporaryDirectory(prefix="waypoint-r16-ghost-tab-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('Ghost','{}');"
                    "INSERT INTO stash_tabs VALUES('Ghost',2147483648,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with self.assertRaisesRegex(data.AccountError, "not an integer"):
                data.run(db_path, self.root, {"Action": "List"})

        # (g) Merchant stash 'trade:' prefix: relational Duplicate, Rename, collision refusal, and Delete.
        with tempfile.TemporaryDirectory(prefix="waypoint-r16-trade-rel-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50),(2,'trade:Alpha (Hardcore)',0,1,60),(3,'trade:Blocked',0,1,70);"
                )
            v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertTrue(v["Writable"])
            alpha = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
            with self.assertRaisesRegex(data.AccountError, "retained stash"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Blocked"}, a_copy)
            dv = data.run(c_copy, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Copy", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True}, a_copy)
            alpha = next(a for a in dv["Accounts"] if a["Id"] == alpha_id)
            rv = data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"}, a_copy)
            gamma = next(a for a in rv["Accounts"] if a["Id"] == alpha_id)
            with connect(c_copy) as db:
                accts = {r[0] for r in db.execute("SELECT account FROM stash_saves")}
                self.assertEqual(accts, {"trade:Copy", "trade:Copy (Hardcore)", "trade:Gamma", "trade:Gamma (Hardcore)", "trade:Blocked"})
            data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": gamma["Revision"], "Name": "Gamma"}, a_copy)
            with connect(c_copy) as db:
                accts = {r[0] for r in db.execute("SELECT account FROM stash_saves")}
                self.assertEqual(accts, {"trade:Copy", "trade:Copy (Hardcore)", "trade:Blocked"})

        # (h) Merchant stash 'trade:' prefix: legacy Duplicate, Rename, and Delete.
        with tempfile.TemporaryDirectory(prefix="waypoint-r16-trade-leg-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stashes VALUES('trade:Alpha','{}');"
                    "INSERT INTO stash_tabs VALUES('trade:Alpha',0,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            v = data.run(db_path, self.root, {"Action": "List"})
            alpha = next(a for a in v["Accounts"] if a["Id"] == alpha_id)
            dv = data.run(db_path, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Copy", "Password": "new-password", "IncludeCharacters": False, "IncludeStash": True})
            alpha = next(a for a in dv["Accounts"] if a["Id"] == alpha_id)
            rv = data.run(db_path, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha["Revision"], "Name": "Gamma"})
            gamma = next(a for a in rv["Accounts"] if a["Id"] == alpha_id)
            with connect(db_path) as db:
                self.assertEqual({r[0] for r in db.execute("SELECT account FROM stashes")}, {"trade:Copy", "trade:Gamma"})
                self.assertEqual({r[0] for r in db.execute("SELECT account FROM stash_tabs")}, {"trade:Copy", "trade:Gamma"})
            data.run(db_path, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": gamma["Revision"], "Name": "Gamma"})
            with connect(db_path) as db:
                self.assertEqual({r[0] for r in db.execute("SELECT account FROM stashes")}, {"trade:Copy"})

        # (i) village_* COLLATE RTRIM trailing-space alias -> Writable=False (NOCASE control -> Writable=True).
        with tempfile.TemporaryDirectory(prefix="waypoint-r16-village-rtrim-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;"
                    + "INSERT INTO village_towns VALUES('Alpha ','Standard',555);"
                )
            self.assertTrue(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])
            with connect(c_copy) as db:
                db.executescript(
                    "DROP TABLE village_towns;"
                    + "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;"
                    + "INSERT INTO village_towns VALUES('Alpha ','Standard',555);"
                )
            self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

    def test_round17_trade_rev_single_rtrim_league_ambig_nul_meta_and_affinity(self):
        alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
        acct_json = lambda aid, name: json.dumps({"Id": aid, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})

        # (a) Offline merchant sale mutating stash_module_data or trade items invalidates account revision.
        with tempfile.TemporaryDirectory(prefix="waypoint-r17-trade-rev-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);"
                    + "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(stash,key)) STRICT;"
                    + "INSERT INTO stash_module_data VALUES(1,'async-trade.earnings.v1','{\"1\":10}');"
                    + "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);"
                )
            v1 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            alpha1 = v1["Accounts"][0]
            with connect(c_copy) as db:
                db.execute("UPDATE stash_module_data SET value='{\"1\":99}' WHERE stash=1 AND key='async-trade.earnings.v1'")
            with self.assertRaisesRegex(data.AccountError, "changed after"):
                data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": alpha1["Revision"], "Name": "Alpha"}, a_copy)
            v2 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            alpha2 = v2["Accounts"][0]
            with connect(c_copy) as db:
                db.execute("DELETE FROM items WHERE id=50")
            with self.assertRaisesRegex(data.AccountError, "changed after"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": alpha2["Revision"], "Name": "Gamma"}, a_copy)

        # (b) Single directly owned COLLATE RTRIM row shared by 'Alpha' and 'Alpha ' -> Writable=False (NOCASE control True).
        for tbl_kind in ("stash_saves", "stashes", "village_towns"):
            with self.subTest(single_rtrim=tbl_kind):
                with tempfile.TemporaryDirectory(prefix="waypoint-r17-single-rtrim-") as tmp:
                    if tbl_kind == "stashes":
                        db_path = Path(tmp) / "saves.db"
                        with connect(db_path) as db:
                            db.executescript(
                                "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;"
                                "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                                "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                                "CREATE TABLE stashes(account TEXT NOT NULL COLLATE RTRIM,save TEXT NOT NULL,PRIMARY KEY(account COLLATE BINARY)) STRICT;"
                                "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                                "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                                "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                                "INSERT INTO meta VALUES('accounts_imported','fixture');"
                                "INSERT INTO stashes VALUES('trade:Alpha','{}');"
                            )
                            db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                            db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Alpha ", acct_json(beta_id, "Alpha ")))
                        self.assertFalse(data.run(db_path, self.root, {"Action": "List"})["Writable"])
                    else:
                        c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                        with connect(a_copy) as db:
                            db.executescript(UPDATES + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;")
                            db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                            db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Alpha ", acct_json(beta_id, "Alpha ")))
                        with connect(c_copy) as db:
                            if tbl_kind == "stash_saves":
                                db.executescript(
                                    RELATIONAL_CHARACTERS_SCHEMA
                                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                                    + "DROP TABLE stash_saves;"
                                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);"
                                )
                            else:
                                db.executescript(
                                    RELATIONAL_CHARACTERS_SCHEMA
                                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                                    + "DROP TABLE IF EXISTS village_towns;"
                                    + "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;"
                                    + "INSERT INTO village_towns VALUES('Alpha','Standard',100);"
                                )
                        self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])
                        # NOCASE control stays Writable=True.
                        with connect(c_copy) as db:
                            if tbl_kind == "stash_saves":
                                db.executescript("DROP TABLE stash_saves; CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL UNIQUE COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0) STRICT; INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);")
                            else:
                                db.executescript("DROP TABLE village_towns; CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT; INSERT INTO village_towns VALUES('Alpha','Standard',100);")
                        self.assertTrue(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (c) League-qualified COLLATE RTRIM aliases for trailing-space account 'Beta ' in relational & legacy modes.
        for alias_key in ("Beta  (Hardcore) ", "trade:Beta  (Hardcore) "):
            with self.subTest(league_alias=alias_key):
                with tempfile.TemporaryDirectory(prefix="waypoint-r17-lg-rtrim-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta ", acct_json(beta_id, "Beta ")))
                    with connect(c_copy) as db:
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "DROP TABLE stash_saves;"
                            + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                        )
                        db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,10)", (alias_key,))
                    self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])
                with tempfile.TemporaryDirectory(prefix="waypoint-r17-lg-leg-rtrim-") as tmp:
                    db_path = Path(tmp) / "saves.db"
                    with connect(db_path) as db:
                        db.executescript(
                            "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                            "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                            "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE stashes(account TEXT NOT NULL COLLATE RTRIM,save TEXT NOT NULL,PRIMARY KEY(account COLLATE BINARY)) STRICT;"
                            "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                            "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                            "INSERT INTO meta VALUES('accounts_imported','fixture');"
                        )
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta ", acct_json(beta_id, "Beta ")))
                        db.execute("INSERT INTO stashes VALUES(?,'{}')", (alias_key,))
                    self.assertFalse(data.run(db_path, self.root, {"Action": "List"})["Writable"])

        # (d) Literal 'trade:' account-name ambiguity raises AccountError.
        with tempfile.TemporaryDirectory(prefix="waypoint-r17-trade-ambig-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "trade:Alpha", acct_json(beta_id, "trade:Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);"
                )
            with self.assertRaisesRegex(data.AccountError, "ambiguous account ownership"):
                data.run(c_copy, self.root, {"Action": "List"}, a_copy)

        # (e) Embedded-NUL ownership keys mark Writable=False across legacy, stash_saves, and village_towns, refusing Delete while preserving rows.
        with tempfile.TemporaryDirectory(prefix="waypoint-r17-nul-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO stashes VALUES(?,'{}')", ("Alpha (A\x00x)",))
                db.execute("INSERT INTO stash_tabs VALUES(?,0,'[]')", ("Alpha (A\x00yy",))
            view = data.run(db_path, self.root, {"Action": "List"})
            self.assertFalse(view["Writable"])
            with self.assertRaises(data.AccountError):
                data.run(db_path, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": view["Accounts"][0]["Revision"], "Name": "Alpha"})
            with connect(db_path) as db:
                self.assertEqual(db.execute("SELECT COUNT(*) FROM stashes").fetchone()[0], 1)
                self.assertEqual(db.execute("SELECT COUNT(*) FROM stash_tabs").fetchone()[0], 1)

        for rel_tbl in ("stash_saves", "village_towns"):
            with self.subTest(rel_nul=rel_tbl):
                with tempfile.TemporaryDirectory(prefix="waypoint-r17-rel-nul-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                        if rel_tbl == "stash_saves":
                            db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,10)", ("Alpha (A\x00x)",))
                        else:
                            db.execute("CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;")
                            db.execute("INSERT INTO village_towns(account,league) VALUES(?,'Standard')", ("Alpha\x00x",))
                    view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertFalse(view["Writable"], rel_tbl)
                    with self.assertRaises(data.AccountError):
                        data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": view["Accounts"][0]["Revision"], "Name": "Alpha"}, a_copy)
                    with connect(c_copy) as db:
                        self.assertEqual(db.execute(f"SELECT COUNT(*) FROM {rel_tbl}").fetchone()[0], 1)

        # (f) Dynamic NUMERIC child table stays Writable=True; known child TEXT FK marks Writable=False.
        for name, ddl, expected in (
            ("dyn_numeric", "CREATE TABLE character_delve(save NUMERIC PRIMARY KEY REFERENCES character_saves(id) ON DELETE CASCADE,depth INTEGER NOT NULL);", True),
            ("known_mod_text", "DROP TABLE IF EXISTS character_module_data; CREATE TABLE character_module_data(save TEXT REFERENCES character_saves(id),key TEXT,value TEXT,PRIMARY KEY(save,key));", False),
            ("known_cos_text", "DROP TABLE IF EXISTS character_cosmetics; CREATE TABLE character_cosmetics(save TEXT PRIMARY KEY REFERENCES character_saves(id) ON DELETE CASCADE,slot TEXT NOT NULL);", False),
        ):
            with self.subTest(child_affinity=name):
                with tempfile.TemporaryDirectory(prefix="waypoint-r17-aff-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" + ddl)
                    self.assertEqual(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"], expected, name)

        # (g) Alias probes are cached per distinct key in village_towns and stash_tabs (only 1 probe for many duplicate rows).
        with tempfile.TemporaryDirectory(prefix="waypoint-r17-cache-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta ", acct_json(beta_id, "Beta ")))
                db.executemany("INSERT INTO stash_tabs VALUES('Beta',?,'[]')", [(i,) for i in range(25)])
            probes = []
            with closing(data.open_saves(db_path, None, write=False)) as db:
                db.row_factory = sqlite3.Row
                db.set_trace_callback(lambda s: probes.append(s) if "COLLATE BINARY" in s and "stash_tabs" in s else None)
                data._snapshot(db)
            self.assertEqual(len(probes), 1, probes)
        with tempfile.TemporaryDirectory(prefix="waypoint-r17-vt-cache-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta ", acct_json(beta_id, "Beta ")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE IF EXISTS village_towns;"
                    + "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;"
                )
                db.executemany("INSERT INTO village_towns(account,league) VALUES('Beta',?)", [(f"L{i}",) for i in range(25)])
            vt_probes = []
            with closing(data.open_saves(c_copy, a_copy, write=False)) as db:
                db.row_factory = sqlite3.Row
                db.set_trace_callback(lambda s: vt_probes.append(s) if "COLLATE BINARY" in s and "village_towns" in s else None)
                data._snapshot(db)
            self.assertEqual(len(vt_probes), 1, vt_probes)

    def test_round18_literal_trade_multi_delim_reserved_rtrim_strict_any_rev_and_nul_bounds(self):
        alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
        acct_json = lambda aid, name: json.dumps({"Id": aid, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})

        # (1) Literal 'trade:Alpha' personal stash renames to 'Gamma' / 'Gamma (Hardcore)', NOT 'trade:Gamma'.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-lit-trade-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "trade:Alpha", acct_json(beta_id, "trade:Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);"
                    + "INSERT INTO stash_saves VALUES(2,'trade:Alpha (Hardcore)',0,1,20);"
                )
            v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertTrue(v["Writable"])
            data.run(c_copy, self.root, {"Action": "Rename", "AccountId": beta_id, "ExpectedRevision": v["Accounts"][0]["Revision"], "Name": "Gamma"}, a_copy)
            with connect(c_copy) as db:
                keys = [r[0] for r in db.execute("SELECT account FROM stash_saves ORDER BY id")]
            self.assertEqual(keys, ["Gamma", "Gamma (Hardcore)"])

        # (2) Multi-delimiter ambiguity across both prefixed and literal interpretations.
        for a_name, b_name, s_key in (
            ("trade:Alpha", "trade:Alpha (Beta)", "trade:Alpha (Beta) (Hardcore)"),
            ("trade:Alpha", "Alpha (Alt)", "trade:Alpha (Alt) (Hardcore)"),
        ):
            with self.subTest(multi_delim=(a_name, b_name, s_key)):
                with tempfile.TemporaryDirectory(prefix="waypoint-r18-md-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, a_name, acct_json(alpha_id, a_name)))
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, b_name, acct_json(beta_id, b_name)))
                    with connect(c_copy) as db:
                        db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                        db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,10)", (s_key,))
                    with self.assertRaisesRegex(data.AccountError, "ambiguous account ownership"):
                        data.run(c_copy, self.root, {"Action": "List"}, a_copy)

        # (3) Reserved shared guild server keys ('guild:g:1', '__guilds__') make account read-only and refuse Delete.
        for reserved in ("guild:g:1", "__guilds__"):
            with self.subTest(reserved=reserved):
                with tempfile.TemporaryDirectory(prefix="waypoint-r18-res-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, reserved, acct_json(alpha_id, reserved)))
                    with connect(c_copy) as db:
                        db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                        db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,10)", (reserved,))
                    view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertFalse(view["Writable"])
                    with self.assertRaises(data.AccountError):
                        data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": view["Accounts"][0]["Revision"], "Name": reserved}, a_copy)
                    with connect(c_copy) as db:
                        self.assertEqual(db.execute("SELECT COUNT(*) FROM stash_saves").fetchone()[0], 1)

        # (4) Single-row RTRIM literal+stripped symmetry: 'Alpha' + 'trade:Alpha ' sharing 'trade:Alpha'.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-rtrim-sym-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(UPDATES + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;")
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "trade:Alpha ", acct_json(beta_id, "trade:Alpha ")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);"
                )
            self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (5) Sole trailing-space owner 'Beta ' with exact RTRIM stash 'Beta ' and village 'Beta ' stays Writable=True.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-sole-trim-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta ", acct_json(beta_id, "Beta ")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves; DROP TABLE IF EXISTS village_towns;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Beta ',0,1,10);"
                    + "INSERT INTO village_towns VALUES('Beta ','Standard',50);"
                )
            self.assertTrue(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (6) STRICT ANY FK affinity on dynamic and known child tables + items FK affinities (with writable INTEGER control).
        recreate_item_children = (
            "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;"
            "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;"
        )
        for name, ddl, expected in (
            ("dyn_strict_any", "CREATE TABLE character_delve(save ANY PRIMARY KEY REFERENCES character_saves(id),depth INTEGER) STRICT;", False),
            ("known_cos_strict_any", "DROP TABLE IF EXISTS character_cosmetics; CREATE TABLE character_cosmetics(save ANY PRIMARY KEY REFERENCES character_saves(id),slot TEXT NOT NULL) STRICT;", False),
            ("items_int_control", "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" + recreate_item_children, True),
            ("items_stash_text", "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash TEXT REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" + recreate_item_children, False),
            ("items_char_text", "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; CREATE TABLE items(id INTEGER PRIMARY KEY,character TEXT REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" + recreate_item_children, False),
            ("items_parent_text", "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent TEXT REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;" + recreate_item_children, False),
        ):
            with self.subTest(strict_any_or_items=name):
                with tempfile.TemporaryDirectory(prefix="waypoint-r18-aff-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');" + ddl)
                    self.assertEqual(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"], expected, name)

        # (8) Merchant revision includes item_mods and item_skin_transfers.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-rev-mods-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);"
                    + "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);"
                    + "INSERT INTO item_mods VALUES(50,0,'mod_a',0,'[10]');"
                    + "INSERT INTO item_skin_transfers VALUES(50,'skin_a');"
                )
            v1 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            with connect(c_copy) as db:
                db.execute("UPDATE item_mods SET stat_values='[99]' WHERE item=50 AND ord=0")
            with self.assertRaisesRegex(data.AccountError, "changed after"):
                data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": v1, "Name": "Alpha"}, a_copy)
            v2 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            with connect(c_copy) as db:
                db.execute("UPDATE item_skin_transfers SET source='skin_b' WHERE target=50")
            with self.assertRaisesRegex(data.AccountError, "changed after"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": v2, "Name": "Gamma"}, a_copy)

        # (9) Merchant revision handles BLOB values without TypeError and distinguishes X'61' from TEXT 'YQ=='.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-blob-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);"
                    + "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value,PRIMARY KEY(stash,key));"
                )
                db.execute("INSERT INTO stash_module_data VALUES(1,'k',X'61')")
            rev_blob = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            with connect(c_copy) as db:
                db.execute("UPDATE stash_module_data SET value='YQ==' WHERE stash=1 AND key='k'")
            rev_text = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            self.assertNotEqual(rev_blob, rev_text)

        # (10) Incomplete items(character, stash) table with owned merchant stash browses read-only without error.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-incomp-items-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items;"
                    + "CREATE TABLE items(character INTEGER, stash INTEGER);"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);"
                )
            view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertFalse(view["Writable"])
            self.assertEqual(len(view["Accounts"]), 1)

        # (11) Bounded merchant revision queries: 20 merchant stashes use at most 1 query per table (not 20).
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-bounded-rev-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(stash,key)) STRICT;"
                )
                for i in range(1, 21):
                    db.execute("INSERT INTO stash_saves VALUES(?,?,0,1,10)", (i, f"trade:Alpha (L{i})"))
                    db.execute("INSERT INTO stash_module_data VALUES(?,'k','v')", (i,))
                    db.execute("INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(?,NULL,?,0,'placed',NULL,0,100)", (i, i))
                    db.execute("INSERT INTO item_mods VALUES(?,0,'m',0,'[]')", (i,))
                    db.execute("INSERT INTO item_skin_transfers VALUES(?,'s')", (i,))
            queries = {"stash_module_data": 0, "items": 0, "item_mods": 0, "item_skin_transfers": 0}
            with closing(data.open_saves(c_copy, a_copy, write=False)) as db:
                db.row_factory = sqlite3.Row
                def _trace(sql):
                    for tbl in queries:
                        if f'FROM "main"."{tbl}"' in sql:
                            queries[tbl] += 1
                db.set_trace_callback(_trace)
                data._snapshot(db)
            for tbl, count in queries.items():
                self.assertLessEqual(count, 1, (tbl, queries))

        # (12) Headerless orphaned bad-tab ('Ghost', 2147483648, '[]') does not raise TypeError.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-orphan-bad-tab-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                    "INSERT INTO stash_tabs VALUES('Ghost',2147483648,'[]');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            view = data.run(db_path, self.root, {"Action": "List"})
            self.assertEqual(len(view["Accounts"]), 1)

        # (13) Embedded-NUL bad-tab bounding: 200 distinct BINARY headers x 200 malformed tabs run 0 SQL probes.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-nul-bounds-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                for i in range(200):
                    db.execute("INSERT INTO stashes VALUES(?,'{}')", (f"A\x00h{i:03d}",))
                    db.execute("INSERT INTO stash_tabs VALUES(?,2147483648,'[]')", (f"A\x00t{i:03d}",))
            nul_probes = []
            with closing(data.open_saves(db_path, None, write=False)) as db:
                db.row_factory = sqlite3.Row
                db.set_trace_callback(lambda s: nul_probes.append(s) if "SELECT 1 FROM" in s and "COLLATE BINARY" in s and "stash_tabs" in s else None)
                data._snapshot(db)
            self.assertEqual(len(nul_probes), 0, nul_probes)
        # Positive control: trace predicate observes real _collation_matches SQL probe.
        with tempfile.TemporaryDirectory(prefix="waypoint-r18-nul-posctl-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE RTRIM,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE RTRIM,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta ", acct_json(beta_id, "Beta ")))
                db.execute("INSERT INTO stash_tabs VALUES('Beta',0,'[]')")
            pos_probes = []
            with closing(data.open_saves(db_path, None, write=False)) as db:
                db.row_factory = sqlite3.Row
                db.set_trace_callback(lambda s: pos_probes.append(s) if "SELECT 1 FROM" in s and "COLLATE BINARY" in s and "stash_tabs" in s else None)
                data._snapshot(db)
            self.assertGreaterEqual(len(pos_probes), 1, pos_probes)

    def test_round19_reserved_namespaces_fallback_guild_meta_delims_rtrim_dyn_rev_chunking_and_real_fk(self):
        alpha_id, beta_id, gamma_id = str(uuid.uuid4()), str(uuid.uuid4()), str(uuid.uuid4())
        acct_json = lambda aid, name: json.dumps({"Id": aid, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})

        # (1) guild-hideout:1 and league:Standard are reserved (Writable=False, Delete refused & rows preserved).
        for reserved in ("guild-hideout:1", "league:Standard", "guild:g:42", "__guilds__"):
            with self.subTest(reserved=reserved):
                with tempfile.TemporaryDirectory(prefix="waypoint-r19-res-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, reserved, acct_json(alpha_id, reserved)))
                    with connect(c_copy) as db:
                        db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                        db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,10)", (reserved,))
                    view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertFalse(view["Writable"])
                    with self.assertRaises(data.AccountError):
                        data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": view["Accounts"][0]["Revision"], "Name": reserved}, a_copy)
                    with connect(c_copy) as db:
                        self.assertEqual(db.execute("SELECT COUNT(*) FROM stash_saves").fetchone()[0], 1)

        # (2) Fallback account-specific guild storage guild:g:solo / guild:g:Alpha / guild:g:007 survives Rename AND direct Duplicate.
        for fallback_acct in ("g:solo", "g:Alpha", "g:007"):
            with self.subTest(fallback_guild=fallback_acct):
                with tempfile.TemporaryDirectory(prefix="waypoint-r19-fbg-dup-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, fallback_acct, acct_json(alpha_id, fallback_acct)))
                    with connect(c_copy) as db:
                        db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                        db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,10)", ("guild:" + fallback_acct,))
                    v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertTrue(v["Writable"])
                    data.run(c_copy, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": v["Accounts"][0]["Revision"], "Name": "CopiedAcct", "Password": "pw1234", "IncludeCharacters": True, "IncludeStash": True}, a_copy)
                    with connect(c_copy) as db:
                        keys_dup = [r[0] for r in db.execute("SELECT account FROM stash_saves ORDER BY account")]
                    self.assertEqual(keys_dup, sorted(["guild:CopiedAcct", "guild:" + fallback_acct]))
                    v2 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    orig_rev = next(a["Revision"] for a in v2["Accounts"] if a["Id"] == alpha_id)
                    data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": orig_rev, "Name": "RenamedAcct"}, a_copy)
                    with connect(c_copy) as db:
                        keys_ren = [r[0] for r in db.execute("SELECT account FROM stash_saves ORDER BY account")]
                    self.assertEqual(keys_ren, ["guild:CopiedAcct", "guild:RenamedAcct"])

        # (3) Adjacent table constraints rejected; single-quoted identifiers accepted.
        with tempfile.TemporaryDirectory(prefix="waypoint-r19-meta-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
            with connect(c_copy) as db:
                db.executescript(RELATIONAL_CHARACTERS_SCHEMA)
            for ddl, expect in (
                ("CREATE TABLE meta(key TEXT,value TEXT,UNIQUE(key) PRIMARY KEY(value) ON CONFLICT REPLACE);", False),
                ("CREATE TABLE meta('key' TEXT PRIMARY KEY ON CONFLICT REPLACE,value TEXT NOT NULL);", True),
                ("CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL,'extra' TEXT UNIQUE ON CONFLICT REPLACE DEFAULT NULL);", True),
            ):
                with connect(c_copy) as db:
                    db.executescript("DROP TABLE meta;" + ddl)
                self.assertEqual(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["CanRegister"], expect, ddl)

        # (4) 50,000 ' (' delimiters key completes without quadratic allocation.
        with tempfile.TemporaryDirectory(prefix="waypoint-r19-delim-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                huge_key = " (" * 50000 + "x)"
                db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,10)", (huge_key,))
            self.assertTrue(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (5) RTRIM probing uses actual competing spelling: 'Beta ' + 'beta' with row 'Beta ' stays Writable=True.
        with tempfile.TemporaryDirectory(prefix="waypoint-r19-rtrim-case-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(UPDATES + "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL COLLATE NOCASE,account TEXT NOT NULL,UNIQUE(name COLLATE BINARY)) STRICT;")
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Beta ", acct_json(alpha_id, "Beta ")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "beta", acct_json(beta_id, "beta")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves; DROP TABLE IF EXISTS village_towns;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE RTRIM,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account COLLATE BINARY,league)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Beta ',0,1,10);"
                    + "INSERT INTO village_towns VALUES('Beta ','Standard',50);"
                )
            self.assertTrue(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (6) Literal 'trade:Alpha' retains stale-revision protection; dynamic children invalidate revision;
        #     per-stash shape independence (Beta adding its first item does not change Alpha's empty merchant stash).
        with tempfile.TemporaryDirectory(prefix="waypoint-r19-rev-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "trade:Alpha", acct_json(alpha_id, "trade:Alpha")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta", acct_json(beta_id, "Beta")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "CREATE TABLE stash_affinities(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,affinity INTEGER NOT NULL,PRIMARY KEY(stash,tab)) STRICT;"
                    + "CREATE TABLE item_crucible_nodes(item INTEGER NOT NULL REFERENCES items(id),node INTEGER NOT NULL,PRIMARY KEY(item,node)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);"
                    + "INSERT INTO stash_saves VALUES(2,'trade:Beta',0,1,10);"
                )
            v0 = {a["Id"]: a["Revision"] for a in data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"]}
            with connect(c_copy) as db:
                db.execute("INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,2,0,'placed',NULL,0,100)")
            v1 = {a["Id"]: a["Revision"] for a in data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"]}
            self.assertEqual(v0[alpha_id], v1[alpha_id], "Beta's first merchant item must not change Alpha's revision")
            self.assertNotEqual(v0[beta_id], v1[beta_id])
            with connect(c_copy) as db:
                db.execute("INSERT INTO stash_affinities VALUES(1,0,3)")
            v2 = {a["Id"]: a["Revision"] for a in data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"]}
            self.assertNotEqual(v1[alpha_id], v2[alpha_id], "Dynamic stash child must invalidate literal trade: revision")
            with connect(c_copy) as db:
                db.execute("INSERT INTO item_crucible_nodes VALUES(50,7)")
            v3 = {a["Id"]: a["Revision"] for a in data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"]}
            self.assertNotEqual(v2[beta_id], v3[beta_id], "Dynamic item child must invalidate revision")

        # (7) >500 merchant stashes and >500 merchant items stay chunked in SQLite (never unrestricted SELECT *).
        with tempfile.TemporaryDirectory(prefix="waypoint-r19-chunk-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(stash,key)) STRICT;"
                )
                db.executemany("INSERT INTO stash_saves VALUES(?,?,0,1,10)", [(i, f"trade:Alpha (L{i})") for i in range(1, 503)])
                db.executemany("INSERT INTO stash_tab_headers VALUES(?,0,'T',0)", [(i,) for i in range(1, 503)])
                db.executemany("INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(?,NULL,?,0,'placed',NULL,0,100)", [(i, i) for i in range(1, 503)])
                db.executemany("INSERT INTO item_mods VALUES(?,0,'m',0,'[]')", [(i,) for i in range(1, 503)])
            selects = []
            with closing(data.open_saves(c_copy, a_copy, write=False)) as db:
                db.row_factory = sqlite3.Row
                db.set_trace_callback(lambda s: selects.append(s) if s.lstrip().upper().startswith("SELECT ") else None)
                data._snapshot(db)
            mod_q = [s for s in selects if '"stash_module_data"' in s]
            item_q = [s for s in selects if '"items" AS c' in s]
            mods_q = [s for s in selects if '"item_mods" AS c' in s]
            hdr_q = [s for s in selects if '"stash_tab_headers"' in s]
            self.assertEqual(len(mod_q), 2, mod_q)
            self.assertEqual(len(item_q), 2, item_q)
            self.assertEqual(len(mods_q), 2, mods_q)
            self.assertEqual(len(hdr_q), 2, hdr_q)
            self.assertTrue(all(" IN (" in s for s in mod_q + item_q + mods_q + hdr_q))
            self.assertFalse(any('SELECT * FROM "main"."items"' in s for s in selects))
            self.assertFalse(any('SELECT * FROM "main"."stash_module_data"' in s for s in selects))
            self.assertFalse(any('SELECT * FROM "main"."item_mods"' in s for s in selects))
            self.assertFalse(any('SELECT * FROM "main"."stash_tab_headers"' in s for s in selects))
            v1 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]
            self.assertEqual(v1["StashTabs"], 502)
            with connect(c_copy) as db:
                db.execute("UPDATE stash_tab_headers SET name='T502' WHERE stash=502 AND tab=0")
            v2 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]
            self.assertNotEqual(v1["Revision"], v2["Revision"])

        # (8) REAL -9223372036854775808.0 FK matching INTEGER PRIMARY KEY long.MinValue invalidates revision.
        with tempfile.TemporaryDirectory(prefix="waypoint-r19-real-fk-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            min_i64 = -9223372036854775808
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE item_mods;"
                    + "CREATE TABLE item_mods(item NUMERIC NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord));"
                )
                db.execute("INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10)")
                db.execute("INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(?,NULL,1,0,'placed',NULL,0,100)", (min_i64,))
                db.execute("INSERT INTO item_mods VALUES(?,0,'m',0,'[1]')", (float(min_i64),))
            r1 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            with connect(c_copy) as db:
                db.execute("UPDATE item_mods SET stat_values='[2]'")
            r2 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            self.assertNotEqual(r1, r2)

        # (9) Reserved target name rejected on Rename/Duplicate.
        with tempfile.TemporaryDirectory(prefix="waypoint-r19-ren-res-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (gamma_id, "Alpha", acct_json(gamma_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
            rev = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            with self.assertRaisesRegex(data.AccountError, "reserved"):
                data.run(c_copy, self.root, {"Action": "Rename", "AccountId": gamma_id, "ExpectedRevision": rev, "Name": "__guilds__"}, a_copy)
            with self.assertRaisesRegex(data.AccountError, "reserved"):
                data.run(c_copy, self.root, {"Action": "Duplicate", "AccountId": gamma_id, "ExpectedRevision": rev, "Name": "__guilds__", "Password": "pw1234", "IncludeCharacters": False, "IncludeStash": False}, a_copy)

    def test_round20_canonical_guild_empty_login_raw_row_nocase_nul_rtrim_league_nullable_family_and_headers(self):
        alpha_id, beta_id = str(uuid.uuid4()), str(uuid.uuid4())
        acct_json = lambda aid, name: json.dumps({"Id": aid, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})

        # (1) Imported account 'g:42' collides with canonical shared guild namespace -> Writable=False.
        with tempfile.TemporaryDirectory(prefix="waypoint-r20-g42-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "g:42", acct_json(alpha_id, "g:42")))
            with connect(c_copy) as db:
                db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                db.execute("INSERT INTO stash_saves VALUES(1,'guild:g:42',0,1,10)")
            self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (2) Empty imported account "" preserves zero-length prefix: ambiguous with literal " (Hardcore)".
        with tempfile.TemporaryDirectory(prefix="waypoint-r20-empty-ambig-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "", acct_json(alpha_id, "")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, " (Hardcore)", acct_json(beta_id, " (Hardcore)")))
            with connect(c_copy) as db:
                db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                db.execute("INSERT INTO stash_saves VALUES(1,' (Hardcore)',0,1,10)")
            with self.assertRaisesRegex(data.AccountError, "ambiguous account ownership"):
                data.run(c_copy, self.root, {"Action": "List"}, a_copy)

        # (3) Extra account_characters.item_count column is preserved in BOTH revision and Duplicate.
        with tempfile.TemporaryDirectory(prefix="waypoint-r20-raw-row-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            cid = str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "ALTER TABLE account_characters ADD COLUMN item_count INTEGER NOT NULL DEFAULT 37;"
                )
                db.execute(
                    "INSERT INTO account_characters(id,account_id,name,class,level,league,area_id,created_utc,last_played_utc) VALUES(?,?,'Hero',1,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z')",
                    (cid, alpha_id),
                )
            v1 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            with connect(c_copy) as db:
                db.execute("UPDATE account_characters SET item_count=41 WHERE id=?", (cid,))
            v2 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            self.assertNotEqual(v1, v2)
            data.run(c_copy, self.root, {"Action": "Duplicate", "AccountId": alpha_id, "ExpectedRevision": v2, "Name": "Beta", "Password": "pw1234", "IncludeCharacters": True, "IncludeStash": False, "CharacterNames": {cid: "HeroCopy"}}, a_copy)
            with connect(c_copy) as db:
                copied_val = db.execute("SELECT item_count FROM account_characters WHERE name='HeroCopy'").fetchone()[0]
            self.assertEqual(copied_val, 41)

        # (4) NOCASE embedded-NUL: header 'A\0h001' + malformed tab 'a\0t001' (tab=2147483648) raises AccountError.
        with tempfile.TemporaryDirectory(prefix="waypoint-r20-nocase-nul-") as tmp:
            db_path = Path(tmp) / "saves.db"
            with connect(db_path) as db:
                db.executescript(
                    "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                    "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                    "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                    "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                    "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                    "INSERT INTO meta VALUES('accounts_imported','fixture');"
                )
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO stashes VALUES(?,'{}')", ("A\x00h001",))
                db.execute("INSERT INTO stash_tabs VALUES(?,2147483648,'[]')", ("a\x00t001",))
            with self.assertRaisesRegex(data.AccountError, "not an integer"):
                data.run(db_path, self.root, {"Action": "List"})

        # (5) League-qualified RTRIM probe uses actual competing account spelling: 'Beta (Hardcore) ' + 'beta' stays Writable=True.
        with tempfile.TemporaryDirectory(prefix="waypoint-r20-rtrim-league-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "beta", acct_json(beta_id, "beta")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Beta (Hardcore) ',0,1,10);"
                    + "INSERT INTO stash_saves VALUES(2,'trade:Beta (Hardcore) ',0,1,20);"
                )
            self.assertTrue(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])

        # (6) Read-only items.stash TEXT ('1') with item_mods browses cleanly without KeyError.
        with tempfile.TemporaryDirectory(prefix="waypoint-r20-text-stash-fk-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items;"
                    + "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash TEXT REFERENCES stash_saves(id),inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
                    + "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;"
                    + "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);"
                    + "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,'1',0,'placed',NULL,0,100);"
                    + "INSERT INTO item_mods VALUES(50,0,'m',0,'[1]');"
                )
            v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertFalse(v["Writable"])
            self.assertEqual(len(v["Accounts"]), 1)

        # (7) snapshot_relational(..., schema_info=None) succeeds without AttributeError.
        with tempfile.TemporaryDirectory(prefix="waypoint-r20-schema-none-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
            with closing(data.open_saves(c_copy, a_copy, write=False)) as db:
                db.row_factory = sqlite3.Row
                accts = [dict(r) for r in db.execute('SELECT id,name,account FROM auth."accounts"')]
                for a in accts:
                    a["data"] = data.record(a["account"]); a["characters"] = []; a["stashes"] = []; a["tabs"] = []
                owners = {a["id"]: a for a in accts}
                by_name = {data.fold(a["name"]): a for a in accts}
                res, _ = data.snapshot_relational(db, accts, owners, by_name, True, schema_info=None)
                self.assertEqual(len(res), 1)

        # (8) Shared expected-digest parity fixture: nullable family, REAL (1.0/-0.0/1e20), BLOB vs TEXT, Unicode, dynamic children.
        with tempfile.TemporaryDirectory(prefix="waypoint-r20-digest-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            fixed_aid = "00000000-0000-0000-0000-000000000001"
            fixed_cid = "00000000-0000-0000-0000-000000000002"
            fixed_acct = json.dumps({"Id": fixed_aid, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}, sort_keys=True, separators=(",", ":"))
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (fixed_aid, "Alpha", fixed_acct))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE character_ascendancies;"
                    + "CREATE TABLE character_ascendancies(save INTEGER PRIMARY KEY REFERENCES character_saves(id),family TEXT,ascendancy TEXT,revision TEXT) STRICT;"
                    + "CREATE TABLE stash_module_data(stash INTEGER NOT NULL REFERENCES stash_saves(id),key TEXT NOT NULL,value,PRIMARY KEY(stash,key));"
                    + "CREATE TABLE stash_affinities(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,affinity,PRIMARY KEY(stash,tab));"
                    + "CREATE TABLE item_crucible_nodes(item INTEGER NOT NULL REFERENCES items(id),node INTEGER NOT NULL,note TEXT,PRIMARY KEY(item,node));"
                    + "DROP TABLE IF EXISTS village_towns;"
                    + "CREATE TABLE village_towns(account TEXT NOT NULL COLLATE NOCASE,league TEXT NOT NULL COLLATE NOCASE,treasury_gold INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(account,league)) STRICT;"
                    + "INSERT INTO character_saves(id,name,deleted_utc,has_inventories) VALUES(10,'Hero',NULL,1);"
                    + "INSERT INTO character_ascendancies VALUES(10,NULL,'Slayer',NULL);"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,50);"
                    + "INSERT INTO stash_tab_headers VALUES(1,0,'Привет <>&'' 世界',0);"
                    + "INSERT INTO stash_affinities VALUES(1,0,1.0),(1,1,-0.0),(1,2,1e20);"
                    + "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);"
                    + "INSERT INTO item_mods VALUES(50,0,'mod_ü',0,'[10]');"
                    + "INSERT INTO item_skin_transfers VALUES(50,'skin_世界');"
                    + "INSERT INTO item_crucible_nodes VALUES(50,7,'<&>');"
                    + "INSERT INTO village_towns VALUES('Alpha','Standard',42);"
                )
                db.execute(
                    "INSERT INTO account_characters(id,account_id,name,class,level,league,area_id,created_utc,last_played_utc) VALUES(?,?,'Hero',1,10,'Standard','1_1_1','2026-01-01T00:00:00Z','2026-01-01T00:00:00Z')",
                    (fixed_cid, fixed_aid),
                )
                db.execute("INSERT INTO stash_module_data VALUES(1,'b',X'61')")
                db.execute("INSERT INTO stash_module_data VALUES(1,'t','YQ==')")
                db.execute("INSERT INTO stash_module_data VALUES(1,'u','Привет 世界 <>&''')")
                db.execute("INSERT INTO stash_module_data VALUES(1,'n',NULL)")
                db.execute("INSERT INTO stash_module_data VALUES(1,'f1',1.0),(1,'f2',-0.0),(1,'f3',1e20)")
            digest = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]["Revision"]
            self.assertEqual(digest, "71ccb81a613dd108a4cc76d6e4cbb1c758b56ccfab2b5b07ba18a1fdd7094519")

    def test_round21_reserved_shapes_empty_delete_guild_id_bounds_dup_stash_id_gen_headers_and_canon_prefix(self):
        alpha_id = str(uuid.uuid4())
        acct_json = lambda aid, name: json.dumps({"Id": aid, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"})

        # (1) League-qualified reserved-prefix accounts -> Writable=False (relational & legacy).
        for reserved in ("g:42 (alt) v2", "guild:g:42 (x)y", "__guilds__ (x)y"):
            with self.subTest(reserved_shape=reserved):
                with tempfile.TemporaryDirectory(prefix="waypoint-r21-res-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, reserved, acct_json(alpha_id, reserved)))
                    with connect(c_copy) as db:
                        db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                    self.assertFalse(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"], reserved)
                with tempfile.TemporaryDirectory(prefix="waypoint-r21-res-leg-") as tmp:
                    db_path = Path(tmp) / "saves.db"
                    with connect(db_path) as db:
                        db.executescript(
                            "CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT NOT NULL UNIQUE COLLATE NOCASE,account TEXT NOT NULL) STRICT;"
                            "CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT NOT NULL,name TEXT NOT NULL UNIQUE COLLATE NOCASE,created_utc TEXT NOT NULL,character TEXT NOT NULL) STRICT;"
                            "CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE stash_tabs(account TEXT NOT NULL COLLATE NOCASE,tab INTEGER NOT NULL,items TEXT NOT NULL,PRIMARY KEY(account,tab)) STRICT;"
                            "CREATE TABLE deleted_characters(name TEXT NOT NULL,deleted_utc TEXT NOT NULL,save TEXT NOT NULL) STRICT;"
                            "CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT NOT NULL) STRICT;"
                            "INSERT INTO meta VALUES('accounts_imported','fixture');"
                        )
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, reserved, acct_json(alpha_id, reserved)))
                    self.assertFalse(data.run(db_path, self.root, {"Action": "List"})["Writable"], "leg-" + reserved)

        # (2) Empty imported login "": Delete refused, Rename works.
        with tempfile.TemporaryDirectory(prefix="waypoint-r21-empty-del-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "", acct_json(alpha_id, "")))
            with connect(c_copy) as db:
                db.executescript(RELATIONAL_CHARACTERS_SCHEMA + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');")
                db.execute("INSERT INTO stash_saves VALUES(1,' (Hardcore)',0,1,10)")
            view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertTrue(view["Writable"])
            rev = view["Accounts"][0]["Revision"]
            with self.assertRaisesRegex(data.AccountError, "Empty account names cannot be deleted"):
                data.run(c_copy, self.root, {"Action": "Delete", "AccountId": alpha_id, "ExpectedRevision": rev, "Name": ""}, a_copy)
            data.run(c_copy, self.root, {"Action": "Rename", "AccountId": alpha_id, "ExpectedRevision": rev, "Name": "RenamedEmpty"}, a_copy)
            with connect(c_copy) as db:
                self.assertEqual([r[0] for r in db.execute("SELECT account FROM stash_saves")], ["RenamedEmpty (Hardcore)"])

        # (3) Canonical guild-ID parser boundary and reserved-name parity (including guild: / (x) wrappers and ASCII-only folding).
        for gid, expected in (
            ("0", True),
            ("18446744073709551615", True),
            ("18446744073709551616", False),
            ("9" * 4301, False),
            ("42\x00", False),
        ):
            self.assertEqual(data.is_reserved_server_stash_key("guild:g:" + gid), expected, gid)
        for candidate, expected in (
            ("__guilds__", True),
            ("__GUILDS__", True),
            ("__guilds__ (x)", True),
            ("__GUILDS__ (Standard) ", True),
            ("guild-hideout:1", True),
            ("GUILD-HIDEOUT:1", True),
            ("league:Standard", True),
            ("LEAGUE:Hardcore", True),
            ("guild:g:42", True),
            ("guild:g:42 ", True),
            ("guild:g:1 (Standard)", True),
            ("g:1", True),
            ("G:1", True),
            ("g:1 ", True),
            ("g:1 (Standard)", True),
            ("g:007", False),
            ("g:solo", False),
            ("g:18446744073709551616", False),
            ("guild:g:007", False),
            ("guild:g:solo", False),
            ("guild:g:Alpha", False),
            ("Alice", False),
            ("__guild\u017f__", False),
            ("__guild\u017f__ (x)", False),
            ("gu\u0131ld:g:1", False),
            ("gu\u0130ld-hideout:1", False),
        ):
            self.assertEqual(data.is_reserved_account_name(candidate), expected, repr(candidate))

        # (4) Duplicate non-PK stash_saves.id=1 (2 owned rows AND 1 owned + 1 unowned) -> no crash, exact StashTabs.
        for second_owner in ("trade:Alpha", "Orphan"):
            with self.subTest(dup_stash_second=second_owner):
                with tempfile.TemporaryDirectory(prefix="waypoint-r21-dup-sid-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; DROP TABLE stash_tab_headers; DROP TABLE stash_saves;"
                            + "CREATE TABLE stash_saves(id INTEGER NOT NULL,account TEXT NOT NULL COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0);"
                            + "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL,tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;"
                            + "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER,inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
                            + "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;"
                            + "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;"
                            + "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10);"
                            + "INSERT INTO stash_tab_headers VALUES(1,0,'Tab0',0);"
                            + "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);"
                        )
                        db.execute("INSERT INTO stash_saves VALUES(1,?,0,1,20)", (second_owner,))
                    v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertFalse(v["Writable"])
                    self.assertEqual(v["Accounts"][0]["StashTabs"], 1)

        # (5) Generated column hidden INTEGER GENERATED ALWAYS AS (tab <> 0) VIRTUAL in stash_tab_headers.
        with tempfile.TemporaryDirectory(prefix="waypoint-r21-gen-hdr-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_tab_headers;"
                    + "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER GENERATED ALWAYS AS (tab <> 0) VIRTUAL,PRIMARY KEY(stash,tab)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10);"
                    + "INSERT INTO stash_tab_headers(stash,tab,name) VALUES(1,0,'Visible'),(1,1,'Hidden');"
                )
            v1 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]
            self.assertEqual(v1["StashTabs"], 1)
            with connect(c_copy) as db:
                db.execute("UPDATE stash_tab_headers SET name='Hidden2' WHERE stash=1 AND tab=1")
            v2 = data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"][0]
            self.assertNotEqual(v1["Revision"], v2["Revision"])

        # (6) Prefixed RTRIM probe uses canonical lowercase prefix: login 'beta' + sole row 'TRADE:beta (Hardcore) ' -> Writable=True,
        #     and Rename/Duplicate Alpha -> beta succeeds.
        with tempfile.TemporaryDirectory(prefix="waypoint-r21-canon-prefix-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "beta", acct_json(alpha_id, "beta")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'TRADE:beta (Hardcore) ',0,1,10);"
                )
            self.assertTrue(data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Writable"])
        for action in ("Rename", "Duplicate"):
            with self.subTest(dest_canon_prefix=action):
                with tempfile.TemporaryDirectory(prefix="waypoint-r22-dest-prefix-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "DROP TABLE stash_saves;"
                            + "CREATE TABLE stash_saves(id INTEGER PRIMARY KEY,account TEXT NOT NULL COLLATE RTRIM,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0,UNIQUE(account COLLATE BINARY)) STRICT;"
                            + "INSERT INTO stash_saves VALUES(1,'TRADE:beta (Hardcore) ',0,1,10);"
                        )
                    v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertTrue(v["Writable"])
                    req = {"Action": action, "AccountId": alpha_id, "ExpectedRevision": v["Accounts"][0]["Revision"], "Name": "beta"}
                    if action == "Duplicate":
                        req.update({"Password": "pw1234", "IncludeCharacters": False, "IncludeStash": True})
                    data.run(c_copy, self.root, req, a_copy)

    def test_round22_hidden_validation_shared_merchant_id_join_reorder_and_guild_id_db(self):
        alpha_id, beta_id = "00000000-0000-0000-0000-000000000001", "00000000-0000-0000-0000-000000000002"
        acct_json = lambda aid, name: json.dumps({"Id": aid, "Name": name, "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z"}, sort_keys=True, separators=(",", ":"))

        # (1) Malformed generated hidden ('0', 'false', out-of-range integers 2, -1, and SQL NULL) -> Writable=False, no exception, StashTabs=1 (only integer 1 hides).
        for tag, col_def in (
            ("str_zero", "TEXT GENERATED ALWAYS AS ('0') VIRTUAL"),
            ("str_false", "TEXT GENERATED ALWAYS AS ('false') VIRTUAL"),
            ("int_two", "INTEGER GENERATED ALWAYS AS (2) VIRTUAL"),
            ("int_neg_one", "INTEGER GENERATED ALWAYS AS (-1) VIRTUAL"),
            ("int_null", "INTEGER GENERATED ALWAYS AS (NULL) VIRTUAL"),
        ):
            with self.subTest(hidden=tag):
                with tempfile.TemporaryDirectory(prefix="waypoint-r22-hidden-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "DROP TABLE stash_tab_headers;"
                            + f"CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,hidden {col_def},PRIMARY KEY(stash,tab)) STRICT;"
                            + "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10);"
                            + "INSERT INTO stash_tab_headers(stash,tab,name) VALUES(1,0,'Tab0');"
                        )
                    v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertFalse(v["Writable"])
                    self.assertEqual(v["Accounts"][0]["StashTabs"], 1)

        # (1b) Legacy absent hidden column stays Writable=True and visible; mixed-case Hidden=1 hides & stays writable; Hidden=2 stays visible & read-only.
        for tag, table_sql, insert_sql, expect_writable, expect_tabs in (
            (
                "legacy_absent",
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,PRIMARY KEY(stash,tab)) STRICT;",
                "INSERT INTO stash_tab_headers(stash,tab,name) VALUES(1,0,'Tab0');",
                True,
                1,
            ),
            (
                "mixed_case_one",
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,Hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;",
                "INSERT INTO stash_tab_headers(stash,tab,name,Hidden) VALUES(1,0,'Tab0',1);",
                True,
                0,
            ),
            (
                "mixed_case_two",
                "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,Hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;",
                "INSERT INTO stash_tab_headers(stash,tab,name,Hidden) VALUES(1,0,'Tab0',2);",
                False,
                1,
            ),
        ):
            with self.subTest(hidden=tag):
                with tempfile.TemporaryDirectory(prefix="waypoint-r24-hidden-") as tmp:
                    c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
                    with connect(a_copy) as db:
                        db.executescript(AUTH_SCHEMA)
                        db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                    with connect(c_copy) as db:
                        db.executescript(
                            RELATIONAL_CHARACTERS_SCHEMA
                            + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                            + "DROP TABLE stash_tab_headers;"
                            + table_sql
                            + "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,10);"
                            + insert_sql
                        )
                    v = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
                    self.assertEqual(v["Writable"], expect_writable)
                    self.assertEqual(v["Accounts"][0]["StashTabs"], expect_tabs)

        # (2) Non-PK shared merchant stash id=1 across Alpha & Beta distributes items to BOTH owners' revisions.
        with tempfile.TemporaryDirectory(prefix="waypoint-r22-shared-merchant-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (beta_id, "Beta", acct_json(beta_id, "Beta")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items; DROP TABLE stash_tab_headers; DROP TABLE stash_saves;"
                    + "CREATE TABLE stash_saves(id INTEGER NOT NULL,account TEXT NOT NULL COLLATE NOCASE,last_tab INTEGER NOT NULL DEFAULT 0,next_item_id INTEGER NOT NULL DEFAULT 1,gold INTEGER NOT NULL DEFAULT 0);"
                    + "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL,tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;"
                    + "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER REFERENCES character_saves(id),stash INTEGER,inventory INTEGER,role TEXT NOT NULL,parent INTEGER REFERENCES items(id),ord INTEGER NOT NULL,type INTEGER NOT NULL,CHECK((character IS NULL)<>(stash IS NULL))) STRICT;"
                    + "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord)) STRICT;"
                    + "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'trade:Alpha',0,1,10),(1,'trade:Beta',0,1,10);"
                    + "INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(50,NULL,1,0,'placed',NULL,0,100);"
                )
            v1 = {a["Name"]: a["Revision"] for a in data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"]}
            with connect(c_copy) as db:
                db.execute("UPDATE items SET type=200 WHERE id=50")
            v2 = {a["Name"]: a["Revision"] for a in data.run(c_copy, self.root, {"Action": "List"}, a_copy)["Accounts"]}
            self.assertNotEqual(v1["Alpha"], v2["Alpha"])
            self.assertNotEqual(v1["Beta"], v2["Beta"])

        # (3) EXPLAIN QUERY PLAN on the ACTUAL traced production snapshot query with TEXT items.stash reorders items before s.
        with tempfile.TemporaryDirectory(prefix="waypoint-r22-eqp-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", acct_json(alpha_id, "Alpha")))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE item_mods; DROP TABLE item_skin_transfers; DROP TABLE items;"
                    + "CREATE TABLE items(id INTEGER PRIMARY KEY,character INTEGER,stash TEXT,inventory INTEGER,role TEXT NOT NULL,parent INTEGER,ord INTEGER NOT NULL,type INTEGER NOT NULL);"
                    + "CREATE TABLE item_mods(item INTEGER NOT NULL REFERENCES items(id),ord INTEGER NOT NULL,mod TEXT NOT NULL,section INTEGER NOT NULL,stat_values TEXT NOT NULL,PRIMARY KEY(item,ord));"
                    + "CREATE TABLE item_skin_transfers(target INTEGER PRIMARY KEY REFERENCES items(id),source TEXT NOT NULL);"
                )
                db.executemany("INSERT INTO stash_saves VALUES(?,?,0,1,10)", [(i, f"trade:Alpha (L{i})") for i in range(1, 501)])
                db.executemany("INSERT INTO items(id,character,stash,inventory,role,parent,ord,type) VALUES(?,NULL,?,0,'placed',NULL,0,100)", [(i, str((i % 500) + 1)) for i in range(1, 1001)])
                db.execute("ANALYZE")
            selects = []
            with closing(data.open_saves(c_copy, a_copy, write=False)) as db:
                db.row_factory = sqlite3.Row
                db.set_trace_callback(lambda s: selects.append(s) if s.lstrip().upper().startswith("SELECT ") else None)
                try:
                    data._snapshot(db)
                finally:
                    db.set_trace_callback(None)
                mods_q = [s for s in selects if '"item_mods" AS c' in s and '"items" AS p' in s and '"stash_saves"' in s]
                self.assertEqual(len(mods_q), 1, selects)
                plan = [r[3] for r in db.execute("EXPLAIN QUERY PLAN " + mods_q[0])]
                p_idx = next((i for i, line in enumerate(plan) if "SCAN p" in line), -1)
                s_idx = next((i for i, line in enumerate(plan) if "SEARCH s" in line or "SCAN s" in line), -1)
                c_idx = next((i for i, line in enumerate(plan) if "SEARCH c" in line), -1)
                self.assertGreaterEqual(p_idx, 0, plan)
                self.assertLess(p_idx, s_idx, plan)
                self.assertLess(s_idx, c_idx, plan)

    def test_legacy_stash_tabs_generated_column_is_read_only(self):
        for kind in ("VIRTUAL", "STORED"):
            with self.subTest(kind=kind), tempfile.TemporaryDirectory(prefix="waypoint-gen-") as tmp:
                path = Path(tmp) / "saves.db"
                alpha_id = str(uuid.uuid4())
                with connect(path) as db:
                    db.executescript(f"""
                        CREATE TABLE accounts(id TEXT PRIMARY KEY,name TEXT UNIQUE COLLATE NOCASE,account TEXT);
                        CREATE TABLE account_characters(id TEXT PRIMARY KEY,account_id TEXT,name TEXT UNIQUE COLLATE NOCASE,created_utc TEXT,character TEXT);
                        CREATE TABLE characters(name TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                        CREATE TABLE stashes(account TEXT PRIMARY KEY COLLATE NOCASE,save TEXT);
                        CREATE TABLE stash_tabs(account TEXT COLLATE NOCASE,tab INTEGER,items TEXT,extra TEXT GENERATED ALWAYS AS (account) {kind},PRIMARY KEY(account,tab));
                        CREATE TABLE deleted_characters(name TEXT,deleted_utc TEXT,save TEXT);
                        CREATE TABLE meta(key TEXT PRIMARY KEY,value TEXT);
                        INSERT INTO meta VALUES('accounts_imported','fixture');
                    """)
                    rec = {"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z", "ClientDigestHash": None}
                    db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps(rec)))
                    db.execute("INSERT INTO stashes VALUES('Alpha','{}')")
                    db.execute("INSERT INTO stash_tabs(account,tab,items) VALUES('Alpha',0,'[]')")
                view = data.run(path, self.root, {"Action": "List"})
                self.assertFalse(view["Writable"])
                self.assertEqual(len(view["Accounts"]), 1)

    def test_relational_unique_category_subpages_excluded_from_visible_stash_tabs(self):
        with tempfile.TemporaryDirectory(prefix="waypoint-uc-") as tmp:
            c_copy, a_copy = Path(tmp) / "characters.db", Path(tmp) / "auth.db"
            alpha_id = str(uuid.uuid4())
            with connect(a_copy) as db:
                db.executescript(AUTH_SCHEMA)
                rec = {"Id": alpha_id, "Name": "Alpha", "PasswordHash": "h", "PasswordSalt": "s", "CreatedUtc": "2026-01-01T00:00:00Z", "ClientDigestHash": None}
                db.execute("INSERT INTO accounts VALUES(?,?,?)", (alpha_id, "Alpha", json.dumps(rec)))
            with connect(c_copy) as db:
                db.executescript(
                    RELATIONAL_CHARACTERS_SCHEMA
                    + "INSERT INTO meta VALUES('accounts_imported','fixture'),('relational_saves','1');"
                    + "DROP TABLE stash_tab_headers;"
                    + "CREATE TABLE stash_tab_headers(stash INTEGER NOT NULL REFERENCES stash_saves(id),tab INTEGER NOT NULL,name TEXT NOT NULL,hidden INTEGER NOT NULL DEFAULT 0,unique_category INTEGER NOT NULL DEFAULT 0,PRIMARY KEY(stash,tab)) STRICT;"
                    + "INSERT INTO stash_saves VALUES(1,'Alpha',0,1,0);"
                    + "INSERT INTO stash_tab_headers(stash,tab,name,hidden,unique_category) VALUES(1,0,'Main',0,0),(1,1,'HiddenTab',1,0),(1,2,'UniqueArmour',0,7),(1,3,'UniqueWeapon',0,12);"
                )
            view = data.run(c_copy, self.root, {"Action": "List"}, a_copy)
            self.assertTrue(view["Writable"])
            self.assertEqual(view["Accounts"][0]["StashTabs"], 1)


if __name__ == "__main__":
    unittest.main(verbosity=2)
