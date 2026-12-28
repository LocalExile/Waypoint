"""Offline LocalExile account-data adapter. Requests arrive on stdin; credentials never leave it.

Storage contract: LocalExile main 89b7aa908213ac8eb9b5ac5aa7ae54c14189c3e9 (one saves.db), from the database split on
(LocalExile/LocalExile#758) characters.db with the accounts in auth.db, and from relational saves on
(2026_11_11_181109_relational_saves.sql and later migrations such as 2026_11_28_074558_settlers_village.sql) relational
character/item/stash/village tables in characters.db with accounts in auth.db, which this helper attaches as `auth` the
way the servers do. Additional single-FK child tables of character_saves(id), stash_saves(id) or items(id) are discovered
from SQLite foreign-key metadata when they are unreferenced and collision-free on clone. A change across both files commits
in each file on its own: RuntimeBridge backs both up first.
The layouts from the database split on were last verified at dea1ac23dd3d491a23083b205c54808951382011.
This helper never initializes schemas, runs emulator code, or manages processes/backups.
RuntimeBridge supplies ownership checks, writer serialization and the backup policy.
"""
import base64
from contextlib import closing
import datetime as dt
import hashlib
import json
import math
import os
from pathlib import Path
import re
import secrets
import sqlite3
import struct
import sys
import uuid


class AccountError(Exception):
    pass


SCHEMA = {
    "accounts": ("id", "name", "account"),
    "account_characters": ("id", "account_id", "name", "created_utc", "character"),
    "characters": ("name", "save"), "stashes": ("account", "save"),
    "stash_tabs": ("account", "tab", "items"),
    "deleted_characters": ("name", "deleted_utc", "save"), "meta": ("key", "value"),
}
UPDATES = ("name", "hash", "state", "applied_utc", "speed_ms")
# The servers' cache of the SQL files they have already hashed; a database has it only once a server that keeps one has started.
UPDATES_VERIFIED = ("name", "path", "size", "mtime_ticks", "hash", "verified_utc")
# The split layout by database: the servers' sql/base/, plus the updates table each database records its SQL files in.
SPLIT = {"main": {**{t: c for t, c in SCHEMA.items() if t != "accounts"}, "account_friends": ("owner", "friend"), "updates": UPDATES},
         "auth": {"accounts": SCHEMA["accounts"], "updates": UPDATES}}
KEYS = {"accounts": {"id": 1}, "account_characters": {"id": 1}, "characters": {"name": 1}, "stashes": {"account": 1},
        "stash_tabs": {"account": 1, "tab": 2}, "meta": {"key": 1}, "account_friends": {"owner": 1, "friend": 2}, "updates": {"name": 1},
        "updates_verified": {"name": 1}}
INTEGERS = {"tab", "speed_ms", "size", "mtime_ticks", "verified_utc"}
# Relational saves layout (2026_11_11_181109_relational_saves.sql and later column updates).
RELATIONAL_ACCOUNT_CHARACTERS = (
    "id", "account_id", "name", "class", "level", "league", "area_id", "created_utc", "last_played_utc",
    "last_town", "portrait", "portrait_frame", "hardcore_death_league", "hardcore_death_utc", "hardcore_death_permanent",
)
RELATIONAL_CHARACTER_CHILDREN = (
    "character_ascendancies", "character_cosmetics", "character_hideout_placements", "character_inventories",
    "character_masteries", "character_module_data", "character_monster_statues", "character_skill_bar",
    "character_skill_cosmetics", "character_tattoo_keystones", "character_tattoos", "character_tutorials",
)
RELATIONAL_STASH_CHILDREN = ("stash_tab_headers", "stash_module_data")
RELATIONAL_ITEM_CHILDREN = (("item_mods", "item"), ("item_skin_transfers", "target"))
RELATIONAL_ACCOUNT_LEAGUE_TABLES = (
    "village_towns", "village_resources", "village_farm_plots", "village_workers", "village_recruits",
    "village_ships", "village_port_quotas", "village_map_devices", "village_reward_items", "village_disenchant_queue",
)
RELATIONAL_BROWSE_ACCOUNT_CHARACTERS = ("id", "account_id", "name", "class", "level", "league", "created_utc", "last_played_utc")
RELATIONAL_BROWSE_CHARACTER_SAVES = ("id", "name", "deleted_utc")
RELATIONAL_LEGACY_TABLES = ("characters", "deleted_characters", "stashes", "stash_tabs")
RELATIONAL_REQUIRED = {
    "account_characters": (RELATIONAL_ACCOUNT_CHARACTERS, {"id": 1}),
    "character_saves": (("id", "name", "deleted_utc", "vitals_character", "vitals_session", "vitals_retired"), {"id": 1}),
    "character_ascendancies": (("save", "family", "ascendancy"), {"save": 1}),
    "stash_saves": (("id", "account"), {"id": 1}),
    "stash_tab_headers": (("stash", "tab"), {"stash": 1, "tab": 2}),
    "items": (("id", "character", "stash", "parent"), {"id": 1}),
    "item_mods": (("item", "ord"), {"item": 1, "ord": 2}),
}
RELATIONAL_KNOWN_MAIN = (
    set(RELATIONAL_REQUIRED)
    | set(RELATIONAL_CHARACTER_CHILDREN)
    | set(RELATIONAL_STASH_CHILDREN)
    | {t for t, _ in RELATIONAL_ITEM_CHILDREN}
    | set(RELATIONAL_ACCOUNT_LEAGUE_TABLES)
    | {"account_characters_json", "account_friends", "characters", "deleted_characters", "stashes", "stash_tabs", "meta", "updates", "updates_verified"}
)
ACCOUNT_FIELDS = {"Id", "Name", "PasswordHash", "PasswordSalt", "CreatedUtc", "ClientDigestHash", "ScionUnlocked"}
CHARACTER_FIELDS = {"Id", "AccountId", "Name", "Class", "Level", "League", "AreaId", "CreatedUtc",
                    "LastPlayedUtc", "LastTown", "Portrait", "HardcoreDeath", "PortraitFrame"}
CLASSES = ("Scion", "Marauder", "Ranger", "Witch", "Duelist", "Templar", "Shadow")
ASCII_FOLD = str.maketrans("ABCDEFGHIJKLMNOPQRSTUVWXYZ", "abcdefghijklmnopqrstuvwxyz")


def require(value, message):
    if not value:
        raise AccountError(message)


def fold(value):
    # Match SQLite's built-in NOCASE, which folds ASCII rather than Unicode.
    return value.translate(ASCII_FOLD)


def physical(path):
    path = Path(os.path.abspath(path))
    for part in (path, *path.parents):
        if part.exists() or part.is_symlink():
            status = part.lstat()
            require(not part.is_symlink() and not getattr(status, "st_file_attributes", 0) & 0x400,
                    "Redirected database/data paths are not supported.")
    return path


def record(raw):
    require(isinstance(raw, str), "An account or save record is not text.")
    require(len(raw) <= 16 * 1024 * 1024, "An account or save record is too large.")
    value = json.loads(raw)
    require(isinstance(value, dict), "An account or save record is not an object.")
    return value


def identity(value):
    require(isinstance(value, str) and str(uuid.UUID(value)) == value, "An account identity is not canonical.")
    return value


def target_name(value, maximum=32):
    require(isinstance(value, str) and re.fullmatch(r"[A-Za-z0-9_-]{3," + str(maximum) + r"}", value),
            "Use 3-" + str(maximum) + " letters, digits, underscores or hyphens for the new name.")
    return value


STASH_PREFIXES = ("guild:", "trade:")


def split_stash_prefix(key):
    fk = fold(key)
    for prefix in STASH_PREFIXES:
        if fk.startswith(prefix):
            return key[:len(prefix)], key[len(prefix):]
    return "", key


def stash_of(key, name):
    _, plain = split_stash_prefix(key)
    return fold(plain) == fold(name) or (fold(plain).startswith(fold(name) + " (") and plain.endswith(")"))


def _is_canonical_guild_id(text):
    if not (1 <= len(text) <= 20):
        return False
    if not all("0" <= ch <= "9" for ch in text):
        return False
    if len(text) > 1 and text[0] == "0":
        return False
    return int(text) <= 18446744073709551615


def is_reserved_server_stash_key(key):
    trimmed = key.rstrip(" ")
    fk = fold(trimmed)
    if fk == "__guilds__" or (fk.startswith("__guilds__ (") and trimmed.endswith(")")):
        return True
    if fk.startswith("guild-hideout:") or fk.startswith("league:"):
        return True
    if fk.startswith("guild:g:"):
        rest = trimmed[len("guild:g:"):]
        if _is_canonical_guild_id(rest):
            return True
        if rest.endswith(")"):
            sp = rest.find(" (")
            if sp > 0 and _is_canonical_guild_id(rest[:sp]):
                return True
    return False


def is_reserved_account_name(name):
    return (
        is_reserved_server_stash_key(name)
        or is_reserved_server_stash_key("guild:" + name)
        or is_reserved_server_stash_key(name + " (x)")
        or is_reserved_server_stash_key("guild:" + name + " (x)")
    )


def stash_target_resolved(key, old, new, is_literal=False):
    if is_literal:
        return new + key[len(old):]
    prefix, plain = split_stash_prefix(key)
    return prefix + new + plain[len(old):]


def split(db):
    return any(r[1] == "auth" for r in db.execute("PRAGMA database_list"))


def open_saves(path, auth=None, write=False):
    """The save database, read-only unless write, with a split layout's auth.db attached as `auth`."""
    mode = "?mode=rw" if write else "?mode=ro"
    db = sqlite3.connect(physical(path).as_uri() + mode, uri=True, timeout=2, isolation_level=None)
    try:
        if auth is not None:
            db.execute("ATTACH DATABASE ? AS auth", (physical(auth).as_uri() + mode,))
    except BaseException:
        db.close()
        raise
    return db


def ident(name):
    return '"' + name.replace('"', '""') + '"'


def table_columns(db, schema, table, cache=None):
    key = (schema, table)
    if cache is not None and key in cache:
        return cache[key]
    cols = list(db.execute('PRAGMA ' + ident(schema) + '.table_info(' + ident(table) + ')'))
    if cache is not None:
        cache[key] = cols
    return cols


def table_xinfo(db, schema, table, cache=None):
    key = (schema, table)
    if cache is not None and key in cache:
        return cache[key]
    cols = list(db.execute('PRAGMA ' + ident(schema) + '.table_xinfo(' + ident(table) + ')'))
    if cache is not None:
        cache[key] = cols
    return cols


def foreign_keys(db, schema, table, cache=None):
    key = (schema, table)
    if cache is not None and key in cache:
        return cache[key]
    fks = list(db.execute('PRAGMA ' + ident(schema) + '.foreign_key_list(' + ident(table) + ')'))
    if cache is not None:
        cache[key] = fks
    return fks


def index_list(db, schema, table, cache=None):
    key = (schema, table)
    if cache is not None and key in cache:
        return cache[key]
    rows = list(db.execute("PRAGMA " + ident(schema) + ".index_list(" + ident(table) + ")"))
    if cache is not None:
        cache[key] = rows
    return rows


def index_info(db, schema, idx_name, cache=None):
    key = (schema, idx_name)
    if cache is not None and key in cache:
        return cache[key]
    rows = list(db.execute("PRAGMA " + ident(schema) + ".index_info(" + ident(idx_name) + ")"))
    if cache is not None:
        cache[key] = rows
    return rows


def index_xinfo(db, schema, idx_name, cache=None):
    key = (schema, idx_name)
    if cache is not None and key in cache:
        return cache[key]
    rows = list(db.execute("PRAGMA " + ident(schema) + ".index_xinfo(" + ident(idx_name) + ")"))
    if cache is not None:
        cache[key] = rows
    return rows


def read_schema_catalog(db, schema):
    tables, relations, table_sql, trigger_tables = set(), set(), {}, set()
    has_triggers_or_views = False
    for obj_type, name, tbl_name, sql in db.execute(
        'SELECT type, name, tbl_name, sql FROM ' + ident(schema) + ".sqlite_master WHERE type IN ('table','view','trigger')"
    ):
        if obj_type in ("trigger", "view"):
            has_triggers_or_views = True
        if obj_type == "trigger" and tbl_name is not None:
            trigger_tables.add(fold(tbl_name))
        if name[:7] == "sqlite_":
            continue
        if obj_type == "table":
            tables.add(name)
            relations.add(name)
            if sql is not None:
                table_sql[name] = sql
        elif obj_type == "view":
            relations.add(name)
    without_rowid, strict_tables, virtual_tables = set(), set(), set()
    for row in db.execute("PRAGMA " + ident(schema) + ".table_list"):
        if row[0] == schema:
            if row[2] == "virtual":
                virtual_tables.add(row[1])
            if row[4] == 1:
                without_rowid.add(row[1])
            if len(row) > 5 and row[5] == 1:
                strict_tables.add(row[1])
    return tables, relations, without_rowid, strict_tables, has_triggers_or_views, table_sql, virtual_tables, trigger_tables


def table_names(db, schema, exclude_sqlite_internal=True):
    sql = ('SELECT name FROM ' + ident(schema)
           + ".sqlite_master WHERE type='table'"
           + (" AND substr(name,1,7) != 'sqlite_'" if exclude_sqlite_internal else ""))
    return {r[0] for r in db.execute(sql)}


def resolve_core_table_schema(schemas, tables, relations, table):
    matches = [(s, n) for s in schemas for n in relations[s] if fold(n) == table]
    require(len(matches) == 1 and matches[0][1] == table and table in tables[matches[0][0]],
            "The account storage layout is not supported.")
    return matches[0][0]


def is_relational(db, main_tables=None, col_cache=None):
    if main_tables is None:
        main_tables = table_names(db, "main", exclude_sqlite_internal=False)
    if "character_saves" not in main_tables or "account_characters" not in main_tables:
        return False
    cols = {r[1] for r in table_columns(db, "main", "account_characters", col_cache)}
    return "character" not in cols and "league" in cols


def unique_indexes_cover(db, table, required_col, surrogate_pk=None, idx_cache=None, idx_info_cache=None):
    for idx in index_list(db, "main", table, idx_cache):
        if idx[2] != 1:
            continue
        idx_cols = [r[2] for r in index_info(db, "main", idx[1], idx_info_cache)]
        if not idx_cols or any(c is None for c in idx_cols):
            return False
        col_set = set(idx_cols)
        if surrogate_pk is not None and col_set == {surrogate_pk}:
            continue
        if required_col not in col_set:
            return False
    return True


def has_text_affinity(declared_type):
    t = fold(declared_type or "")
    if "int" in t:
        return False
    return "char" in t or "clob" in t or "text" in t


def has_integer_or_numeric_affinity(declared_type, is_strict=False):
    t = fold(declared_type or "")
    if is_strict and t == "any":
        return False
    if "int" in t:
        return True
    if "char" in t or "clob" in t or "text" in t:
        return False
    if "blob" in t or not t:
        return False
    if "real" in t or "floa" in t or "doub" in t:
        return False
    return True


def is_safe_child_fks(fks, fk_col, ref_table):
    allowed_del = ("no action", "restrict", "cascade") if fold(ref_table) == "character_saves" else ("no action", "restrict")
    fk_id_counts = {}
    for fk in fks:
        fk_id_counts[fk[0]] = fk_id_counts.get(fk[0], 0) + 1
    for fk in fks:
        if (fk[1] != 0 or fk_id_counts[fk[0]] != 1
                or fold(fk[3]) != fold(fk_col)
                or fold(fk[2]) != fold(ref_table)
                or (fk[4] is not None and fold(fk[4]) != "id")
                or fold(fk[5] or "") not in ("no action", "restrict")
                or fold(fk[6] or "") not in allowed_del):
            return False
    return True


def discover_relational_tables(db, main_tables, is_split, col_cache=None, fk_cache=None, without_rowid=None, idx_cache=None, idx_info_cache=None, strict_tables=None):
    """Classify relational character/stash/item child tables and account+league tables.

    Known tables are always recognized; additional tables are accepted automatically when they have a single
    foreign key to character_saves(id), stash_saves(id) or items(id), are not themselves referenced by another
    table, and have primary/unique keys that remain collision-free on clone. Unrecognized tables are returned
    in `unknown` so callers fail closed for direct writes.
    """
    if idx_cache is None:
        idx_cache = {}
    if without_rowid is None or strict_tables is None:
        tl_rows = db.execute('PRAGMA "main".table_list').fetchall()
        if without_rowid is None:
            without_rowid = {row[1] for row in tl_rows if row[0] == "main" and row[4] == 1}
        if strict_tables is None:
            strict_tables = {row[1] for row in tl_rows if row[0] == "main" and row[5] == 1}
    fks_by_table = {
        t: foreign_keys(db, "main", t, fk_cache)
        for t in main_tables
    }
    referenced_targets = {fk[2] for fks in fks_by_table.values() for fk in fks}
    char_children, stash_children, item_children, account_league, unknown = [], [], [], [], set()

    for t in RELATIONAL_CHARACTER_CHILDREN:
        if t in main_tables:
            col_types = {r[1]: r[2] for r in table_columns(db, "main", t, col_cache)}
            if ("save" in col_types and has_integer_or_numeric_affinity(col_types["save"], t in strict_tables)
                    and is_safe_child_fks(fks_by_table[t], "save", "character_saves")):
                char_children.append((t, "save", None))
            else:
                unknown.add(t)
    for t in RELATIONAL_STASH_CHILDREN:
        if t in main_tables:
            col_types = {r[1]: r[2] for r in table_columns(db, "main", t, col_cache)}
            if ("stash" in col_types and has_integer_or_numeric_affinity(col_types["stash"], t in strict_tables)
                    and is_safe_child_fks(fks_by_table[t], "stash", "stash_saves")):
                stash_children.append((t, "stash", None))
            else:
                unknown.add(t)
    for t, fk_col in RELATIONAL_ITEM_CHILDREN:
        if t in main_tables:
            col_types = {r[1]: r[2] for r in table_columns(db, "main", t, col_cache)}
            if (fk_col in col_types and has_integer_or_numeric_affinity(col_types[fk_col], t in strict_tables)
                    and is_safe_child_fks(fks_by_table[t], fk_col, "items")):
                item_children.append((t, fk_col, None))
            else:
                unknown.add(t)
    for t in RELATIONAL_ACCOUNT_LEAGUE_TABLES:
        if t not in main_tables:
            continue
        info = table_columns(db, "main", t, col_cache)
        col_types = {r[1]: r[2].upper() for r in info}
        pk_cols = [r for r in info if r[5] > 0]
        if col_types.get("account") != "TEXT" or col_types.get("league") != "TEXT" or fks_by_table[t] or t in referenced_targets:
            unknown.add(t)
            continue
        if any(r[1] == "account" for r in pk_cols):
            surrogate_pk = None
        elif (len(pk_cols) == 1 and pk_cols[0][2].upper() == "INTEGER" and t not in without_rowid
              and not any(idx[3] == "pk" for idx in index_list(db, "main", t, idx_cache))):
            surrogate_pk = pk_cols[0][1]
        else:
            unknown.add(t)
            continue
        if unique_indexes_cover(db, t, "account", surrogate_pk, idx_cache, idx_info_cache):
            account_league.append((t, surrogate_pk))
        else:
            unknown.add(t)

    known_main = RELATIONAL_KNOWN_MAIN if is_split else RELATIONAL_KNOWN_MAIN | {"accounts"}
    for t in sorted(main_tables - known_main):
        fks = fks_by_table[t]
        if len(fks) != 1 or t in referenced_targets:
            unknown.add(t)
            continue
        ref_table, from_col, to_col = fks[0][2], fks[0][3], fks[0][4]
        allowed_del = ("no action", "restrict", "cascade") if ref_table == "character_saves" else ("no action", "restrict")
        if (fks[0][1] != 0 or ref_table not in ("character_saves", "stash_saves", "items")
                or to_col not in (None, "id")
                or fold(fks[0][5] or "") not in ("no action", "restrict")
                or fold(fks[0][6] or "") not in allowed_del):
            unknown.add(t)
            continue
        info = table_columns(db, "main", t, col_cache)
        col_types = {r[1]: r[2] for r in info}
        if from_col not in col_types or not has_integer_or_numeric_affinity(col_types[from_col], t in strict_tables):
            unknown.add(t)
            continue
        pk_cols = [r for r in info if r[5] > 0]
        if any(r[1] == from_col for r in pk_cols):
            surrogate_pk = None
        elif (len(pk_cols) == 1 and pk_cols[0][2].upper() == "INTEGER" and t not in without_rowid
              and not any(idx[3] == "pk" for idx in index_list(db, "main", t, idx_cache))):
            surrogate_pk = pk_cols[0][1]
        else:
            unknown.add(t)
            continue
        if not unique_indexes_cover(db, t, from_col, surrogate_pk, idx_cache, idx_info_cache):
            unknown.add(t)
            continue
        entry = (t, from_col, surrogate_pk)
        if ref_table == "character_saves":
            char_children.append(entry)
        elif ref_table == "stash_saves":
            stash_children.append(entry)
        else:
            item_children.append(entry)

    return {
        "char_children": char_children,
        "stash_children": stash_children,
        "item_children": item_children,
        "account_league": account_league,
        "unknown": unknown,
    }


def known_shape(info, table, columns):
    """The table with these table_columns has exactly the given ones, in this order, with the types and key the servers give them."""
    return tuple(r[1] for r in info) == columns and all(
        r[2].upper() == ("INTEGER" if r[1] in INTEGERS else "TEXT") and r[5] == KEYS.get(table, {}).get(r[1], 0) for r in info)


def known_updates_verified(db, schema, tables, col_cache=None, fk_cache=None):
    """The database has no updates_verified, or the servers' own: nothing generated in it, no foreign key."""
    table = "updates_verified"
    return table not in tables or (
        known_shape(table_columns(db, schema, table, col_cache), table, UPDATES_VERIFIED)
        and len(list(db.execute("PRAGMA " + ident(schema) + ".table_xinfo(" + table + ")"))) == len(UPDATES_VERIFIED)
        and not foreign_keys(db, schema, table, fk_cache))


def inspect_auth_schema(db, is_split=None, tables=None, relations=None, has_triggers_or_views=None, col_cache=None, fk_cache=None):
    if is_split is None:
        is_split = split(db)
    auth_schema = "auth" if is_split else "main"
    if tables is not None and relations is not None and has_triggers_or_views is not None:
        auth_tables = tables[auth_schema]
        auth_relations = relations[auth_schema]
        auth_has_tv = has_triggers_or_views[auth_schema]
        main_relations = relations["main"] if is_split else set()
    else:
        auth_tables, auth_relations, _, _, auth_has_tv, _, _, _ = read_schema_catalog(db, auth_schema)
        main_relations = read_schema_catalog(db, "main")[1] if is_split else set()
    require("accounts" in auth_tables,
            "This database has no supported account tables. Use Create account to initialize LocalExile's account store.")
    require(not any(fold(n) == "accounts" and n != "accounts" for n in auth_relations),
            "The account storage layout is not supported.")
    if is_split:
        require(not any(fold(n) == "accounts" for n in main_relations), "The account storage layout is not supported.")
    info = table_columns(db, auth_schema, "accounts", col_cache)
    require(set(SCHEMA["accounts"]) <= {r[1] for r in info}, "The account storage layout is not supported.")
    compatible = (known_shape(info, "accounts", SCHEMA["accounts"])
                  and not foreign_keys(db, auth_schema, "accounts", fk_cache)
                  and not any(fold(fk[2]) == "accounts"
                              for t in auth_tables
                              for fk in foreign_keys(db, auth_schema, t, fk_cache))
                  and known_updates_verified(db, auth_schema, auth_tables, col_cache, fk_cache))
    if is_split:
        compatible &= auth_tables - {"updates_verified"} == {"accounts", "updates"}
        compatible &= known_shape(table_columns(db, "auth", "updates", col_cache), "updates", UPDATES)
        compatible &= not foreign_keys(db, "auth", "updates", fk_cache)
    compatible &= not auth_has_tv
    return bool(compatible)


BUILTIN_COLLATIONS = {"binary", "nocase", "rtrim"}
META_PROBE_ERROR_KEYWORDS = (
    "no such collation", "no query solution", "on conflict", "constraint", "generated",
    "cannot store", "datatype mismatch", "virtual table", "foreign key mismatch",
    "no such table", "no such column", "unknown function", "no such function",
    "wrong number of arguments", "no such module", "may not be modified",
    "cannot insert", "cannot upsert",
)
SQLITE_WHITESPACE = (" ", "\t", "\n", "\r", "\f", "\ufeff")
NUMERIC_TEXT_RE = re.compile(r"\A[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?\Z")
INT_TEXT_RE = re.compile(r"\A([+-]?)([0-9]+)\Z")
SCI_NUM_RE = re.compile(r"\A([+-]?)(?:([0-9]+)(?:\.([0-9]*))?|\.([0-9]+))(?:[eE]([+-]?[0-9]+))?\Z")


def sql_tokens(sql):
    tokens = []
    i, n = 0, len(sql)
    while i < n:
        ch = sql[i]
        if ch in SQLITE_WHITESPACE:
            i += 1
        elif ch == "-" and i + 1 < n and sql[i + 1] == "-":
            i += 2
            while i < n and sql[i] != "\n":
                i += 1
        elif ch == "/" and i + 1 < n and sql[i + 1] == "*":
            end = sql.find("*/", i + 2)
            i = n if end < 0 else end + 2
        elif ch in ("x", "X") and i + 1 < n and sql[i + 1] == "'":
            end = sql.find("'", i + 2)
            val = sql[i + 2:] if end < 0 else sql[i + 2:end]
            i = n if end < 0 else end + 1
            tokens.append(("blob", val))
        elif ch in ("'", '"', "`"):
            quote = ch
            i += 1
            buf = []
            while i < n:
                if sql[i] == quote:
                    if i + 1 < n and sql[i + 1] == quote:
                        buf.append(quote)
                        i += 2
                    else:
                        i += 1
                        break
                else:
                    buf.append(sql[i])
                    i += 1
            tokens.append(("string" if quote == "'" else "quoted", "".join(buf)))
        elif ch == "[":
            end = sql.find("]", i + 1)
            if end < 0:
                tokens.append(("quoted", sql[i + 1:]))
                i = n
            else:
                tokens.append(("quoted", sql[i + 1:end]))
                i = end + 1
        elif (ch.isascii() and ch.isdigit()) or (ch == "." and i + 1 < n and sql[i + 1].isascii() and sql[i + 1].isdigit()):
            start = i
            if ch == "0" and i + 1 < n and sql[i + 1] in ("x", "X"):
                i += 2
                while i < n and sql[i].isascii() and sql[i] in "0123456789abcdefABCDEF":
                    i += 1
            else:
                while i < n and sql[i].isascii() and sql[i].isdigit():
                    i += 1
                if i < n and sql[i] == ".":
                    i += 1
                    while i < n and sql[i].isascii() and sql[i].isdigit():
                        i += 1
                if i < n and sql[i] in ("e", "E"):
                    j = i + 1
                    if j < n and sql[j] in ("+", "-"):
                        j += 1
                    if j < n and sql[j].isascii() and sql[j].isdigit():
                        i = j + 1
                        while i < n and sql[i].isascii() and sql[i].isdigit():
                            i += 1
            tokens.append(("number", sql[start:i]))
        elif (ch.isascii() and (ch.isalpha() or ch == "_")) or ord(ch) >= 0x80:
            start = i
            i += 1
            while i < n and ((sql[i].isascii() and (sql[i].isalnum() or sql[i] in ("_", "$"))) or ord(sql[i]) >= 0x80):
                i += 1
            tokens.append(("word", sql[start:i]))
        else:
            tokens.append(("sym", ch))
            i += 1
    return tokens


def _classify_decimal_number(sign, fv):
    if "." in fv or "e" in fv:
        return "real"
    digits = fv.lstrip("0") or "0"
    if len(digits) > 19:
        return "real"
    iv = int(sign + digits)
    return "int" if -9223372036854775808 <= iv <= 9223372036854775807 else "real"


def _strict_int_from_float(text):
    m = SCI_NUM_RE.match(text)
    if not m:
        return False
    sign, int_part, frac_opt, lead_frac, exp_str = m.groups()
    int_part = int_part or ""
    frac_part = frac_opt if frac_opt is not None else (lead_frac or "")
    raw_digits = int_part + frac_part
    mantissa = raw_digits.lstrip("0")
    if not mantissa:
        # Reject negative zero (-0.0, '-0.0', -0e0); allow +0.0 / 0.0 / 0e0.
        return sign != "-"
    sig = mantissa.rstrip("0")
    trailing = len(mantissa) - len(sig)
    if exp_str is not None:
        exp_sign = -1 if exp_str.startswith("-") else 1
        exp_abs = exp_str.lstrip("+-0") or "0"
        if len(exp_abs) > 9:
            return False
        exp = exp_sign * int(exp_abs)
    else:
        exp = 0
    scale = -len(frac_part) + trailing + exp
    if scale < 0 or len(sig) + scale > 19:
        return False
    iv = int(sign + sig + ("0" * scale))
    if not (-9223372036854775808 < iv < 9223372036854775808):
        return False
    try:
        f = float(text)
    except (ValueError, OverflowError):
        return False
    if not math.isfinite(f) or (f == 0.0 and math.copysign(1.0, f) < 0):
        return False
    return -9223372036854775808.0 < f < 9223372036854775808.0


def _strict_default_compatible(col_type, lit_kind, raw_val, numeric_text):
    ct = fold(col_type)
    if ct == "any":
        return True
    if ct == "text":
        return lit_kind in ("text", "int", "real")
    if ct == "blob":
        return lit_kind == "blob"
    if ct == "real":
        if lit_kind in ("int", "real"):
            return True
        if lit_kind == "text" and raw_val is not None:
            s = raw_val.strip(" \t\n\r\f")
            if not NUMERIC_TEXT_RE.match(s):
                return False
            try:
                return math.isfinite(float(s))
            except (ValueError, OverflowError):
                return False
        return False
    if ct in ("int", "integer"):
        if lit_kind == "int":
            return True
        if lit_kind == "real" and numeric_text is not None:
            return _strict_int_from_float(numeric_text)
        if lit_kind == "text" and raw_val is not None:
            s = raw_val.strip(" \t\n\r\f")
            m = INT_TEXT_RE.match(s)
            if m:
                return _classify_decimal_number(m.group(1), m.group(2)) == "int"
            if NUMERIC_TEXT_RE.match(s):
                return _strict_int_from_float(s)
        return False
    return False


def is_safe_meta_default(dflt, col_type, is_strict, allow_null=False):
    if not isinstance(dflt, str):
        return False
    toks = sql_tokens(dflt)
    while len(toks) >= 2 and toks[0] == ("sym", "(") and toks[-1] == ("sym", ")"):
        depth = 0
        wraps = True
        for kind, val in toks[:-1]:
            if kind == "sym" and val == "(":
                depth += 1
            elif kind == "sym" and val == ")":
                depth -= 1
                if depth == 0:
                    wraps = False
                    break
        if not wraps:
            break
        toks = toks[1:-1]
    if not toks:
        return False
    raw_val = None
    numeric_text = None
    if len(toks) == 1:
        kind, val = toks[0]
        if allow_null and kind == "word" and fold(val) == "null":
            return True
        if kind == "string":
            lit_kind, raw_val = "text", val
        elif kind == "blob":
            lit_kind = "blob"
        elif kind == "word" and fold(val) in ("current_time", "current_date", "current_timestamp"):
            lit_kind = "text"
        elif kind == "number":
            fv = fold(val)
            if fv.startswith("0x"):
                digits = fv[2:].lstrip("0") or "0"
                if len(digits) > 16:
                    return False
                lit_kind = "int"
            else:
                lit_kind = _classify_decimal_number("", fv)
                numeric_text = fv
        else:
            return False
    elif len(toks) == 2 and toks[0] in (("sym", "+"), ("sym", "-")) and toks[1][0] == "number":
        sign = toks[0][1]
        fv = fold(toks[1][1])
        if fv.startswith("0x"):
            digits = fv[2:].lstrip("0") or "0"
            if len(digits) > 16 or (sign == "-" and len(digits) == 16 and digits == "8000000000000000"):
                return False
            lit_kind = "int"
        else:
            lit_kind = _classify_decimal_number(sign, fv)
            numeric_text = sign + fv
    else:
        return False
    if not is_strict:
        return True
    return _strict_default_compatible(col_type, lit_kind, raw_val, numeric_text)


def meta_ddl_flags(sql):
    if not sql:
        return False, False
    tokens = sql_tokens(sql)
    has_custom = False
    has_check = False
    for idx, (kind, val) in enumerate(tokens):
        if kind != "word":
            continue
        fw = fold(val)
        if fw == "collate":
            if idx + 1 >= len(tokens):
                has_custom = True
            else:
                next_kind, next_val = tokens[idx + 1]
                if next_kind not in ("word", "quoted", "string") or fold(next_val) not in BUILTIN_COLLATIONS:
                    has_custom = True
        elif fw == "check":
            has_check = True
    return has_custom, has_check


def _meta_clause_list(tokens):
    lp = next((i for i, t in enumerate(tokens) if t == ("sym", "(")), None)
    if lp is None:
        return None
    depth = 0
    rp = None
    for i in range(lp, len(tokens)):
        if tokens[i] == ("sym", "("):
            depth += 1
        elif tokens[i] == ("sym", ")"):
            depth -= 1
            if depth == 0:
                rp = i
                break
    if rp is None:
        return None
    clauses, cur, depth = [], [], 0
    for tok in tokens[lp + 1:rp]:
        if tok == ("sym", "("):
            depth += 1
            cur.append(tok)
        elif tok == ("sym", ")"):
            depth -= 1
            cur.append(tok)
        elif tok == ("sym", ",") and depth == 0:
            if cur:
                clauses.append(cur)
                cur = []
        else:
            cur.append(tok)
    if cur:
        clauses.append(cur)
    return clauses


def _is_meta_ident_token(tok):
    return tok[0] in ("word", "quoted", "string")


def meta_has_unsafe_replace(sql, key_col, nullable_extra_cols):
    if not sql:
        return False
    tokens = sql_tokens(sql)
    if not any(k == "word" and fold(v) == "replace" for k, v in tokens):
        return False
    clauses = _meta_clause_list(tokens)
    if clauses is None:
        return True
    key_fold = fold(key_col)
    for clause in clauses:
        if not any(k == "word" and fold(v) == "replace" for k, v in clause):
            continue
        i = 0
        if len(clause) >= 2 and clause[0][0] == "word" and fold(clause[0][1]) == "constraint":
            if not _is_meta_ident_token(clause[1]):
                return True
            i = 2
        if i >= len(clause):
            return True
        first_kind, first_val = clause[i]
        fw = fold(first_val) if first_kind == "word" else ""
        if fw in ("primary", "unique", "check", "foreign"):
            # SQLite permits adjacent table constraints with no comma separator.
            while i < len(clause):
                if clause[i][0] == "word" and fold(clause[i][1]) == "constraint":
                    if i + 1 >= len(clause) or not _is_meta_ident_token(clause[i + 1]):
                        return True
                    i += 2
                    if i >= len(clause):
                        return True
                if clause[i][0] != "word":
                    return True
                kw = fold(clause[i][1])
                if kw in ("primary", "unique"):
                    j = i + 1
                    if kw == "primary":
                        if j >= len(clause) or clause[j][0] != "word" or fold(clause[j][1]) != "key":
                            return True
                        j += 1
                    if j >= len(clause) or clause[j] != ("sym", "("):
                        return True
                    depth, end = 0, None
                    for k in range(j, len(clause)):
                        if clause[k] == ("sym", "("):
                            depth += 1
                        elif clause[k] == ("sym", ")"):
                            depth -= 1
                            if depth == 0:
                                end = k
                                break
                    if end is None:
                        return True
                    inner = clause[j + 1:end]
                    single_ok = (
                        bool(inner)
                        and _is_meta_ident_token(inner[0])
                        and not any(t == ("sym", ",") for t in inner)
                    )
                    cf = fold(inner[0][1]) if single_ok else None
                    i = end + 1
                    if i < len(clause) and clause[i][0] == "word" and fold(clause[i][1]) == "on":
                        if (i + 2 >= len(clause)
                                or clause[i + 1][0] != "word"
                                or fold(clause[i + 1][1]) != "conflict"
                                or clause[i + 2][0] != "word"):
                            return True
                        if fold(clause[i + 2][1]) == "replace":
                            if cf is None or (cf != key_fold and cf not in nullable_extra_cols):
                                return True
                        i += 3
                    continue
                return True
            continue
        if not _is_meta_ident_token(clause[0]):
            return True
        col_fold = fold(clause[0][1])
        last_constraint = None
        depth = 0
        idx = 1
        while idx < len(clause):
            tok = clause[idx]
            if tok == ("sym", "("):
                depth += 1
            elif tok == ("sym", ")"):
                depth -= 1
            elif depth == 0 and tok[0] == "word":
                w = fold(tok[1])
                if w == "constraint" and idx + 1 < len(clause) and _is_meta_ident_token(clause[idx + 1]):
                    idx += 1
                elif w in ("primary", "unique", "null", "check", "references", "default", "collate"):
                    last_constraint = w
                elif w == "conflict" and idx + 1 < len(clause) and clause[idx + 1][0] == "word" and fold(clause[idx + 1][1]) == "replace":
                    if last_constraint == "null":
                        pass
                    elif last_constraint in ("primary", "unique"):
                        if col_fold != key_fold and col_fold not in nullable_extra_cols:
                            return True
                    else:
                        return True
                    idx += 1
            idx += 1
    return False


def _is_null_default(dflt):
    if not isinstance(dflt, str):
        return False
    toks = sql_tokens(dflt)
    while len(toks) >= 2 and toks[0] == ("sym", "(") and toks[-1] == ("sym", ")"):
        depth = 0
        wraps = True
        for kind, val in toks[:-1]:
            if kind == "sym" and val == "(":
                depth += 1
            elif kind == "sym" and val == ")":
                depth -= 1
                if depth == 0:
                    wraps = False
                    break
        if not wraps:
            break
        toks = toks[1:-1]
    return len(toks) == 1 and toks[0][0] == "word" and fold(toks[0][1]) == "null"


def meta_has_unique_key(db, meta_table, xcols, key_col, val_col, is_strict, is_without_rowid,
                        idx_cache=None, idx_xinfo_cache=None, meta_sql=""):
    indexes = index_list(db, "main", meta_table, idx_cache)
    has_pk_index = any(idx[3] == "pk" for idx in indexes)
    key_fold, val_fold = fold(key_col), fold(val_col)
    pk_count = sum(1 for r in xcols if r[5] > 0)
    nullable_extra_cols = set()
    for r in xcols:
        name_fold, col_type, notnull, dflt, pk, hidden = fold(r[1]), fold(r[2]), r[3], r[4], r[5], r[6]
        if name_fold == key_fold:
            if pk == 1 and pk_count == 1 and col_type == "integer" and not is_without_rowid and not has_pk_index:
                return False, []
            if is_strict and col_type not in ("text", "any"):
                return False, []
        elif name_fold == val_fold:
            if pk == 1 and pk_count == 1 and col_type == "integer" and not is_without_rowid and not has_pk_index:
                return False, []
            if is_strict and col_type not in ("text", "any"):
                return False, []
        elif hidden in (2, 3):
            return False, []
        elif notnull == 1:
            if not is_safe_meta_default(dflt, col_type, is_strict, allow_null=False):
                return False, []
        else:
            if dflt is not None and not is_safe_meta_default(dflt, col_type, is_strict, allow_null=True):
                return False, []
            if dflt is None or _is_null_default(dflt):
                nullable_extra_cols.add(name_fold)
    if meta_has_unsafe_replace(meta_sql, key_col, nullable_extra_cols):
        return False, []
    found_unique = False
    key_unique_colls = []
    for idx in indexes:
        xinfo = index_xinfo(db, "main", idx[1], idx_xinfo_cache)
        key_entries = [r for r in xinfo if r[5] == 1]
        if any(fold(r[4] or "") not in BUILTIN_COLLATIONS for r in key_entries):
            return False, []
        if idx[2] == 1:
            single_col = (key_entries[0][2] if len(key_entries) == 1 and key_entries[0][2] is not None else None)
            single_fold = fold(single_col) if single_col is not None else None
            if single_fold == key_fold:
                if idx[4] != 0:
                    return False, []
                found_unique = True
                key_unique_colls.append(fold(key_entries[0][4] or ""))
            elif (idx[3] == "pk" and idx[4] == 0
                  and key_entries
                  and all(ke[2] is not None and fold(ke[2]) in (key_fold, val_fold) for ke in key_entries)):
                continue
            elif (idx[4] == 0 and idx[3] in ("u", "c") and single_fold is not None and single_fold in nullable_extra_cols):
                continue
            else:
                return False, []
    if len(set(key_unique_colls)) > 1:
        return False, []
    return found_unique, key_unique_colls


def read_meta_markers(db, main_tables, main_relations, col_cache=None, include_relational=False,
                      idx_cache=None, fk_cache=None, without_rowid=None, strict_tables=None,
                      idx_xinfo_cache=None, xcol_cache=None, table_sql_map=None,
                      virtual_tables=None, trigger_tables=None):
    """Read migration markers from main.meta without decoding arbitrary values.

    Returns (accounts_imported, relational_saves, meta_unreadable, rel_ambiguous, meta_init_ok).
    A marker is satisfied iff SQLite finds exactly one matching row and its value storage class is 'text'.
    Ambiguous relational_saves is reported separately so direct writes stay disabled even when legacy tables
    are empty, while registration remains available when accounts_imported is valid.
    meta_init_ok reflects SetMeta compatibility on unimported stores (outgoing FKs, triggers, custom CHECK/index
    collations, unique key, extra NOT NULL/generated columns, and EXPLAIN upsert probe); already-imported valid
    markers keep registration enabled per docs/runtime-contract.md.
    """
    matches = [n for n in main_relations if fold(n) == "meta"]
    if not matches:
        return False, False, False, False, True
    if len(matches) != 1 or matches[0] not in main_tables:
        return False, False, True, False, False
    meta_table = matches[0]
    if virtual_tables is not None and meta_table in virtual_tables:
        return False, False, True, False, False
    meta_has_fk = bool(foreign_keys(db, "main", meta_table, fk_cache))
    meta_has_trigger = trigger_tables is not None and fold(meta_table) in trigger_tables
    cols = table_columns(db, "main", meta_table, col_cache)
    key_cols = [r[1] for r in cols if fold(r[1]) == "key"]
    val_cols = [r[1] for r in cols if fold(r[1]) == "value"]
    if len(key_cols) != 1 or len(val_cols) != 1:
        return False, False, True, False, False
    key_col, val_col = key_cols[0], val_cols[0]
    if table_sql_map is not None:
        meta_sql = table_sql_map.get(meta_table, "")
    else:
        sql_row = db.execute("SELECT sql FROM main.sqlite_master WHERE type='table' AND name=?", (meta_table,)).fetchone()
        meta_sql = sql_row[0] if sql_row is not None and isinstance(sql_row[0], str) else ""
    meta_has_custom_coll, meta_has_check = meta_ddl_flags(meta_sql)
    is_wr = without_rowid is not None and meta_table in without_rowid
    is_strict = strict_tables is not None and meta_table in strict_tables
    xcols = table_xinfo(db, "main", meta_table, xcol_cache)
    meta_unique_ok, key_unique_colls = meta_has_unique_key(
        db, meta_table, xcols, key_col, val_col, is_strict, is_wr, idx_cache, idx_xinfo_cache, meta_sql=meta_sql
    )
    meta_init_ok = (not meta_has_fk) and (not meta_has_trigger) and (not meta_has_custom_coll) and (not meta_has_check) and meta_unique_ok
    t_sql, k_sql, v_sql = ident(meta_table), ident(key_col), ident(val_col)
    sql = (
        f"SELECT "
        f"(SELECT COUNT(*) FROM main.{t_sql} WHERE {k_sql} = 'accounts_imported'), "
        f"(SELECT typeof({v_sql}) FROM main.{t_sql} WHERE {k_sql} = 'accounts_imported' LIMIT 1), "
        f"(SELECT COUNT(*) FROM main.{t_sql} WHERE {k_sql} = 'relational_saves'), "
        f"(SELECT typeof({v_sql}) FROM main.{t_sql} WHERE {k_sql} = 'relational_saves' LIMIT 1)"
        if include_relational
        else
        f"SELECT "
        f"(SELECT COUNT(*) FROM main.{t_sql} WHERE {k_sql} = 'accounts_imported'), "
        f"(SELECT typeof({v_sql}) FROM main.{t_sql} WHERE {k_sql} = 'accounts_imported' LIMIT 1)"
    )
    try:
        row = db.execute(sql).fetchone()
    except sqlite3.OperationalError as err:
        msg = str(err).lower()
        if "no such collation" in msg or "no query solution" in msg:
            return False, False, True, False, False
        raise
    if row[0] > 1:
        return False, False, True, False, False
    if meta_init_ok:
        try:
            eq_rows = db.execute(f"EXPLAIN SELECT {k_sql} = '' FROM main.{t_sql}").fetchall()
            col_colls = {
                fold(str(r[5]).split("-", 1)[0])
                for r in eq_rows
                if r[1] == "Eq" and isinstance(r[5], str)
            }
            if len(col_colls) != 1:
                meta_init_ok = False
            else:
                col_coll = next(iter(col_colls))
                if col_coll not in BUILTIN_COLLATIONS or any(c != col_coll for c in key_unique_colls):
                    meta_init_ok = False
            if meta_init_ok:
                db.execute(
                    f"EXPLAIN INSERT INTO main.{t_sql}({k_sql},{v_sql}) VALUES('','') "
                    f"ON CONFLICT({k_sql}) DO UPDATE SET {v_sql}=excluded.{v_sql}"
                ).fetchall()
        except sqlite3.Error as err:
            msg = str(err).lower()
            err_code = getattr(err, "sqlite_errorcode", None)
            primary_code = (err_code & 0xFF) if isinstance(err_code, int) else None
            if primary_code == 1 or any(k in msg for k in META_PROBE_ERROR_KEYWORDS):
                meta_init_ok = False
            else:
                raise
    imported = row[0] == 1 and row[1] == "text"
    rel_ambiguous = include_relational and row[2] > 1
    rel_saves = include_relational and row[2] == 1 and row[3] == "text"
    return imported, rel_saves, False, rel_ambiguous, meta_init_ok


def can_register_accounts(db, accounts, writable, schema_info=None):
    if writable:
        return True
    if schema_info is not None:
        if not schema_info["auth_compatible"] or schema_info.get("meta_unreadable"):
            return False
        if schema_info.get("accounts_imported") is not None:
            if schema_info["accounts_imported"]:
                return True
            return (not accounts) and bool(schema_info.get("meta_init_ok", False))
        main_tables = schema_info["tables"]["main"]
        main_relations = schema_info["relations"]["main"]
        col_cache = schema_info["col_cache"]
        xcol_cache = schema_info.get("xcol_cache")
        fk_cache = schema_info.get("fk_cache")
        idx_cache = schema_info.get("idx_cache")
        idx_xinfo_cache = schema_info.get("idx_xinfo_cache")
        without_rowid_main = schema_info.get("without_rowid", {}).get("main")
        strict_main = schema_info.get("strict_tables", {}).get("main")
        table_sql_main = schema_info.get("table_sql", {}).get("main")
        virtual_main = schema_info.get("virtual_tables", {}).get("main")
        trigger_main = schema_info.get("trigger_tables", {}).get("main")
        rel_flag = schema_info["is_relational"]
    else:
        if not inspect_auth_schema(db):
            return False
        main_tables, main_relations, without_rowid_main, strict_main, _, table_sql_main, virtual_main, trigger_main = read_schema_catalog(db, "main")
        col_cache = None
        xcol_cache = None
        fk_cache = None
        idx_cache = None
        idx_xinfo_cache = None
        rel_flag = is_relational(db, main_tables, col_cache)
    imported, _, meta_unreadable, _, meta_init_ok = read_meta_markers(
        db, main_tables, main_relations, col_cache, include_relational=rel_flag,
        idx_cache=idx_cache, fk_cache=fk_cache, without_rowid=without_rowid_main,
        strict_tables=strict_main, idx_xinfo_cache=idx_xinfo_cache,
        xcol_cache=xcol_cache, table_sql_map=table_sql_main,
        virtual_tables=virtual_main, trigger_tables=trigger_main,
    )
    if meta_unreadable:
        return False
    return imported or ((not accounts) and meta_init_ok)


def _inspect_schema(db, check_import=True):
    is_split = split(db)
    schemas = ("main", "auth") if is_split else ("main",)
    tables, relations, without_rowid, strict_tables, has_tv, table_sql, virtual_tables, trigger_tables = {}, {}, {}, {}, {}, {}, {}, {}
    for schema in schemas:
        t, r, wr, st, tv, tsql, vt, tt = read_schema_catalog(db, schema)
        tables[schema] = t
        relations[schema] = r
        without_rowid[schema] = wr
        strict_tables[schema] = st
        has_tv[schema] = tv
        table_sql[schema] = tsql
        virtual_tables[schema] = vt
        trigger_tables[schema] = tt
    col_cache, xcol_cache, fk_cache, idx_cache, idx_info_cache, idx_xinfo_cache = {}, {}, {}, {}, {}, {}
    all_tables = set().union(*tables.values())
    if is_relational(db, tables["main"], col_cache):
        require({"accounts", "account_characters", "character_saves"} <= all_tables,
                "This database has no supported account tables. Use Create account to initialize LocalExile's account store.")
        auth_compatible = inspect_auth_schema(db, is_split, tables, relations, has_tv, col_cache, fk_cache)
        compatible = auth_compatible
        core_schemas = {t: resolve_core_table_schema(schemas, tables, relations, t)
                        for t in ("accounts", "account_characters", "character_saves")}
        rel_layout = discover_relational_tables(db, tables["main"], is_split, col_cache, fk_cache, without_rowid["main"], idx_cache, idx_info_cache, strict_tables["main"])
        compatible &= not rel_layout["unknown"]
        # Reject any unexpected FK targeting accounts (stock schema has none).
        for schema in schemas:
            for t in tables[schema]:
                if any(fold(fk[2]) == "accounts" for fk in foreign_keys(db, schema, t, fk_cache)):
                    compatible = False
        # In a single database inspect_auth_schema has checked it.
        if is_split:
            compatible &= known_updates_verified(db, "main", tables["main"], col_cache, fk_cache)
        allowed_item_fks = {("character", "character_saves", "id"), ("stash", "stash_saves", "id"), ("parent", "items", "id")}
        for table, (required_cols, pk_map) in RELATIONAL_REQUIRED.items():
            if table not in tables["main"]:
                require(table not in ("account_characters", "character_saves"), "The account storage layout is not supported.")
                compatible = False
                continue
            info = table_columns(db, "main", table, col_cache)
            cols = tuple(r[1] for r in info)
            if table == "account_characters":
                require(set(RELATIONAL_BROWSE_ACCOUNT_CHARACTERS) <= set(cols), "The account storage layout is not supported.")
            elif table == "character_saves":
                require(set(RELATIONAL_BROWSE_CHARACTER_SAVES) <= set(cols), "The account storage layout is not supported.")
            compatible &= set(required_cols) <= set(cols)
            compatible &= all(r[5] == pk_map.get(r[1], 0) for r in info if r[1] in pk_map or r[5] != 0)
            if table in ("character_saves", "stash_saves", "items"):
                compatible &= (
                    table not in without_rowid["main"]
                    and any(r[1] == "id" and fold(r[2]) == "integer" and r[5] == 1 for r in info)
                    and not any(idx[3] == "pk" for idx in index_list(db, "main", table, idx_cache))
                )
            col_types = {r[1]: r[2] for r in info}
            if table == "account_characters":
                compatible &= all(has_text_affinity(col_types.get(c, "")) for c in ("id", "account_id", "name"))
            elif table == "character_saves":
                compatible &= has_text_affinity(col_types.get("name", ""))
            elif table == "stash_saves":
                compatible &= has_text_affinity(col_types.get("account", ""))
            if table in ("character_saves", "stash_saves", "account_characters"):
                compatible &= not foreign_keys(db, "main", table, fk_cache)
            elif table == "items":
                items_strict = table in strict_tables["main"]
                for owner_col in ("character", "stash", "parent"):
                    if owner_col in col_types and not has_integer_or_numeric_affinity(col_types[owner_col], items_strict):
                        compatible = False
                item_fks = foreign_keys(db, "main", table, fk_cache)
                fk_id_counts = {}
                for fk in item_fks:
                    fk_id_counts[fk[0]] = fk_id_counts.get(fk[0], 0) + 1
                for fk in item_fks:
                    target = (fold(fk[3]), fold(fk[2]), fold(fk[4]) if fk[4] is not None else "id")
                    if (fk[1] != 0 or fk_id_counts[fk[0]] != 1
                            or target not in allowed_item_fks
                            or fold(fk[5] or "") != "no action"
                            or fold(fk[6] or "") not in ("no action", "restrict")):
                        compatible = False
        for known_no_fk in ("account_friends", "updates", "account_characters_json", "characters", "deleted_characters", "stashes", "stash_tabs"):
            if known_no_fk in tables["main"]:
                compatible &= not foreign_keys(db, "main", known_no_fk, fk_cache)
        if "account_friends" in tables["main"]:
            af_types = {r[1]: r[2] for r in table_columns(db, "main", "account_friends", col_cache)}
            compatible &= all(has_text_affinity(af_types.get(c, "")) for c in ("owner", "friend"))
        for schema in schemas:
            compatible &= not has_tv[schema]
        accounts_imported = None
        meta_unreadable = False
        rel_ambiguous = False
        meta_init_ok = True
        if check_import:
            accounts_imported, relational_saves, meta_unreadable, rel_ambiguous, meta_init_ok = read_meta_markers(
                db, tables["main"], relations["main"], col_cache, include_relational=True,
                idx_cache=idx_cache, fk_cache=fk_cache, without_rowid=without_rowid["main"],
                strict_tables=strict_tables["main"], idx_xinfo_cache=idx_xinfo_cache,
                xcol_cache=xcol_cache, table_sql_map=table_sql["main"],
                virtual_tables=virtual_tables["main"], trigger_tables=trigger_tables["main"],
            )
            has_legacy_rows = (not meta_unreadable) and (not rel_ambiguous) and (not relational_saves) and any(
                table in tables["main"] and db.execute('SELECT 1 FROM main."' + table + '" LIMIT 1').fetchone() is not None
                for table in RELATIONAL_LEGACY_TABLES
            )
            compatible &= (not meta_unreadable) and (not rel_ambiguous) and meta_init_ok and accounts_imported and (relational_saves or not has_legacy_rows)
        info_out = {"is_split": is_split, "schemas": schemas, "tables": tables, "relations": relations,
                    "without_rowid": without_rowid, "strict_tables": strict_tables, "table_sql": table_sql,
                    "virtual_tables": virtual_tables, "trigger_tables": trigger_tables,
                    "has_triggers_or_views": has_tv, "col_cache": col_cache, "xcol_cache": xcol_cache,
                    "fk_cache": fk_cache, "idx_cache": idx_cache, "idx_info_cache": idx_info_cache,
                    "idx_xinfo_cache": idx_xinfo_cache, "core_schemas": core_schemas, "is_relational": True,
                    "rel_layout": rel_layout, "auth_compatible": bool(auth_compatible),
                    "accounts_imported": accounts_imported, "meta_unreadable": meta_unreadable,
                    "rel_ambiguous": rel_ambiguous, "meta_init_ok": meta_init_ok}
        return bool(compatible), info_out

    layout = SPLIT if is_split else {"main": SCHEMA}
    require({"accounts", "account_characters", "characters"} <= all_tables,
            "This database has no supported account tables. Use Create account to initialize LocalExile's account store.")
    # Unqualified names must find the accounts in auth.db: the characters database has none of its own.
    require("auth" not in layout or ("accounts" in tables["auth"] and not any(fold(n) == "accounts" for n in relations["main"])),
            "The account storage layout is not supported.")
    core_schemas = {t: resolve_core_table_schema(schemas, tables, relations, t)
                    for t in ("accounts", "account_characters", "characters")}
    if "auth" in layout:
        require(core_schemas["accounts"] == "auth", "The account storage layout is not supported.")
    optional = {"updates_verified"} if is_split else set()
    updates_verified_ok = {s: known_updates_verified(db, s, tables[s], col_cache, fk_cache) for s in schemas}
    compatible = all(tables[schema] - optional == set(expected) for schema, expected in layout.items())
    compatible &= all(updates_verified_ok.values())
    for schema, expected_tables in layout.items():
        for table, expected in expected_tables.items():
            if table not in tables[schema]:
                compatible = False
                if table in ("account_characters", "characters"):
                    actual_info = table_columns(db, core_schemas[table], table, col_cache)
                    require(set(expected) <= {r[1] for r in actual_info}, "The account storage layout is not supported.")
                continue
            info = table_columns(db, schema, table, col_cache)
            if table in ("accounts", "account_characters", "characters"):
                require(set(expected) <= {r[1] for r in info}, "The account storage layout is not supported.")
            compatible &= known_shape(info, table, expected)
            if table == "stash_tabs":
                compatible &= all(r[6] == 0 for r in table_xinfo(db, schema, table, xcol_cache))
            if table in ("accounts", "account_characters", "characters", "deleted_characters", "stashes", "stash_tabs", "account_friends", "updates"):
                compatible &= not foreign_keys(db, schema, table, fk_cache)
        compatible &= not has_tv[schema]
    auth_schema = "auth" if is_split else "main"
    auth_has_incoming_fk = False
    # Reject any unexpected FK targeting accounts across all tables (stock schema has none).
    for schema in schemas:
        for t in tables[schema]:
            if any(fold(fk[2]) == "accounts" for fk in foreign_keys(db, schema, t, fk_cache)):
                compatible = False
                if schema == auth_schema:
                    auth_has_incoming_fk = True
    auth_compatible = bool(compatible) or (
        "accounts" in tables[auth_schema]
        and known_shape(table_columns(db, auth_schema, "accounts", col_cache), "accounts", SCHEMA["accounts"])
        and not foreign_keys(db, auth_schema, "accounts", fk_cache)
        and not auth_has_incoming_fk
        and updates_verified_ok[auth_schema]
        and (not is_split or (
            tables["auth"] - {"updates_verified"} == {"accounts", "updates"}
            and known_shape(table_columns(db, "auth", "updates", col_cache), "updates", UPDATES)
            and not foreign_keys(db, "auth", "updates", fk_cache)
        ))
        and not has_tv[auth_schema]
    )
    imported, _, meta_unreadable, _, meta_init_ok = read_meta_markers(
        db, tables["main"], relations["main"], col_cache, include_relational=False,
        idx_cache=idx_cache, fk_cache=fk_cache, without_rowid=without_rowid["main"],
        strict_tables=strict_tables["main"], idx_xinfo_cache=idx_xinfo_cache,
        xcol_cache=xcol_cache, table_sql_map=table_sql["main"],
        virtual_tables=virtual_tables["main"], trigger_tables=trigger_tables["main"],
    )
    if check_import:
        compatible &= (not meta_unreadable) and meta_init_ok and imported
    info_out = {"is_split": is_split, "schemas": schemas, "tables": tables, "relations": relations,
                "without_rowid": without_rowid, "strict_tables": strict_tables, "table_sql": table_sql,
                "virtual_tables": virtual_tables, "trigger_tables": trigger_tables,
                "has_triggers_or_views": has_tv, "col_cache": col_cache, "xcol_cache": xcol_cache,
                "fk_cache": fk_cache, "idx_cache": idx_cache, "idx_info_cache": idx_info_cache,
                "idx_xinfo_cache": idx_xinfo_cache, "core_schemas": core_schemas, "is_relational": False,
                "rel_layout": None, "auth_compatible": bool(auth_compatible),
                "accounts_imported": imported, "meta_unreadable": meta_unreadable,
                "rel_ambiguous": False, "meta_init_ok": meta_init_ok}
    return bool(compatible), info_out


def inspect_schema(db, check_import=True):
    return _inspect_schema(db, check_import)[0]


def _delim_prefixes(text, valid_lengths):
    if not text.endswith(")"):
        return
    max_len = len(text) - 2
    for length in valid_lengths:
        if 0 <= length < max_len and text[length:length + 2] == " (":
            yield text[:length]


def _column_collation(table_sql, col_name):
    if not table_sql:
        return None
    clauses = _meta_clause_list(sql_tokens(table_sql))
    if clauses is None:
        return None
    target = fold(col_name)
    for clause in clauses:
        if not clause or not _is_meta_ident_token(clause[0]):
            continue
        first = fold(clause[0][1])
        if first in ("constraint", "primary", "unique", "check", "foreign"):
            continue
        if first != target:
            continue
        depth = 0
        coll = "binary"
        idx = 1
        while idx < len(clause):
            tok = clause[idx]
            if tok == ("sym", "("):
                depth += 1
            elif tok == ("sym", ")"):
                depth -= 1
            elif depth == 0 and tok[0] == "word" and fold(tok[1]) == "collate":
                if idx + 1 < len(clause) and _is_meta_ident_token(clause[idx + 1]):
                    coll = fold(clause[idx + 1][1])
                    idx += 1
            idx += 1
        return coll if coll in ("binary", "rtrim", "nocase") else None
    return None


def _collation_norm_key(collation, text):
    if collation == "binary":
        return text
    if collation == "rtrim":
        return text.rstrip(" ")
    if collation == "nocase":
        if "\x00" in text:
            return (fold(text.split("\x00", 1)[0]), len(text.encode("utf-8")))
        return (fold(text), -1)
    return None


def _chunks(seq, size=500):
    for i in range(0, len(seq), size):
        yield seq[i:i + size]


def resolve_stash_owner(key, by_name, valid_lengths=None):
    if is_reserved_server_stash_key(key):
        return None, False
    if valid_lengths is None:
        valid_lengths = frozenset(len(k) for k in by_name)
    matches = {}
    if len(key) in valid_lengths:
        acct = by_name.get(fold(key))
        if acct is not None:
            matches[acct["id"]] = (acct, True)
    for c in _delim_prefixes(key, valid_lengths):
        acct = by_name.get(fold(c))
        if acct is not None:
            matches[acct["id"]] = (acct, True)
    prefix, plain = split_stash_prefix(key)
    if prefix:
        if len(plain) in valid_lengths:
            acct = by_name.get(fold(plain))
            if acct is not None:
                matches[acct["id"]] = (acct, False)
        for c in _delim_prefixes(plain, valid_lengths):
            acct = by_name.get(fold(c))
            if acct is not None:
                matches[acct["id"]] = (acct, False)
    require(len(matches) <= 1, "A stash key has ambiguous account ownership.")
    if not matches:
        return None, False
    return next(iter(matches.values()))


def _build_trimmed_account_map(accounts):
    trimmed = {}
    for a in accounts:
        trimmed.setdefault(fold(a["name"].rstrip(" ")), []).append(a["name"])
    return trimmed


def _collation_matches(db, table, probe_key, existing_key):
    return db.execute(
        f'SELECT 1 FROM "main".{ident(table)} WHERE account=? AND account COLLATE BINARY=? LIMIT 1',
        (probe_key, existing_key),
    ).fetchone() is not None


def _write_canonical(buf, value):
    if value is None:
        buf.extend(b"N")
    elif isinstance(value, bool):
        buf.extend(b"I1;" if value else b"I0;")
    elif isinstance(value, int):
        buf.extend(b"I")
        buf.extend(str(value).encode("ascii"))
        buf.extend(b";")
    elif isinstance(value, float):
        buf.extend(b"F")
        hex_bits = "7ff8000000000000" if math.isnan(value) else struct.pack(">d", value).hex()
        buf.extend(hex_bits.encode("ascii"))
        buf.extend(b";")
    elif isinstance(value, (bytes, bytearray, memoryview)):
        raw = bytes(value)
        buf.extend(b"B")
        buf.extend(str(len(raw)).encode("ascii"))
        buf.extend(b":")
        buf.extend(raw)
    elif isinstance(value, str):
        raw = value.encode("utf-8")
        buf.extend(b"S")
        buf.extend(str(len(raw)).encode("ascii"))
        buf.extend(b":")
        buf.extend(raw)
    elif isinstance(value, list):
        buf.extend(b"L")
        buf.extend(str(len(value)).encode("ascii"))
        buf.extend(b":")
        for item in value:
            _write_canonical(buf, item)
    elif isinstance(value, dict):
        items = sorted(((k.encode("utf-8"), v) for k, v in value.items()), key=lambda pair: pair[0])
        buf.extend(b"D")
        buf.extend(str(len(items)).encode("ascii"))
        buf.extend(b":")
        for kb, v in items:
            buf.extend(b"S")
            buf.extend(str(len(kb)).encode("ascii"))
            buf.extend(b":")
            buf.extend(kb)
            _write_canonical(buf, v)
    else:
        raw = str(value).encode("utf-8")
        buf.extend(b"S")
        buf.extend(str(len(raw)).encode("ascii"))
        buf.extend(b":")
        buf.extend(raw)


def _canonical_bytes(value):
    buf = bytearray()
    _write_canonical(buf, value)
    return bytes(buf)


def _hash_canonical(value):
    return hashlib.sha256(_canonical_bytes(value)).hexdigest()


def has_rtrim_owner_alias(db, table, key, by_name, by_name_trimmed, probe_cache, exclude_name=None, valid_lengths=None):
    cache_key = (key, exclude_name)
    cached = probe_cache.get(cache_key)
    if cached is not None:
        return cached
    if valid_lengths is None:
        valid_lengths = frozenset(len(k) for k in by_name)
    exclude_fold = fold(exclude_name) if exclude_name is not None else None
    key_trimmed = key.rstrip(" ")
    key_trimmed_fold = fold(key_trimmed)
    prefix, plain = split_stash_prefix(key)
    trimmed_plain = plain.rstrip(" ")
    probe_keys = set()

    def add_probe(candidate_key):
        if candidate_key != key and fold(candidate_key.rstrip(" ")) == key_trimmed_fold:
            probe_keys.add(candidate_key)

    for acct_name in by_name_trimmed.get(key_trimmed_fold, ()):
        if exclude_fold is not None and fold(acct_name) == exclude_fold:
            continue
        add_probe(acct_name)
    if key_trimmed != key:
        for base in _delim_prefixes(key_trimmed, valid_lengths):
            bf = fold(base)
            comp = by_name.get(bf)
            if comp is not None and (exclude_fold is None or bf != exclude_fold):
                add_probe(comp["name"] + key_trimmed[len(base):])
    if prefix:
        canon_prefix = fold(prefix)
        tp_fold = fold(trimmed_plain)
        for acct_name in by_name_trimmed.get(tp_fold, ()):
            if exclude_fold is not None and fold(acct_name) == exclude_fold:
                continue
            add_probe(canon_prefix + acct_name)
        if trimmed_plain != plain:
            for base in _delim_prefixes(trimmed_plain, valid_lengths):
                bf = fold(base)
                comp = by_name.get(bf)
                if comp is not None and (exclude_fold is None or bf != exclude_fold):
                    add_probe(canon_prefix + comp["name"] + trimmed_plain[len(base):])
    result = any(_collation_matches(db, table, pk, key) for pk in probe_keys)
    probe_cache[cache_key] = result
    return result


def has_rtrim_village_alias(db, table, acct_name, by_name_trimmed, probe_cache, exclude_name=None):
    cache_key = (acct_name, exclude_name)
    cached = probe_cache.get(cache_key)
    if cached is not None:
        return cached
    trimmed = acct_name.rstrip(" ")
    key_tf = fold(trimmed)
    exclude_fold = fold(exclude_name) if exclude_name is not None else None
    probe_keys = set()
    for known_name in by_name_trimmed.get(key_tf, ()):
        if exclude_fold is not None and fold(known_name) == exclude_fold:
            continue
        if known_name != acct_name and fold(known_name.rstrip(" ")) == key_tf:
            probe_keys.add(known_name)
    result = any(_collation_matches(db, table, pk, acct_name) for pk in probe_keys)
    probe_cache[cache_key] = result
    return result


def _has_group_owner_conflict(db, table_a, owners_a, table_b, owners_b, collation_a=None):
    if collation_a is not None:
        norm_a = {}
        for k, o in owners_a.items():
            nk = _collation_norm_key(collation_a, k)
            if nk in norm_a and norm_a[nk] != o:
                return True
            norm_a[nk] = o
        if table_a == table_b and owners_a is owners_b:
            return False
        for k, o in owners_b.items():
            nk = _collation_norm_key(collation_a, k)
            if nk in norm_a and norm_a[nk] != o:
                return True
        return False
    buckets_a = {}
    for k, o in owners_a.items():
        buckets_a.setdefault(fold(k.rstrip(" ")), []).append((k, o))
    if table_a == table_b and owners_a is owners_b:
        for entries in buckets_a.values():
            if len(entries) < 2:
                continue
            if len({o for _, o in entries}) < 2:
                continue
            for i, (k1, o1) in enumerate(entries):
                for k2, o2 in entries[i + 1:]:
                    if o1 != o2 and _collation_matches(db, table_a, k1, k2):
                        return True
        return False
    buckets_b = {}
    for k, o in owners_b.items():
        buckets_b.setdefault(fold(k.rstrip(" ")), []).append((k, o))
    for g, entries_a in buckets_a.items():
        entries_b = buckets_b.get(g)
        if not entries_b:
            continue
        for k1, o1 in entries_a:
            for k2, o2 in entries_b:
                if o1 != o2 and (o1 is not None or o2 is not None):
                    if _collation_matches(db, table_b, k1, k2):
                        return True
    return False


def snapshot_relational(db, accounts, owners, by_name, writable, schema_info=None):
    if schema_info is not None:
        tables = schema_info["tables"]["main"]
        layout = schema_info["rel_layout"]
        col_cache = schema_info["col_cache"]
        main_table_sql = schema_info.get("table_sql", {}).get("main", {})
    else:
        tables, _, _, _, _, main_table_sql, _, _ = read_schema_catalog(db, "main")
        col_cache = {}
        layout = discover_relational_tables(db, tables, split(db), col_cache)
    has_asc = "character_ascendancies" in tables
    if has_asc:
        asc_cols = {r[1] for r in table_columns(db, "main", "character_ascendancies", col_cache)}
        require({"save", "family", "ascendancy"} <= asc_cols, "The account storage layout is not supported.")
    has_items = "items" in tables
    if has_items:
        item_cols = {r[1] for r in table_columns(db, "main", "items", col_cache)}
        require({"character"} <= item_cols, "The account storage layout is not supported.")
    has_stash_saves = "stash_saves" in tables
    has_headers = has_stash_saves and "stash_tab_headers" in tables
    if has_stash_saves:
        ss_cols = {r[1] for r in table_columns(db, "main", "stash_saves", col_cache)}
        require({"id", "account"} <= ss_cols, "The account storage layout is not supported.")
    if has_headers:
        sh_cols = {r[1] for r in table_columns(db, "main", "stash_tab_headers", col_cache)}
        require({"stash", "tab"} <= sh_cols, "The account storage layout is not supported.")
    chars = [dict(r) for r in db.execute('SELECT * FROM "main"."account_characters" ORDER BY created_utc,id LIMIT 48001')]
    require(len(chars) <= 48000, "Too many characters for this version of the account manager.")
    save_owners = {}
    for ch in chars:
        ch["_raw_row"] = dict(ch)
        require(all(isinstance(ch[k], str) for k in ("id", "account_id", "name", "league", "created_utc", "last_played_utc")),
                "An account or save record is not text.")
        if "area_id" in ch:
            require(isinstance(ch["area_id"], str), "An account or save record is not text.")
        for col in ("last_town", "hardcore_death_league", "hardcore_death_utc"):
            if col in ch and ch[col] is not None:
                require(isinstance(ch[col], str), "An account or save record is not text.")
        identity(ch["id"])
        require(ch["account_id"] in owners, "A character points to an account that is missing.")
        ch["data"] = {
            "Id": ch["id"], "AccountId": ch["account_id"], "Name": ch["name"], "Class": ch["class"],
            "Level": ch["level"], "League": ch["league"], "AreaId": ch.get("area_id", ""), "CreatedUtc": ch["created_utc"],
            "LastPlayedUtc": ch["last_played_utc"], "LastTown": ch.get("last_town"), "Portrait": ch.get("portrait", 0),
            "PortraitFrame": ch.get("portrait_frame", 0),
        }
        save_rows_decl = db.execute('SELECT * FROM "main"."character_saves" WHERE name=? AND deleted_utc IS NULL LIMIT 2', (ch["name"],)).fetchall()
        save_rows_nocase = db.execute('SELECT id FROM "main"."character_saves" WHERE name=? COLLATE NOCASE AND deleted_utc IS NULL LIMIT 2', (ch["name"],)).fetchall()
        require(len(save_rows_nocase) <= 1 and len(save_rows_decl) <= 1, "Multiple active character saves match the same character name.")
        decl_row = save_rows_decl[0] if save_rows_decl else None
        nocase_row = save_rows_nocase[0] if save_rows_nocase else None
        decl_id = None
        if decl_row is not None:
            did = decl_row["id"]
            require(isinstance(did, int) and not isinstance(did, bool), "A character or stash identifier is not an integer.")
            decl_id = did
        nocase_id = None
        if nocase_row is not None:
            nid = nocase_row["id"]
            require(isinstance(nid, int) and not isinstance(nid, bool), "A character or stash identifier is not an integer.")
            nocase_id = nid
        if nocase_id != decl_id:
            writable = False
        for matched_id in {x for x in (decl_id, nocase_id) if x is not None}:
            if matched_id in save_owners:
                writable = False
            else:
                save_owners[matched_id] = ch["account_id"]
        ch["save_id"] = decl_id
        ch["save"] = dict(decl_row) if decl_row is not None else None
        asc_row = (db.execute('SELECT family, ascendancy FROM "main"."character_ascendancies" WHERE save=?', (ch["save_id"],)).fetchone()
                   if has_asc and ch["save_id"] is not None else None)
        ch["progress"] = ({"MainAscendancy": {"Selection": {"Family": asc_row["family"], "Id": asc_row["ascendancy"]}}}
                          if asc_row is not None and isinstance(asc_row["family"], str) and isinstance(asc_row["ascendancy"], str) and asc_row["ascendancy"] else {})
        ch["item_count"] = (db.execute('SELECT count(*) FROM "main"."items" WHERE character=?', (ch["save_id"],)).fetchone()[0]
                            if has_items and ch["save_id"] is not None else 0)
        owners[ch["account_id"]]["characters"].append(ch)
    by_name_trimmed = _build_trimmed_account_map(accounts)
    valid_lengths = frozenset(len(k) for k in by_name)
    for a in accounts:
        a["stash_modes"] = {}
        if is_reserved_account_name(a["name"]):
            writable = False
    stash_child_specs = sorted(
        ((t, fk) for t, fk, _ in layout["stash_children"] if t != "stash_tab_headers"),
        key=lambda p: (p[0], p[1]),
    )
    item_child_specs = sorted(
        ((t, fk) for t, fk, _ in layout["item_children"]),
        key=lambda p: (p[0], p[1]),
    )
    has_item_stash_rev = has_items and {"id", "stash"} <= item_cols
    owned_stashes = []
    trade_stashes = {}
    trade_entries = {}
    if has_stash_saves:
        stash_save_owners = {}
        stash_save_alias_cache = {}
        for row in db.execute('SELECT * FROM "main"."stash_saves" ORDER BY account'):
            key = row["account"]
            require(isinstance(key, str), "An account or save record is not text.")
            stash_id = row["id"]
            require(isinstance(stash_id, int) and not isinstance(stash_id, bool),
                    "A character or stash identifier is not an integer.")
            if "\x00" in key:
                writable = False
            owner, is_literal = resolve_stash_owner(key, by_name, valid_lengths)
            stash_save_owners[key] = owner["id"] if owner is not None else None
            if owner is not None:
                stash_dict = dict(row)
                owner["stashes"].append(stash_dict)
                owner["stash_modes"][key] = is_literal
                owned_stashes.append((stash_id, owner))
                if fold(key).startswith("trade:"):
                    owners_for_sid = trade_stashes.setdefault(stash_id, [])
                    if owner["id"] not in owners_for_sid:
                        owners_for_sid.append(owner["id"])
                    if stash_id not in trade_entries:
                        trade_entries[stash_id] = {
                            "stash": stash_id,
                            "stash_children": {t: [] for t, _ in stash_child_specs},
                            "items": [],
                            "item_children": {t: [] for t, _ in item_child_specs},
                        }
                if writable and has_rtrim_owner_alias(db, "stash_saves", key, by_name, by_name_trimmed, stash_save_alias_cache, exclude_name=owner["name"], valid_lengths=valid_lengths):
                    writable = False
            elif writable and has_rtrim_owner_alias(db, "stash_saves", key, by_name, by_name_trimmed, stash_save_alias_cache, valid_lengths=valid_lengths):
                writable = False
        if writable and _has_group_owner_conflict(db, "stash_saves", stash_save_owners, "stash_saves", stash_save_owners, _column_collation(main_table_sql.get("stash_saves", ""), "account")):
            writable = False
    if has_headers and owned_stashes:
        xcol_cache = schema_info["xcol_cache"] if schema_info is not None else {}
        h_cols = [r[1] for r in table_xinfo(db, "main", "stash_tab_headers", xcol_cache) if r[6] in (0, 2, 3)]
        hidden_idx = next((idx for idx, col in enumerate(h_cols) if fold(col) == "hidden"), None)
        h_col_list = ",".join(f"c.{ident(col)}" for col in h_cols)
        owned_ids = sorted({sid for sid, _ in owned_stashes})
        headers_by_stash = {sid: [] for sid in owned_ids}
        for batch in _chunks(owned_ids, 500):
            placeholders = ",".join("?" for _ in batch)
            h_sql = (
                f'SELECT p."id",{h_col_list} FROM "main"."stash_tab_headers" AS c '
                f'JOIN (SELECT DISTINCT "id" FROM "main"."stash_saves" WHERE "id" IN ({placeholders})) AS p '
                f'ON c."stash" = p."id" ORDER BY p."id", c."tab"'
            )
            for raw in db.execute(h_sql, batch):
                hrow = {h_cols[idx]: raw[idx + 1] for idx in range(len(h_cols))}
                if hidden_idx is not None:
                    hval = raw[hidden_idx + 1]
                    if not (isinstance(hval, int) and not isinstance(hval, bool) and hval in (0, 1)):
                        writable = False
                headers_by_stash[raw[0]].append(hrow)
        seen_owner_stashes = set()
        for sid, owner in owned_stashes:
            pair = (owner["id"], sid)
            if pair in seen_owner_stashes:
                continue
            seen_owner_stashes.add(pair)
            owner["tabs"].extend(headers_by_stash[sid])
    trade_data = {a["id"]: [] for a in accounts}
    if trade_stashes:
        trade_ids = sorted(trade_stashes)
        for child_tbl, fk_col in stash_child_specs:
            if child_tbl not in tables:
                continue
            c_cols = [r[1] for r in table_columns(db, "main", child_tbl, col_cache)]
            if fk_col not in c_cols:
                continue
            rows_by_stash = {sid: [] for sid in trade_ids}
            col_list = ",".join(f"c.{ident(col)}" for col in c_cols)
            for batch in _chunks(trade_ids, 500):
                placeholders = ",".join("?" for _ in batch)
                q_sql = (
                    f'SELECT p."id",{col_list} FROM "main".{ident(child_tbl)} AS c '
                    f'JOIN (SELECT DISTINCT "id" FROM "main"."stash_saves" WHERE "id" IN ({placeholders})) AS p '
                    f'ON c.{ident(fk_col)} = p."id"'
                )
                for raw in db.execute(q_sql, batch):
                    ms = raw[0]
                    rows_by_stash[ms].append({c_cols[idx]: raw[idx + 1] for idx in range(len(c_cols))})
            for sid, crows in rows_by_stash.items():
                crows.sort(key=_canonical_bytes)
                trade_entries[sid]["stash_children"][child_tbl] = crows
        if has_item_stash_rev:
            item_cols_ordered = [r[1] for r in table_columns(db, "main", "items", col_cache)]
            items_by_stash = {sid: [] for sid in trade_ids}
            item_col_list = ",".join(f"c.{ident(col)}" for col in item_cols_ordered)
            for batch in _chunks(trade_ids, 500):
                placeholders = ",".join("?" for _ in batch)
                q_sql = (
                    f'SELECT p."id",{item_col_list} FROM "main"."items" AS c '
                    f'JOIN (SELECT DISTINCT "id" FROM "main"."stash_saves" WHERE "id" IN ({placeholders})) AS p '
                    f'ON c."stash" = p."id" ORDER BY c."id"'
                )
                for raw in db.execute(q_sql, batch):
                    ist = raw[0]
                    items_by_stash[ist].append({item_cols_ordered[idx]: raw[idx + 1] for idx in range(len(item_cols_ordered))})
            for sid, irows in items_by_stash.items():
                irows.sort(key=_canonical_bytes)
                trade_entries[sid]["items"] = irows
            for child_tbl, fk_col in item_child_specs:
                if child_tbl not in tables:
                    continue
                c_cols = [r[1] for r in table_columns(db, "main", child_tbl, col_cache)]
                if fk_col not in c_cols:
                    continue
                rows_by_stash = {sid: [] for sid in trade_ids}
                col_list = ",".join(f"c.{ident(col)}" for col in c_cols)
                for batch in _chunks(trade_ids, 500):
                    placeholders = ",".join("?" for _ in batch)
                    c_sql = (
                        f'SELECT s."id",{col_list} FROM (SELECT DISTINCT "id" FROM "main"."stash_saves" WHERE "id" IN ({placeholders})) AS s '
                        f'JOIN "main"."items" AS p ON p."stash" = s."id" '
                        f'CROSS JOIN "main".{ident(child_tbl)} AS c ON c.{ident(fk_col)} = p."id"'
                    )
                    for raw in db.execute(c_sql, batch):
                        ist = raw[0]
                        rows_by_stash[ist].append({c_cols[idx]: raw[idx + 1] for idx in range(len(c_cols))})
                for sid, crows in rows_by_stash.items():
                    crows.sort(key=_canonical_bytes)
                    trade_entries[sid]["item_children"][child_tbl] = crows
        for sid in trade_ids:
            for owner_id in trade_stashes[sid]:
                trade_data[owner_id].append(trade_entries[sid])
    for a in accounts:
        a["village"] = {}
    for table, _ in layout["account_league"]:
        village_owners = {}
        village_alias_cache = {}
        for row in db.execute('SELECT * FROM "main".' + ident(table)):
            acct_name = row["account"]
            if not isinstance(acct_name, str):
                continue
            if "\x00" in acct_name:
                writable = False
            owner = by_name.get(fold(acct_name))
            village_owners[acct_name] = owner["id"] if owner is not None else None
            if owner is not None:
                owner["village"].setdefault(table, []).append(dict(row))
                if writable and has_rtrim_village_alias(db, table, acct_name, by_name_trimmed, village_alias_cache, exclude_name=owner["name"]):
                    writable = False
            elif writable and has_rtrim_village_alias(db, table, acct_name, by_name_trimmed, village_alias_cache):
                writable = False
        if writable and _has_group_owner_conflict(db, table, village_owners, table, village_owners, _column_collation(main_table_sql.get(table, ""), "account")):
            writable = False
    for a in accounts:
        for table in a["village"]:
            a["village"][table].sort(key=_canonical_bytes)
        revision = {"account": a["account"], "stashes": a["stashes"],
                    "tabs": a["tabs"],
                    "village": a["village"],
                    "trade_data": trade_data[a["id"]],
                    "characters": [{"row": ch["_raw_row"],
                                    "save": ch["save"],
                                    "progress": ch["progress"], "items": ch["item_count"]}
                                   for ch in a["characters"]]}
        a["revision"] = _hash_canonical(revision)
    return accounts, bool(writable)


def _snapshot(db):
    writable, schema_info = _inspect_schema(db)
    core_schemas = schema_info["core_schemas"]
    main_tables = schema_info["tables"]["main"]
    col_cache = schema_info["col_cache"]
    accounts_schema = core_schemas["accounts"]
    accounts = [dict(r) for r in db.execute(
        'SELECT id,name,account FROM ' + ident(accounts_schema) + '."accounts" ORDER BY name COLLATE NOCASE,id LIMIT 2001')]
    require(len(accounts) <= 2000, "Too many accounts for this version of the account manager.")
    for a in accounts:
        require(isinstance(a["id"], str) and isinstance(a["name"], str) and isinstance(a["account"], str),
                "An account or save record is not text.")
    owners = {identity(a["id"]): a for a in accounts}
    by_name = {fold(a["name"]): a for a in accounts}
    require(len(owners) == len(accounts) and len(by_name) == len(accounts), "Account identities or names are not unique.")
    for a in accounts:
        a["data"] = record(a["account"])
        require(a["data"].get("Id") == a["id"] and a["data"].get("Name") == a["name"], "Account identity columns and JSON disagree.")
        writable &= set(a["data"]) <= ACCOUNT_FIELDS
        a["characters"] = []
        a["stashes"] = []
        a["tabs"] = []
    if schema_info["is_relational"]:
        accounts, writable = snapshot_relational(db, accounts, owners, by_name, writable, schema_info)
        return accounts, writable, schema_info
    account_chars_schema = core_schemas["account_characters"]
    chars_schema = core_schemas["characters"]
    chars = [dict(r) for r in db.execute(
        'SELECT id,account_id,name,created_utc,character FROM ' + ident(account_chars_schema) + '."account_characters" ORDER BY created_utc,id LIMIT 48001')]
    require(len(chars) <= 48000, "Too many characters for this version of the account manager.")
    char_save_owners = {}
    for ch in chars:
        require(all(isinstance(ch[k], str) for k in ("id", "account_id", "name", "created_utc", "character")),
                "An account or save record is not text.")
        identity(ch["id"])
        require(ch["account_id"] in owners, "A character points to an account that is missing.")
        ch["data"] = record(ch["character"])
        require(ch["data"].get("Id") == ch["id"] and ch["data"].get("AccountId") == ch["account_id"]
                and ch["data"].get("Name") == ch["name"], "Character identity columns and JSON disagree.")
        writable &= set(ch["data"]) <= CHARACTER_FIELDS
        if not writable:
            saved = db.execute('SELECT save FROM ' + ident(chars_schema) + '."characters" WHERE name=? LIMIT 1', (ch["name"],)).fetchone()
            ch["save"] = saved[0] if saved else None
        else:
            saved_decl = db.execute('SELECT name, save FROM ' + ident(chars_schema) + '."characters" WHERE name=? LIMIT 2', (ch["name"],)).fetchall()
            saved_nocase = db.execute('SELECT name FROM ' + ident(chars_schema) + '."characters" WHERE name=? COLLATE NOCASE LIMIT 2', (ch["name"],)).fetchall()
            if len(saved_decl) > 1 or len(saved_nocase) > 1:
                writable = False
            decl_names = set()
            for r in saved_decl:
                if isinstance(r[0], str):
                    decl_names.add(r[0])
                else:
                    writable = False
            nocase_names = set()
            for r in saved_nocase:
                if isinstance(r[0], str):
                    nocase_names.add(r[0])
                else:
                    writable = False
            if decl_names != nocase_names:
                writable = False
            for mname in decl_names | nocase_names:
                if mname in char_save_owners:
                    writable = False
                else:
                    char_save_owners[mname] = ch["account_id"]
            ch["save"] = saved_decl[0][1] if saved_decl else None
        ch["progress"] = record(ch["save"]) if ch["save"] is not None else {}
        owners[ch["account_id"]]["characters"].append(ch)
    by_name_trimmed = _build_trimmed_account_map(accounts)
    valid_lengths = frozenset(len(k) for k in by_name)
    main_table_sql = schema_info.get("table_sql", {}).get("main", {})
    for a in accounts:
        a["stash_modes"] = {}
        if is_reserved_account_name(a["name"]):
            writable = False
    stash_owners = {}
    tab_owners = {}
    bad_tab_keys = set()
    for table, collection in (("stashes", "stashes"), ("stash_tabs", "tabs")):
        if table not in main_tables:
            continue
        alias_cache = {}
        cols = {r[1] for r in table_columns(db, "main", table, col_cache)}
        required_cols = {"account", "save"} if table == "stashes" else {"account", "tab", "items"}
        require(required_cols <= cols, "The account storage layout is not supported.")
        for row in db.execute('SELECT * FROM "main".' + ident(table) + ' ORDER BY account' + (",tab" if table == "stash_tabs" else "")):
            key = row["account"]
            require(isinstance(key, str), "An account or save record is not text.")
            if "\x00" in key:
                writable = False
            owner, is_literal = resolve_stash_owner(key, by_name, valid_lengths)
            owner_id = owner["id"] if owner is not None else None
            if table == "stashes":
                stash_owners[key] = owner_id
            else:
                tab_owners[key] = owner_id
            if owner is not None:
                if table == "stashes":
                    record(row["save"])
                else:
                    require(isinstance(row["tab"], int) and not isinstance(row["tab"], bool)
                            and -2147483648 <= row["tab"] <= 2147483647,
                            "A character or stash identifier is not an integer.")
                    require(isinstance(row["items"], str) and len(row["items"]) <= 16 * 1024 * 1024 and
                            isinstance(json.loads(row["items"]), list), "A stash tab is unreadable.")
                owner[collection].append(dict(row))
                owner["stash_modes"][key] = is_literal
                if writable and has_rtrim_owner_alias(db, table, key, by_name, by_name_trimmed, alias_cache, exclude_name=owner["name"], valid_lengths=valid_lengths):
                    writable = False
            else:
                if table == "stash_tabs":
                    tval = row["tab"]
                    if not (isinstance(tval, int) and not isinstance(tval, bool) and -2147483648 <= tval <= 2147483647):
                        bad_tab_keys.add(key)
                if writable and has_rtrim_owner_alias(db, table, key, by_name, by_name_trimmed, alias_cache, valid_lengths=valid_lengths):
                    writable = False
    if "stashes" in main_tables and "stash_tabs" in main_tables and bad_tab_keys:
        tabs_coll = _column_collation(main_table_sql.get("stash_tabs", ""), "account")
        if tabs_coll is not None:
            header_norm = {_collation_norm_key(tabs_coll, h_key) for h_key in stash_owners}
            for bad_key in bad_tab_keys:
                if _collation_norm_key(tabs_coll, bad_key) in header_norm:
                    raise AccountError("A character or stash identifier is not an integer.")
        else:
            header_buckets = {}
            for h_key in stash_owners:
                header_buckets.setdefault(fold(h_key.rstrip(" ")), []).append(h_key)
            for bad_key in bad_tab_keys:
                if bad_key in stash_owners:
                    raise AccountError("A character or stash identifier is not an integer.")
                for h_key in header_buckets.get(fold(bad_key.rstrip(" ")), ()):
                    if _collation_matches(db, "stash_tabs", h_key, bad_key):
                        raise AccountError("A character or stash identifier is not an integer.")
    if writable:
        if "stashes" in main_tables and _has_group_owner_conflict(db, "stashes", stash_owners, "stashes", stash_owners, _column_collation(main_table_sql.get("stashes", ""), "account")):
            writable = False
    if writable and "stashes" in main_tables and "stash_tabs" in main_tables:
        st_coll = _column_collation(main_table_sql.get("stashes", ""), "account")
        tt_coll = _column_collation(main_table_sql.get("stash_tabs", ""), "account")
        if (_has_group_owner_conflict(db, "stashes", stash_owners, "stash_tabs", tab_owners, st_coll)
                or _has_group_owner_conflict(db, "stash_tabs", tab_owners, "stash_tabs", tab_owners, tt_coll)
                or _has_group_owner_conflict(db, "stash_tabs", tab_owners, "stashes", stash_owners, tt_coll)):
            writable = False
    for a in accounts:
        revision = {k: a[k] for k in ("account", "stashes", "tabs")}
        revision["characters"] = [{k: ch[k] for k in ("id", "account_id", "name", "created_utc", "character", "save")} for ch in a["characters"]]
        a["revision"] = _hash_canonical(revision)
    return accounts, bool(writable), schema_info


def snapshot(db):
    accounts, writable, _ = _snapshot(db)
    return accounts, writable


def ascendancies(root):
    path = physical(Path(root) / "data" / "tables" / "Ascendancy.json")
    if not path.is_file():
        return client_ascendancies(root)
    require(path.stat().st_size <= 16 * 1024 * 1024, "Ascendancy table is too large.")
    try:
        rows = json.loads(path.read_text(encoding="utf-8-sig"))
        return {r["Id"]: r for r in rows if isinstance(r, dict) and isinstance(r.get("Id"), str)}
    except (ValueError, KeyError, TypeError):
        return {}  # Account browsing remains available without extracted display-name data.


def client_ascendancies(root):
    # From the database split on, LocalExile keeps the client tables in data/client.db; data/tables/ comes only from a full extraction.
    path = physical(Path(root) / "data" / "client.db")
    if not path.is_file():
        return {}
    try:
        with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=2)) as db:
            return {r[0]: {"Id": r[0], "Name": r[1], "LeagueName": r[2]}
                    for r in db.execute("SELECT Id, Name, LeagueName FROM Ascendancy") if isinstance(r[0], str)}
    except sqlite3.Error:
        return {}  # Account browsing remains available without the display names.


def catalog(accounts, writable, root, can_register=False):
    lookup = ascendancies(root)
    result = []
    for a in accounts:
        characters = []
        for ch in a["characters"]:
            data = ch["data"]
            base = data.get("Class")
            base = CLASSES[base] if type(base) is int and 0 <= base < len(CLASSES) else str(base or "Unknown")
            progress = ch["progress"].get("MainAscendancy")
            selection = progress.get("Selection") if isinstance(progress, dict) else None
            asc = ""
            if isinstance(selection, dict) and isinstance(selection.get("Id"), str):
                entry = lookup.get(selection["Id"], {})
                asc = entry.get("LeagueName" if selection.get("Family") == "Phrecia" else "Name") or selection["Id"]
            characters.append({"Id": ch["id"], "Name": ch["name"], "Level": data.get("Level", 1), "Class": base,
                               "Ascendancy": asc, "League": data.get("League", ""), "LastPlayedUtc": data.get("LastPlayedUtc", ""),
                               "HasProgress": ch["save"] is not None})
        result.append({"Id": a["id"], "Name": a["name"], "CreatedUtc": a["data"].get("CreatedUtc", ""),
                       "Revision": a["revision"], "Characters": characters,
                       "StashTabs": sum(1 for t in a["tabs"] if not _tab_is_hidden(t))})
    return {"Exists": True, "Writable": writable, "CanRegister": can_register, "Notice": "" if writable else
            "This storage layout can be browsed, but account changes are disabled because its schema or import state is unfamiliar.", "Accounts": result}


def _tab_is_hidden(tab):
    for key, value in tab.items():
        folded = fold(key)
        if folded == "hidden":
            if isinstance(value, int) and not isinstance(value, bool) and value == 1:
                return True
        elif folded == "unique_category":
            if isinstance(value, int) and not isinstance(value, bool) and value != 0:
                return True
    return False


def credentials(password):
    require(isinstance(password, str), "Password must contain 4-1024 characters.")
    try:
        encoded = password.encode("utf-16le")
        password.encode("utf-8")
    except UnicodeError:
        raise AccountError("Password contains unsupported Unicode text.") from None
    require(4 <= len(encoded) // 2 <= 1024, "Password must contain 4-1024 characters.")
    salt = secrets.token_bytes(16)
    def verifier(text):
        return base64.b64encode(hashlib.pbkdf2_hmac("sha256", text.encode("utf-8"), salt, 50000, 32)).decode("ascii")
    return {"PasswordSalt": base64.b64encode(salt).decode("ascii"), "PasswordHash": verifier(password),
            "ClientDigestHash": verifier(hashlib.sha256(password.encode("utf-16le")).hexdigest().upper())}


def check_credentials_contract(root):
    root_path = Path(root)
    is_release = (
        ((root_path / "LocalExile.exe").is_file() or (root_path / "LocalExile").is_file())
        and (root_path / "release.json").is_file()
        and not (root_path / "GameServer.slnx").is_file()
    )
    if is_release:
        return
    path = physical(root_path / "src" / "GameServer.Core" / "Accounts" / "AccountService.cs")
    require(path.is_file() and path.stat().st_size < 128 * 1024, "Cannot verify this checkout's password format.")
    text = path.read_text(encoding="utf-8-sig")
    require(re.search(r"Pbkdf2\(pw,\s*Convert.FromBase64String\(salt\),\s*50_000,\s*HashAlgorithmName.SHA256,\s*32\)", text)
            and "SHA256.HashData(Encoding.Unicode.GetBytes(password))" in text
            and "Hash(Convert.ToHexString(digest), salt)" in text,
            "This checkout's password format is unfamiliar. No credentials were changed.")


def encode(value):
    return json.dumps(value, ensure_ascii=True, separators=(",", ":"))


def insert_one(db, sql, params):
    cur = db.execute(sql, params)
    require(cur.rowcount == 1, "Could not copy account data without conflict.")
    return cur.lastrowid


def clone_child_rows(db, table, fk_col, old_id, new_id, surrogate_pk=None, col_cache=None):
    cols = [r[1] for r in table_columns(db, "main", table, col_cache) if r[1] != surrogate_pk]
    sql_cols = ",".join(ident(c) for c in cols)
    qs = ",".join("?" for _ in cols)
    for crow in db.execute("SELECT * FROM " + ident(table) + " WHERE " + ident(fk_col) + "=?", (old_id,)):
        vals = [new_id if c == fk_col else crow[c] for c in cols]
        insert_one(db, "INSERT OR ABORT INTO " + ident(table) + "(" + sql_cols + ") VALUES(" + qs + ")", vals)


def clone_items(db, tables, owner_col, old_owner_id, new_owner_id, item_children, col_cache=None):
    if "items" not in tables:
        return
    item_cols = [r[1] for r in table_columns(db, "main", "items", col_cache) if r[1] != "id"]
    rows = [dict(r) for r in db.execute('SELECT * FROM items WHERE ' + ident(owner_col) + '=? ORDER BY CASE WHEN parent IS NULL THEN 0 ELSE 1 END, id', (old_owner_id,))]
    if not rows:
        return
    id_map = {}
    remaining = rows
    cols_sql = ",".join(ident(c) for c in item_cols)
    qs = ",".join("?" for _ in item_cols)
    # Insert parents before children (handles arbitrary nesting such as socketed/original items).
    while remaining:
        next_remaining = []
        progressed = False
        for row in remaining:
            parent = row["parent"]
            if parent is not None and parent not in id_map:
                next_remaining.append(row)
                continue
            values = []
            for c in item_cols:
                if c == owner_col:
                    values.append(new_owner_id)
                elif c == "parent":
                    values.append(id_map[parent] if parent is not None else None)
                else:
                    values.append(row[c])
            id_map[row["id"]] = insert_one(db, 'INSERT OR ABORT INTO items(' + cols_sql + ') VALUES(' + qs + ')', values)
            progressed = True
        require(progressed, "Saved item parent links contain a cycle or missing parent.")
        remaining = next_remaining
    for child_table, fk_col, surrogate_pk in item_children:
        for old_item_id, new_item_id in id_map.items():
            clone_child_rows(db, child_table, fk_col, old_item_id, new_item_id, surrogate_pk, col_cache)


def check_rewritten_stash_keys_unique(keys, old_name, new_name, stash_modes=None):
    seen_folded, seen_trimmed = set(), set()
    for key in keys:
        dest = stash_target_resolved(key, old_name, new_name, (stash_modes or {}).get(key, False))
        df = fold(dest)
        dtf = fold(dest.rstrip(" "))
        require(df not in seen_folded and dtf not in seen_trimmed,
                "Multiple source stash entries would map to the same destination name.")
        seen_folded.add(df)
        seen_trimmed.add(dtf)


def has_occupied_char_name(db, proposed_names, relational):
    targets = {fold(n.rstrip(" ")) for n in proposed_names}
    if not targets:
        return False
    sql = ("SELECT name FROM account_characters "
           "UNION ALL SELECT name FROM character_saves WHERE deleted_utc IS NULL"
           if relational
           else "SELECT name FROM account_characters UNION ALL SELECT name FROM characters")
    for row in db.execute(sql):
        val = row[0]
        if val is None:
            continue
        text = val if isinstance(val, str) else str(val)
        if fold(text.rstrip(" ")) in targets:
            return True
    return False


def check_rewritten_legacy_stash_targets(db, stashes, tabs, old_name, new_name, stash_modes=None):
    header_trimmed = {}
    header_folded = set()
    modes = stash_modes or {}
    for row in stashes:
        src = row["account"]
        dest = stash_target_resolved(src, old_name, new_name, modes.get(src, False))
        df, dtf = fold(dest), fold(dest.rstrip(" "))
        require(df not in header_folded and dtf not in header_trimmed,
                "Multiple source stash entries would map to the same destination name.")
        header_folded.add(df)
        header_trimmed[dtf] = src
    tab_folded, tab_trimmed = set(), set()
    tab_keys_by_trimmed = {}
    for row in tabs:
        src = row["account"]
        tab = row["tab"]
        dest = stash_target_resolved(src, old_name, new_name, modes.get(src, False))
        df, dtf = fold(dest), fold(dest.rstrip(" "))
        require((df, tab) not in tab_folded and (dtf, tab) not in tab_trimmed,
                "Multiple source stash entries would map to the same destination name.")
        tab_folded.add((df, tab))
        tab_trimmed.add((dtf, tab))
        tab_keys_by_trimmed.setdefault(dtf, set()).add(src)
    for dtf, t_src_keys in tab_keys_by_trimmed.items():
        if dtf in header_trimmed:
            h_src = header_trimmed[dtf]
            for t_src in t_src_keys:
                if t_src == h_src:
                    continue
                t_has_h = db.execute("SELECT 1 FROM stash_tabs WHERE account=? AND account COLLATE BINARY=? LIMIT 1", (h_src, t_src)).fetchone()
                require(t_has_h is not None,
                        "Multiple source stash entries would map to the same destination name.")
        elif len(t_src_keys) > 1:
            ordered = sorted(t_src_keys)
            first = ordered[0]
            for other in ordered[1:]:
                require(db.execute("SELECT 1 FROM stash_tabs WHERE account=? AND account COLLATE BINARY=? LIMIT 1", (first, other)).fetchone() is not None,
                        "Multiple source stash entries would map to the same destination name.")


def has_destination_stash(db, table, dest_name, cloning, own_keys):
    guild_dest = "guild:" + dest_name
    trade_dest = "trade:" + dest_name
    for row in db.execute(
        f'SELECT account FROM {ident(table)} WHERE (account=? OR account=? COLLATE NOCASE OR account=? OR account=? COLLATE NOCASE OR account=? OR account=? COLLATE NOCASE)',
        (dest_name, dest_name, guild_dest, guild_dest, trade_dest, trade_dest),
    ):
        key = row[0]
        if isinstance(key, str) and (cloning or key not in own_keys):
            return True
    for row in db.execute(f'SELECT DISTINCT account COLLATE BINARY FROM {ident(table)}'):
        key = row[0]
        if not isinstance(key, str):
            continue
        if not cloning and key in own_keys:
            continue
        if stash_of(key, dest_name):
            return True
        trimmed = key.rstrip(" ")
        if trimmed != key and stash_of(trimmed, dest_name):
            prefix, plain = split_stash_prefix(trimmed)
            probe = (fold(prefix) + dest_name + plain[len(dest_name):]) if prefix else (dest_name + plain[len(dest_name):])
            for match in db.execute(f'SELECT account FROM {ident(table)} WHERE account=?', (probe,)):
                match_key = match[0]
                if isinstance(match_key, str) and (cloning or match_key not in own_keys):
                    return True
    return False


def change_relational(db, a, action, request, old, now, name, hashes, schema_info=None):
    if schema_info is not None:
        tables = schema_info["tables"]["main"]
        layout = schema_info["rel_layout"]
        col_cache = schema_info["col_cache"]
        is_split = schema_info["is_split"]
    else:
        is_split = split(db)
        tables = table_names(db, "main")
        col_cache = {}
        layout = discover_relational_tables(db, tables, is_split, col_cache)
    if action == "Delete":
        require(request.get("Name") == old, "Enter the exact account name to confirm deletion.")
        archived_ids = [ch["save_id"] for ch in a["characters"] if ch["save_id"] is not None]
        archived_before = db.execute('SELECT count(*) FROM "main"."character_saves" WHERE deleted_utc IS NOT NULL').fetchone()[0] if archived_ids else 0
        for sid in archived_ids:
            cur = db.execute("UPDATE OR ABORT character_saves SET deleted_utc=? WHERE id=? AND deleted_utc IS NULL", (now, sid))
            require(cur.rowcount == 1, "Could not archive character progress before deletion.")
        db.execute("DELETE FROM account_characters WHERE account_id=?", (a["id"],))
        if "account_friends" in tables:
            db.execute("DELETE FROM account_friends WHERE owner=? OR friend=?", (a["id"], a["id"]))
        for stash in a["stashes"]:
            sid = stash["id"]
            if "items" in tables:
                for child_table, fk_col, _ in layout["item_children"]:
                    db.execute("DELETE FROM " + ident(child_table) + " WHERE " + ident(fk_col) + " IN (SELECT id FROM items WHERE stash=?)", (sid,))
                # Clear parent links before deleting to satisfy self-referencing FK.
                expected_parented = db.execute("SELECT count(*) FROM items WHERE stash=? AND parent IS NOT NULL", (sid,)).fetchone()[0]
                cur = db.execute("UPDATE OR ABORT items SET parent=NULL WHERE stash=? AND parent IS NOT NULL", (sid,))
                require(cur.rowcount == expected_parented, "Could not clear item links before deletion.")
                expected_items = db.execute("SELECT count(*) FROM items WHERE stash=?", (sid,)).fetchone()[0]
                cur = db.execute("DELETE FROM items WHERE stash=?", (sid,))
                require(cur.rowcount == expected_items, "Could not delete stash items.")
            for child_table, fk_col, _ in layout["stash_children"]:
                db.execute("DELETE FROM " + ident(child_table) + " WHERE " + ident(fk_col) + "=?", (sid,))
            db.execute("DELETE FROM stash_saves WHERE id=?", (sid,))
        for table, _ in layout["account_league"]:
            db.execute("DELETE FROM " + ident(table) + " WHERE account=? COLLATE NOCASE", (old,))
        auth_schema = "auth" if is_split else "main"
        cur = db.execute("DELETE FROM " + ident(auth_schema) + '."accounts" WHERE id=?', (a["id"],))
        require(cur.rowcount == 1, "The selected account no longer exists. Refresh the account list.")
        if archived_ids:
            archived_after = db.execute('SELECT count(*) FROM "main"."character_saves" WHERE deleted_utc IS NOT NULL').fetchone()[0]
            require(archived_after == archived_before + len(archived_ids), "Could not archive character progress before deletion.")
            for sid in archived_ids:
                row = db.execute('SELECT deleted_utc FROM "main"."character_saves" WHERE id=?', (sid,)).fetchone()
                require(row is not None and row[0] == now, "Could not preserve archived character progress.")
        return

    cloning = action == "Duplicate"
    include_characters = cloning and request.get("IncludeCharacters") is True
    include_stash = not cloning or request.get("IncludeStash") is True
    mapping = request.get("CharacterNames") or {}
    if include_characters:
        require(isinstance(mapping, dict) and set(mapping) == {ch["id"] for ch in a["characters"]}, "Review the new name of every copied character.")
        names = [target_name(mapping[ch["id"]], 23) for ch in a["characters"]]
        require(len({fold(n) for n in names}) == len(names), "Copied characters need unique names.")
        require(not has_occupied_char_name(db, names, relational=True),
                "A copied character name is already in use, including retained progress. Review the names again.")
    own_stash_keys = {stash["account"] for stash in a["stashes"]}
    stash_modes = a.get("stash_modes", {})
    if "stash_saves" in tables:
        require(not has_destination_stash(db, "stash_saves", name, cloning, own_stash_keys),
                "The new account name has retained stash data. Choose another name.")
        if include_stash:
            check_rewritten_stash_keys_unique([stash["account"] for stash in a["stashes"]], old, name, stash_modes)
            for stash in a["stashes"]:
                dest = stash_target_resolved(stash["account"], old, name, stash_modes.get(stash["account"], False))
                for row in db.execute("SELECT account FROM stash_saves WHERE (account=? OR account=? COLLATE NOCASE)", (dest, dest)):
                    if isinstance(row[0], str) and (cloning or row[0] not in own_stash_keys):
                        raise AccountError("The new account name has retained stash data. Choose another name.")
    for table, _ in layout["account_league"]:
        if cloning:
            hit = db.execute("SELECT 1 FROM " + ident(table) + " WHERE (account=? OR account=? COLLATE NOCASE) LIMIT 1", (name, name)).fetchone()
        else:
            hit = db.execute("SELECT 1 FROM " + ident(table) + " WHERE (account=? OR account=? COLLATE NOCASE) AND account<>? COLLATE NOCASE LIMIT 1", (name, name, old)).fetchone()
        require(not hit, "The new account name has retained village data. Choose another name.")
    if cloning:
        new_id = str(uuid.uuid4())
        data = dict(a["data"], Id=new_id, Name=name, CreatedUtc=now, **hashes)
        insert_one(db, "INSERT OR ABORT INTO accounts VALUES(?,?,?)", (new_id, name, encode(data)))
        if include_characters:
            ac_cols = [r[1] for r in table_columns(db, "main", "account_characters", col_cache)]
            ac_sql = ",".join(ident(c) for c in ac_cols)
            ac_qs = ",".join("?" for _ in ac_cols)
            cs_cols = [r[1] for r in table_columns(db, "main", "character_saves", col_cache) if r[1] != "id"]
            cs_sql = ",".join(ident(c) for c in cs_cols)
            cs_qs = ",".join("?" for _ in cs_cols)
            for ch in a["characters"]:
                char_id, char_name = str(uuid.uuid4()), mapping[ch["id"]]
                ac_vals = [char_id if c == "id" else new_id if c == "account_id" else char_name if c == "name" else ch["_raw_row"][c] for c in ac_cols]
                insert_one(db, 'INSERT OR ABORT INTO account_characters(' + ac_sql + ') VALUES(' + ac_qs + ')', ac_vals)
                if ch["save_id"] is not None:
                    save = ch["save"]
                    cs_vals = [
                        char_name if c == "name"
                        else None if c in ("vitals_character", "vitals_session", "vitals_retired")
                        else save[c]
                        for c in cs_cols
                    ]
                    new_save_id = insert_one(db, 'INSERT OR ABORT INTO character_saves(' + cs_sql + ') VALUES(' + cs_qs + ')', cs_vals)
                    for child_table, fk_col, surrogate_pk in layout["char_children"]:
                        clone_child_rows(db, child_table, fk_col, ch["save_id"], new_save_id, surrogate_pk, col_cache)
                    clone_items(db, tables, "character", ch["save_id"], new_save_id, layout["item_children"], col_cache)
        if include_stash:
            ss_cols = [r[1] for r in table_columns(db, "main", "stash_saves", col_cache) if r[1] != "id"]
            ss_sql = ",".join(ident(c) for c in ss_cols)
            ss_qs = ",".join("?" for _ in ss_cols)
            for stash in a["stashes"]:
                dest = stash_target_resolved(stash["account"], old, name, stash_modes.get(stash["account"], False))
                ss_vals = [dest if c == "account" else stash[c] for c in ss_cols]
                new_stash_id = insert_one(db, 'INSERT OR ABORT INTO stash_saves(' + ss_sql + ') VALUES(' + ss_qs + ')', ss_vals)
                for child_table, fk_col, surrogate_pk in layout["stash_children"]:
                    clone_child_rows(db, child_table, fk_col, stash["id"], new_stash_id, surrogate_pk, col_cache)
                clone_items(db, tables, "stash", stash["id"], new_stash_id, layout["item_children"], col_cache)
            for table, surrogate_pk in layout["account_league"]:
                vcols = [r[1] for r in table_columns(db, "main", table, col_cache) if r[1] != surrogate_pk]
                v_sql = ",".join(ident(c) for c in vcols)
                v_qs = ",".join("?" for _ in vcols)
                for vrow in db.execute("SELECT * FROM " + ident(table) + " WHERE account=? COLLATE NOCASE", (old,)):
                    vvals = [name if c == "account" else vrow[c] for c in vcols]
                    insert_one(db, "INSERT OR ABORT INTO " + ident(table) + "(" + v_sql + ") VALUES(" + v_qs + ")", vvals)
    else:
        auth_schema = "auth" if is_split else "main"
        cur = db.execute("UPDATE OR ABORT " + ident(auth_schema) + '."accounts" SET name=?,account=? WHERE id=?',
                         (name, encode(dict(a["data"], Name=name)), a["id"]))
        require(cur.rowcount == 1, "Could not rename account without conflict.")
        for stash in a["stashes"]:
            dest = stash_target_resolved(stash["account"], old, name, stash_modes.get(stash["account"], False))
            cur = db.execute("UPDATE OR ABORT stash_saves SET account=? WHERE id=?", (dest, stash["id"]))
            require(cur.rowcount == 1, "Could not rename stash without conflict.")
        for table, _ in layout["account_league"]:
            expected = db.execute("SELECT count(*) FROM " + ident(table) + " WHERE account=? COLLATE NOCASE", (old,)).fetchone()[0]
            cur = db.execute("UPDATE OR ABORT " + ident(table) + " SET account=? WHERE account=? COLLATE NOCASE", (name, old))
            require(cur.rowcount == expected, "Could not rename village data without conflict.")


def change(db, accounts, request, root, schema_info=None):
    action = request.get("Action")
    require(action in ("Rename", "Password", "Duplicate", "Delete"), "Unknown account action.")
    a = next((a for a in accounts if a["id"] == request.get("AccountId")), None)
    require(a is not None, "The selected account no longer exists. Refresh the account list.")
    require(request.get("ExpectedRevision") == a["revision"], "This account changed after you selected it. Refresh and review it again.")
    old = a["name"]
    now = dt.datetime.now(dt.timezone.utc).isoformat()
    name = None
    hashes = None
    is_split_db = schema_info["is_split"] if schema_info is not None else split(db)
    is_rel_db = schema_info["is_relational"] if schema_info is not None else is_relational(db)
    auth_schema = "auth" if is_split_db else "main"
    if action == "Delete":
        require(old != "", "Empty account names cannot be deleted. Rename the account first.")
    if action in ("Rename", "Duplicate"):
        name = target_name(request.get("Name"))
        require(not is_reserved_server_stash_key(name), "This account name is reserved for shared server storage.")
        exclude_id = a["id"] if action == "Rename" else ""
        require(not any(fold(other["name"]) == fold(name) and other["id"] != exclude_id for other in accounts),
                "The new account name is already in use.")
        require(not db.execute("SELECT 1 FROM " + ident(auth_schema) + '."accounts" WHERE (name=? OR name=? COLLATE NOCASE) AND id<>?', (name, name, exclude_id)).fetchone(),
                "The new account name is already in use.")
    if action in ("Password", "Duplicate"):
        check_credentials_contract(root)
        hashes = credentials(request.get("Password"))
    if action == "Password":
        data = dict(a["data"], **hashes)
        cur = db.execute("UPDATE OR ABORT " + ident(auth_schema) + '."accounts" SET account=? WHERE id=?', (encode(data), a["id"]))
        require(cur.rowcount == 1, "The selected account no longer exists. Refresh the account list.")
    elif is_rel_db:
        change_relational(db, a, action, request, old, now, name, hashes, schema_info)
    elif action == "Delete":
        require(request.get("Name") == old, "Enter the exact account name to confirm deletion.")
        archived_expected = sum(1 for ch in a["characters"] if ch["save"] is not None)
        archived_before = db.execute('SELECT count(*) FROM "main"."deleted_characters"').fetchone()[0] if archived_expected else 0
        for ch in a["characters"]:
            if ch["save"] is not None:
                cur = db.execute('INSERT OR IGNORE INTO "main"."deleted_characters" VALUES(?,?,?)', (ch["name"], now, ch["save"]))
                require(cur.rowcount == 1, "Could not archive character progress before deletion.")
            db.execute('DELETE FROM "main"."characters" WHERE name=?', (ch["name"],))
        if archived_expected:
            archived_after = db.execute('SELECT count(*) FROM "main"."deleted_characters"').fetchone()[0]
            require(archived_after == archived_before + archived_expected, "Could not archive character progress before deletion.")
        db.execute('DELETE FROM "main"."account_characters" WHERE account_id=?', (a["id"],))
        has_friends = ("account_friends" in schema_info["tables"]["main"]) if schema_info is not None else bool(
            db.execute("SELECT 1 FROM main.sqlite_master WHERE type='table' AND name='account_friends'").fetchone()
        )
        if has_friends:
            db.execute('DELETE FROM "main"."account_friends" WHERE owner=? OR friend=?', (a["id"], a["id"]))
        for key in {r["account"] for r in a["stashes"] + a["tabs"]}:
            db.execute('DELETE FROM "main"."stashes" WHERE account=?', (key,))
            db.execute('DELETE FROM "main"."stash_tabs" WHERE account=?', (key,))
        cur = db.execute("DELETE FROM " + ident(auth_schema) + '."accounts" WHERE id=?', (a["id"],))
        require(cur.rowcount == 1, "The selected account no longer exists. Refresh the account list.")
    else:
        cloning = action == "Duplicate"
        include_characters = cloning and request.get("IncludeCharacters") is True
        include_stash = not cloning or request.get("IncludeStash") is True
        mapping = request.get("CharacterNames") or {}
        if include_characters:
            require(isinstance(mapping, dict) and set(mapping) == {ch["id"] for ch in a["characters"]}, "Review the new name of every copied character.")
            names = [target_name(mapping[ch["id"]], 23) for ch in a["characters"]]
            require(len({fold(n) for n in names}) == len(names), "Copied characters need unique names.")
            require(not has_occupied_char_name(db, names, relational=False),
                    "A copied character name is already in use, including retained progress. Review the names again.")
        own_keys = {r["account"] for r in a["stashes"] + a["tabs"]}
        stash_modes = a.get("stash_modes", {})
        for table_name in ("stashes", "stash_tabs"):
            require(not has_destination_stash(db, table_name, name, cloning, own_keys),
                    "The new account name has retained stash data. Choose another name.")
        if include_stash:
            check_rewritten_legacy_stash_targets(db, a["stashes"], a["tabs"], old, name, stash_modes)
            for key in own_keys:
                dest = stash_target_resolved(key, old, name, stash_modes.get(key, False))
                for row in db.execute(
                    "SELECT account FROM stashes WHERE (account=? OR account=? COLLATE NOCASE) "
                    "UNION ALL SELECT account FROM stash_tabs WHERE (account=? OR account=? COLLATE NOCASE)",
                    (dest, dest, dest, dest),
                ):
                    if isinstance(row[0], str) and (cloning or row[0] not in own_keys):
                        raise AccountError("The new account name has retained stash data. Choose another name.")
        if cloning:
            new_id = str(uuid.uuid4())
            data = dict(a["data"], Id=new_id, Name=name, CreatedUtc=now, **hashes)
            insert_one(db, "INSERT OR ABORT INTO accounts VALUES(?,?,?)", (new_id, name, encode(data)))
            if include_characters:
                for ch in a["characters"]:
                    char_id, char_name = str(uuid.uuid4()), mapping[ch["id"]]
                    data = dict(ch["data"], Id=char_id, AccountId=new_id, Name=char_name)
                    insert_one(db, "INSERT OR ABORT INTO account_characters VALUES(?,?,?,?,?)", (char_id, new_id, char_name, ch["created_utc"], encode(data)))
                    if ch["save"] is not None:
                        progress = dict(ch["progress"])
                        if "VitalsOwner" in progress:
                            progress["VitalsOwner"] = None
                        insert_one(db, "INSERT OR ABORT INTO characters VALUES(?,?)", (char_name, encode(progress)))
        else:
            cur = db.execute("UPDATE OR ABORT " + ident(auth_schema) + '."accounts" SET name=?,account=? WHERE id=?',
                             (name, encode(dict(a["data"], Name=name)), a["id"]))
            require(cur.rowcount == 1, "Could not rename account without conflict.")
        for table, rows, columns in (("stashes", a["stashes"], ("account", "save")), ("stash_tabs", a["tabs"], ("account", "tab", "items"))):
            if not include_stash:
                continue
            for row in rows:
                dest = stash_target_resolved(row["account"], old, name, stash_modes.get(row["account"], False))
                if cloning:
                    values = [dest] + [row[c] for c in columns[1:]]
                    insert_one(db, 'INSERT OR ABORT INTO "' + table + '" VALUES(' + ','.join('?' for _ in values) + ')', values)
                elif table == "stashes":
                    cur = db.execute("UPDATE OR ABORT stashes SET account=? WHERE account=?", (dest, row["account"]))
                    require(cur.rowcount == 1, "Could not rename stash without conflict.")
                else:
                    cur = db.execute("UPDATE OR ABORT stash_tabs SET account=? WHERE account=? AND tab=?", (dest, row["account"], row["tab"]))
                    require(cur.rowcount == 1, "Could not rename stash tab without conflict.")


def run(path, root, request, auth=None):
    """auth: a split layout's auth.db, beside the characters database at path; None for one saves.db."""
    require(sqlite3.sqlite_version_info >= (3, 37, 0), "Account management needs Python with SQLite 3.37 or newer. Update Python and try again.")
    path = physical(path)
    auth = physical(auth) if auth else None
    action = request.get("Action")
    if not path.exists() and (auth is None or not auth.exists()):
        require(action == "List", "No save database exists. Create an account through LocalExile first.")
        return {"Exists": False, "Writable": False, "CanRegister": True, "Notice": "No save database exists yet. Create your first account to initialize LocalExile.", "Accounts": []}
    require(path.is_file() and (auth is None or auth.is_file()), "The selected save database is not a file.")
    with closing(open_saves(path, auth, write=action != "List")) as db:
        db.row_factory = sqlite3.Row
        db.execute("PRAGMA foreign_keys=ON")
        db.execute("BEGIN" if action == "List" else "BEGIN IMMEDIATE")
        try:
            accounts, writable, schema_info = _snapshot(db)
            if action != "List":
                require(writable, "Account changes are disabled for this unfamiliar storage layout or pending account import.")
                require(db.execute("PRAGMA quick_check").fetchone()[0] == "ok", "The database integrity check failed.")
                change(db, accounts, request, root, schema_info)
                require(db.execute("PRAGMA quick_check").fetchone()[0] == "ok", "The changed database failed its integrity check.")
                accounts, writable, schema_info = _snapshot(db)
                require(writable, "The requested change would create conflicting or unsupported account data.")
            result = catalog(accounts, writable, root, can_register_accounts(db, accounts, writable, schema_info))
            db.execute("COMMIT")
            return result
        except BaseException:
            try:
                if db.in_transaction:
                    db.execute("ROLLBACK")
            except sqlite3.Error:
                pass
            raise


def main():
    try:
        require(len(sys.argv) in (3, 4), "Expected database and checkout paths, and a split layout's auth database.")
        request = json.loads(sys.stdin.readline(1024 * 1024))
        require(isinstance(request, dict), "Invalid account request.")
        result = run(sys.argv[1], sys.argv[2], request, sys.argv[3] if len(sys.argv) == 4 else None)
        print(json.dumps({"Ok": True, "Catalog": result}, ensure_ascii=True))
    except (AccountError, OSError, ValueError, TypeError, KeyError, sqlite3.Error) as error:
        print(json.dumps({"Ok": False, "Message": str(error)}, ensure_ascii=True))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
