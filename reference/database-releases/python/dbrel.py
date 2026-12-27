"""Python with PostgreSQL: the migrator, the backfill and the application of one build.

  dbrel.py migrate [--until-shut]   exit 0 done, 10 the migration is wrong, 11 refused, 12 busy
  dbrel.py backfill                 one run of the CronJob
  dbrel.py app                      the application: one JSON request per line, one answer per line
  dbrel.py serve                    the application in a Pod: writes one item every second
  dbrel.py admin                    for the proof only: the platform's part and a view of the facts

The build comes from DR_BUILD: here one image holds every build, a real one holds its own only.
DR_PAUSE and DR_BREAK exist for the proof: they stop a run at a point, or switch one rule off.
"""
import hashlib
import json
import os
import shutil
import signal
import sys
import tempfile
import time
from pathlib import Path

import psycopg
import sqlalchemy as sa
from alembic import command
from alembic.config import Config
from psycopg import errors, sql

import names
import tls

HERE = Path(__file__).resolve().parent
ROOT = Path(os.environ.get("DR_ROOT", HERE.parent))
BUILDS = json.loads((ROOT / "builds.json").read_text())
MIGRATIONS = json.loads((ROOT / "migrations.json").read_text())
env = os.environ.get
BUILD = env("DR_BUILD", "")
ME = BUILDS.get(BUILD, {})
ATTEMPT = int(env("DR_ATTEMPT", "1"))
DB = env("DR_DB", "")
OWNER = DB  # the owner of a tenant's database has the database's name
BREAK = set(env("DR_BREAK", "").split(","))
LOCK_SECONDS = env("DR_LOCK_SECONDS", "5")
LOCK_TRIES = int(env("DR_LOCK_TRIES", "5"))
LOCK_PAUSE = float(env("DR_LOCK_PAUSE", "10"))
STATEMENT_SECONDS = env("DR_STATEMENT_SECONDS", "120")


class Stop(Exception):
    def __init__(self, code, why):
        super().__init__(why)
        self.code = code


def refuse(why):
    raise Stop(11, f"refused: {why}")


def say(*a):
    print(*a, flush=True)


def pause(point):
    if env("DR_PAUSE") == point:
        say(f"PAUSED {point}")
        time.sleep(600)


def login(release):
    return names.login(OWNER, release)


def own(roles):
    """Of these roles, the logins of this tenant's releases."""
    return [r for r in roles if names.release_of(OWNER, r)]


def number(build):
    return tuple(int(x) for x in build.split("."))


def connect(user=None, db=None, **k):
    host = env("DR_HOST", "127.0.0.1")
    return psycopg.connect(host=host, **tls.options(host, env("DR_DB_CA", "")), port=env("DR_PORT", "5432"), dbname=db or DB, user=user or env("DR_USER"),
                           password=env("DR_PASSWORD"), connect_timeout=10, autocommit=True, **k)


def one(c, q, *a):
    r = c.execute(q, a or None).fetchone()
    return r[0] if r and len(r) == 1 else r


def column(c, q, *a):
    return [r[0] for r in c.execute(q, a or None).fetchall()]


# --- the migrator ----------------------------------------------------------------------------------

def limits(c):
    c.execute(f"SET lock_timeout = '{LOCK_SECONDS}s'")
    c.execute(f"SET statement_timeout = '{STATEMENT_SECONDS}s'")
    c.execute("SET client_connection_check_interval = '1s'")
    c.execute("SET client_min_messages = warning")


def take_lock(c, seconds):
    end = time.monotonic() + seconds
    while not one(c, "SELECT pg_try_advisory_lock(hashtext('release-migrator'))"):
        if time.monotonic() > end:
            raise Stop(12, "busy: another migrator has the tenant's lock")
        time.sleep(0.2)


def logins(c):
    return own(column(c, "SELECT rolname::text FROM pg_roles WHERE pg_has_role(current_user, oid, 'USAGE')"))


def take_rights(c, names):
    for n in names:
        for schema in ("app", "release"):
            if one(c, "SELECT to_regnamespace(%s) IS NOT NULL", schema):
                c.execute(sql.SQL("REVOKE ALL ON ALL TABLES IN SCHEMA {0} FROM {1}; REVOKE ALL ON SCHEMA {0} FROM {1}").format(sql.Identifier(schema), sql.Identifier(n)))
        c.execute(sql.SQL("REVOKE ALL (build) ON release.started FROM {}").format(sql.Identifier(n)))


def give_rights(c, releases):
    who = names.receivers(OWNER, ME["release"], releases, logins(c))
    if who is None:  # the caller's transaction is undone
        raise Stop(12, f"busy: the login of {ME['release']} does not exist yet: no rights given")
    for r in who["lacking"]:
        say(f"login of {r} does not exist: no rights given")
    for n in map(sql.Identifier, who["give"]):
        c.execute(sql.SQL("GRANT USAGE ON SCHEMA app, release TO {0}; GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA app TO {0};"
                          "GRANT SELECT ON release.state, release.applied, release.backfill, release.copies TO {0}; GRANT INSERT (build) ON release.started TO {0}").format(n))


def end_sessions(c, names):
    if "keep-sessions" in BREAK or not names:
        return
    end = time.monotonic() + 10
    while one(c, "SELECT count(*) FILTER (WHERE pg_terminate_backend(pid) IS NOT NULL) FROM pg_stat_activity WHERE usename = ANY(%s) AND datname = current_database()", names):
        if time.monotonic() > end:
            raise Stop(12, "busy: sessions of an older release do not end")
        time.sleep(0.05)


def facts(c):
    s = c.execute("SELECT newest, previous, newest_build, is_new, owner_mark FROM release.state").fetchone()
    last = c.execute("SELECT release, build FROM release.log WHERE result = 0 ORDER BY id DESC LIMIT 1").fetchone()
    return {"newest": s[0], "previous": s[1], "newest_build": s[2], "new": s[3], "mark": s[4], "last": last[0] if last else None,
            "list": set(column(c, "SELECT id FROM release.applied")), "shut": set(column(c, "SELECT release FROM release.shut")),
            "started": set(column(c, "SELECT DISTINCT login FROM release.started")), "backfill": dict(c.execute("SELECT name, status FROM release.backfill").fetchall())}


def prepare(c):
    if one(c, "SELECT to_regclass('release.state') IS NULL"):
        if one(c, "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')"):
            refuse("tables and no record of releases: a person adopts this database, once")
        with c.transaction():
            c.execute((ROOT / "contract/postgres.sql").read_text())
            # Nobody has worked in an empty database as the owner. One that a person adopts keeps the default, false.
            c.execute("INSERT INTO release.state (one, is_new, owner_mark) VALUES (1, true, true)")


def log(c, direction, result):
    c.execute("INSERT INTO release.log (release, build, attempt, direction, result) VALUES (%s, %s, %s, %s, %s)", (ME["release"], BUILD, ATTEMPT, direction, result))


def back(c, f):
    r, mine = ME["release"], set(ME["migrations"])
    if r not in (f["newest"], f["previous"]):
        refuse(f"{r} is not one of the two releases of this database ({f['newest']}, {f['previous']})")
    if not mine <= f["list"]:
        refuse(f"the database lacks {sorted(mine - f['list'])}")
    # One transaction. A backfill that this release would make stale starts again before it gets its rights.
    with c.transaction():
        c.execute("SELECT name FROM release.backfill FOR UPDATE")
        for name, rel in c.execute("SELECT name, release FROM release.backfill").fetchall():
            if number(rel) > number(r):
                c.execute("UPDATE release.backfill SET status = 'open', position = 0, differences = 0 WHERE name = %s", (name,))
        c.execute("DELETE FROM release.shut WHERE release = %s", (r,))
        shut = set(column(c, "SELECT release FROM release.shut"))
        give_rights(c, [x for x in (f["newest"], f["previous"]) if x and x not in shut])
        log(c, "back", 0)
    say(f"back to {BUILD}: rights given, the tool is not called")


def forward_checks(f):
    r, prev, mine = ME["release"], ME["previous"], set(ME["migrations"])
    if not f["list"] <= mine:
        refuse(f"this build lacks {sorted(f['list'] - mine)}, which the database has")
    if f["new"]:
        return
    if f["last"] != r:
        if f["last"] != prev:
            refuse(f"the last run was of {f['last']}, not of {prev}: no release is skipped")
        if login(prev) not in f["started"]:
            refuse(f"{prev} has never started on this tenant")
    if ME.get("asks_owner_mark") and not f["mark"]:
        refuse("the owner's password was not changed after the adoption")
    for b in ME.get("needs_backfill", []):
        if f["backfill"].get(b) != "complete":
            refuse(f"the backfill {b} is {f['backfill'].get(b, 'missing')}, not complete")


def shut_out(c, f):
    r, prev = ME["release"], None if f["new"] else ME["previous"]
    # A second run after a first forward run of this release leaves a release that was shut out as it is.
    keep = {login(x) for x in (r, prev) if x and x not in f["shut"]}
    out = [n for n in logins(c) if n not in keep]
    with c.transaction():
        c.execute("UPDATE release.state SET newest = %s, previous = %s, newest_build = %s", (r, prev, BUILD))
        if "keep-rights" not in BREAK:
            take_rights(c, out)
        backup = f"backup_{DB}"
        if one(c, "SELECT count(*) FROM pg_roles WHERE rolname = %s", backup):
            c.execute(sql.SQL("GRANT USAGE ON SCHEMA release TO {0}; GRANT INSERT ON release.copies TO {0}").format(sql.Identifier(backup)))
    pause("after-rights")
    end_sessions(c, out)
    say(f"pair ({r}, {prev}); shut out: {out or 'nobody'}")


def check_copy(c):
    for obj in ME.get("removes", []):
        if ME["_removed"]:
            continue
        row = c.execute("SELECT place, sha256 FROM release.copies WHERE object = %s AND build = %s AND attempt = %s ORDER BY id DESC LIMIT 1", (obj, BUILD, ATTEMPT)).fetchone()
        if not row:
            refuse(f"no compared copy of {obj} from this run")
        path = Path(env("DR_COPIES", "/copies")) / row[0]
        if not path.is_file() or hashlib.sha256(path.read_bytes()).hexdigest() != row[1]:
            refuse(f"the copy of {obj} is gone or has changed: {row[0]}")


def run_tool(c):
    files = tempfile.mkdtemp(prefix="dbrel-")
    try:
        shutil.copy(HERE / "env.py", files)
        os.mkdir(f"{files}/versions")
        wanted = [MIGRATIONS[m]["file"] for m in ME["migrations"]] + (["20260401000001_merge17"] if {"note", "fix"} <= set(ME["migrations"]) else [])
        for w in wanted:
            shutil.copy(HERE / "versions" / f"{w}.py", f"{files}/versions")
        cfg = Config()
        cfg.set_main_option("script_location", files)
        cfg.set_main_option("path_separator", "os")
        engine = sa.create_engine("postgresql+psycopg://", creator=lambda: connect_tool(), poolclass=sa.pool.NullPool)
        with engine.connect() as conn:
            cfg.attributes.update(connection=conn, ids=set(ME["migrations"]))
            for i in range(LOCK_TRIES):
                try:
                    return command.upgrade(cfg, "heads")
                except sa.exc.OperationalError as e:
                    conn.rollback()
                    if not isinstance(e.orig, errors.LockNotAvailable):
                        raise
                    say(f"lock limit reached, try {i + 1} of {LOCK_TRIES}")
                    if i + 1 < LOCK_TRIES:
                        time.sleep(LOCK_PAUSE)
            raise Stop(12, "busy: a table stayed locked")
    finally:
        shutil.rmtree(files, ignore_errors=True)


def connect_tool():
    c = connect()
    limits(c)  # committed: a SET inside a transaction that is rolled back would take every migration with it
    c.autocommit = False
    return c


def migrate(until_shut):
    try:
        lock = connect()
        c = connect()
    except psycopg.OperationalError as e:
        raise Stop(12, f"no connection: {str(e).splitlines()[0]}") from e
    lock.execute("SET client_connection_check_interval = '1s'")
    take_lock(lock, float(env("DR_LOCK_WAIT", "5")))
    limits(c)
    prepare(c)
    f = facts(c)
    ME["_removed"] = "remove" in f["list"]
    if f["newest_build"] and number(BUILD) < number(f["newest_build"]):
        return back(c, f)
    forward_checks(f)
    shut_out(c, f)
    if until_shut:
        return say("shut out; the copy comes next")
    if ME.get("removes") and not f["new"]:
        check_copy(c)
    pause("before-tool")
    if not set(ME["migrations"]) <= f["list"]:
        try:
            run_tool(c)
        except (sa.exc.DBAPIError, psycopg.Error) as e:
            orig = getattr(e, "orig", e)
            if isinstance(orig, (errors.LockNotAvailable, errors.DeadlockDetected, errors.AdminShutdown)) or getattr(orig, "sqlstate", None) is None:
                raise Stop(12, f"busy: {str(orig).splitlines()[0]}") from e
            log(c, "forward", 10)
            raise Stop(10, f"the migration is wrong: {orig.sqlstate} {str(orig).splitlines()[0]}") from e
    missing = set(ME["migrations"]) - set(column(c, "SELECT id FROM release.applied"))
    if missing:
        raise Stop(10, f"the tool ended well and {sorted(missing)} is not in the list")
    pause("before-rights")
    with c.transaction():
        for b in [ME["backfill"]] if ME.get("backfill") else []:
            c.execute("INSERT INTO release.backfill (name, release, status) VALUES (%s, %s, %s) ON CONFLICT DO NOTHING", (b, ME["release"], "complete" if f["new"] else "open"))
        for b in ME.get("needs_backfill", []) if f["new"] else []:
            c.execute("INSERT INTO release.backfill (name, release, status) VALUES (%s, '1.6', 'complete') ON CONFLICT DO NOTHING", (b,))
        shut = set(column(c, "SELECT release FROM release.shut"))
        pair = c.execute("SELECT newest, previous FROM release.state").fetchone()
        give_rights(c, [x for x in pair if x and x not in shut])
        c.execute("UPDATE release.state SET is_new = false")
        log(c, "forward", 0)
    say(f"{BUILD} done")


# --- the backfill ----------------------------------------------------------------------------------

def to_number(code):
    return int(code) if code and code.isdigit() else None


def to_code(n):
    return None if n is None else f"{n:04d}"


def exact(code):
    n = to_number(code)
    return n is not None and to_code(n) == code


def backfill():
    name, r, prev = ME["backfill"], ME["release"], ME["previous"]
    batch, end = int(env("DR_BATCH", "1000")), time.monotonic() + float(env("DR_RUN_SECONDS", "240"))
    c = connect()
    limits(c)
    while time.monotonic() < end:
        with c.transaction():
            b = c.execute("SELECT status, position, differences FROM release.backfill WHERE name = %s FOR UPDATE", (name,)).fetchone()
            f = facts(c)
            if not f["mark"]:
                refuse("the owner's password was not changed after the adoption")
            if not b or f["last"] != r or b[0] == "complete":
                return say(f"nothing to do: last run of {f['last']}, backfill {b[0] if b else 'missing'}")
            status, position, diff = b
            rows = c.execute("SELECT id, code, number FROM app.item WHERE id > %s ORDER BY id LIMIT %s FOR UPDATE", (position, batch)).fetchall()
            for i, code, n in rows:
                if "fill-gaps" in BREAK and n is not None:
                    continue
                if not exact(code):
                    c.execute("INSERT INTO release.kept_code (item, value) VALUES (%s, %s) ON CONFLICT (item, value) DO UPDATE SET settled = false", (i, code))
                if n != to_number(code):
                    c.execute("UPDATE app.item SET number = %s WHERE id = %s", (to_number(code), i))
                    diff += 1
            if rows:
                c.execute("UPDATE release.backfill SET position = %s, differences = %s WHERE name = %s", (rows[-1][0], diff, name))
        if rows:
            pause("after-batch")
            time.sleep(float(env("DR_BATCH_PAUSE", "0")))
            continue
        if status == "open":
            begin_final(c, name, r, prev)
            continue
        with c.transaction():
            c.execute("SELECT 1 FROM release.backfill WHERE name = %s FOR UPDATE", (name,))
            f = facts(c)
            open_values = one(c, "SELECT count(*) FROM release.kept_code WHERE NOT settled")
            rights = one(c, "SELECT count(*) FROM pg_class t JOIN pg_namespace s ON s.oid = t.relnamespace WHERE s.nspname = 'app' AND t.relkind = 'r' AND has_table_privilege(%s, t.oid, 'INSERT, UPDATE, DELETE')", login(prev)) if login(prev) in logins(c) else 0
            good = diff == 0 and open_values == 0 and prev in f["shut"] and rights == 0 and f["backfill"][name] == "final"
            c.execute("UPDATE release.backfill SET status = %s, position = 0, differences = 0 WHERE name = %s", ("complete" if good else "open", name))
        if good:
            return say("complete")
        say(f"not complete: {diff} differences, {open_values} values that a person has to settle")
        if open_values:
            return None
    return say("time is over: the next run goes on")


def begin_final(c, name, r, prev):
    """Shuts the release before out and begins the final pass, under the migrator's lock."""
    lock = connect()
    try:
        take_lock(lock, 5)
        with c.transaction():
            c.execute("SELECT 1 FROM release.backfill WHERE name = %s FOR UPDATE", (name,))
            if facts(c)["last"] != r:
                return
            c.execute("INSERT INTO release.shut VALUES (%s) ON CONFLICT DO NOTHING", (prev,))
            out = [login(prev)] if login(prev) in logins(c) else []
            take_rights(c, out)
        end_sessions(c, out)
        pause("before-final")
        c.execute("UPDATE release.backfill SET status = 'final', position = 0, differences = 0 WHERE name = %s AND status = 'open'", (name,))
        say(f"final pass: {prev} is shut out")
    finally:
        lock.close()


# --- the application -------------------------------------------------------------------------------

class App:
    """What one release writes and reads. It works on the columns that it knows, and on no others."""

    def __init__(self):
        self.shape = ME["shape"]
        if env("DR_USER") != login(ME["release"]):
            raise Stop(3, f"this build is {ME['release']} and got the credential of {env('DR_USER')}")
        self.c = None
        self.started = False

    def conn(self):
        if self.c is None or self.c.closed or self.c.broken:
            self.c = connect()
        return self.c

    def start(self):
        self.conn().execute("INSERT INTO release.started (build) VALUES (%s)", (BUILD,))
        return "started"

    def value(self, q):
        code, n = q.get("code"), q.get("number")
        if code is None:
            code = to_code(n)
        if n is None:
            n = to_number(code)
        if self.shape == "R0":
            if code is None or len(code) > 8:
                raise ValueError("refused: not a code")
        elif self.shape != "R4" and not (exact(code) and len(code) <= 8 and to_number(code) == n):
            raise ValueError("refused: from R1 until R4 only values that both shapes hold exactly")
        elif n is None:
            raise ValueError("refused: not a number")
        status = q.get("status", "active")
        may = {"active", "held"} | ({"paused"} if self.shape in ("R3", "R4") or (self.shape == "R2" and "new-value-early" in BREAK) else set())
        if status not in may:
            raise ValueError(f"refused: {ME['release']} does not write status {status}")
        return code, n, status

    def put(self, q):
        code, n, status = self.value(q)
        cols = {"label": q.get("label"), "status": status}
        if self.shape in ("R0", "R1", "R2"):
            cols["code"] = code
        if self.shape != "R0":
            cols["number"] = n
        names = list(cols)
        c = self.conn()
        if "replace-record" in BREAK:
            c.execute("DELETE FROM app.item WHERE id = %s", (q["id"],))
        wait = "" if not q.get("slow") else "app.item.id IS NOT NULL AND pg_sleep(4) IS NOT NULL AND "
        c.execute(f"INSERT INTO app.item (id, {', '.join(names)}) VALUES (%s{', %s' * len(names)}) ON CONFLICT (id) DO UPDATE SET {', '.join(f'{x} = EXCLUDED.{x}' for x in names)} WHERE {wait}true", (q["id"], *cols.values()))
        return "stored"

    def rows(self):
        reads = "code" if self.shape in ("R0", "R1") and "move-both" not in BREAK else "number"
        out = {}
        for i, label, v, status in self.conn().execute(f"SELECT id, label, {reads}, status FROM app.item ORDER BY id").fetchall():
            if status not in {"active", "held"} | ({"paused"} if self.shape in ("R2", "R3", "R4") else set()):
                raise ValueError(f"cannot read status {status} of item {i}")
            out[str(i)] = {"label": label, "number": to_number(v) if reads == "code" else v, "code": v if reads == "code" else to_code(v), "status": status}
        return out

    def do(self, q):
        op = q["op"]
        if op == "freeze-put":
            os.kill(os.getpid(), signal.SIGSTOP)
            op = "put"
        if op == "put":
            return self.put(q)
        if op == "sql":
            r = self.conn().execute(q["sql"])
            return [list(x) for x in r.fetchall()] if r.description else r.rowcount
        if op == "del":
            return self.conn().execute("DELETE FROM app.item WHERE id = %s", (q["id"],)).rowcount
        if op in ("begin", "commit", "rollback"):
            return self.conn().execute(op).statusmessage
        return {"start": self.start, "rows": self.rows}[op]()


def serve_lines(do):
    for line in sys.stdin:
        try:
            out = {"ok": do(json.loads(line))}
        except Exception as e:  # noqa: BLE001 - every error is an answer
            out = {"error": f"{getattr(e, 'sqlstate', None) or type(e).__name__}: {str(e).splitlines()[0] if str(e) else ''}"}
        say(json.dumps(out, default=str))


def serve():
    app = App()
    stop = []
    signal.signal(signal.SIGTERM, lambda *_: stop.append(1))
    n = 0
    while not stop:
        try:
            if not app.started:
                app.start()
                app.started = True
                say(f"{BUILD} started as {env('DR_USER')}")
                Path("/tmp/ready").touch()
            n += 1
            app.put({"id": 1000 + int(ME["release"].split(".")[1]), "label": BUILD, "number": 1000 + 10 * int(ME["release"].split(".")[1]) + n % 10})
        except Exception as e:  # noqa: BLE001
            say(f"{type(e).__name__} {getattr(e, 'sqlstate', None)}: {str(e).splitlines()[0]}")
        time.sleep(1)


# --- the platform's part and a view of the facts, for the proof ----------------------------------------

class Admin:
    def __init__(self):
        self.held = None

    def conn(self, db=None):
        return connect(user=env("DR_ADMIN"), db=db or DB)

    def reset(self, q):
        with self.conn("postgres") as c:
            c.execute(sql.SQL("DROP DATABASE IF EXISTS {} WITH (FORCE)").format(sql.Identifier(DB)))
            for r in own(column(c, "SELECT rolname::text FROM pg_roles")) + [OWNER]:
                c.execute(sql.SQL("DROP ROLE IF EXISTS {}").format(sql.Identifier(r)))
            c.execute(sql.SQL("CREATE ROLE {} LOGIN PASSWORD {}").format(sql.Identifier(OWNER), sql.Literal(env("DR_PASSWORD"))))
            c.execute(sql.SQL("CREATE DATABASE {0} OWNER {0}").format(sql.Identifier(DB)))
            b = sql.Identifier(f"backup_{DB}")
            c.execute(sql.SQL("DROP ROLE IF EXISTS {0}; CREATE ROLE {0} LOGIN CREATEDB PASSWORD {1}; GRANT pg_read_all_data TO {0}; GRANT CONNECT ON DATABASE {2} TO {0}").format(b, sql.Literal(env("DR_PASSWORD")), sql.Identifier(DB)))
            c.execute(sql.SQL("REVOKE CONNECT ON DATABASE {} FROM PUBLIC").format(sql.Identifier(DB)))
        return "ready"

    def names(self, q):  # the logins of this tenant on the server
        with self.conn("postgres") as c:
            return sorted(own(column(c, "SELECT rolname::text FROM pg_roles")))

    def remove(self, q):  # reset, and then without the tenant
        self.reset(q)
        with self.conn("postgres") as c:
            c.execute(sql.SQL("DROP DATABASE {0} WITH (FORCE); ").format(sql.Identifier(DB)))
            for r in (f"backup_{DB}", OWNER):
                c.execute(sql.SQL("DROP ROLE {}").format(sql.Identifier(r)))
        return "gone"

    def logins(self, q):
        with self.conn() as c:
            for r in q["releases"]:
                n = sql.Identifier(login(r))
                if not one(c, "SELECT count(*) FROM pg_roles WHERE rolname = %s", login(r)):
                    c.execute(sql.SQL("CREATE ROLE {} LOGIN").format(n))
                c.execute(sql.SQL("ALTER ROLE {0} PASSWORD {1}; GRANT {0} TO {2} WITH INHERIT TRUE, SET FALSE; GRANT CONNECT ON DATABASE {3} TO {0}").format(n, sql.Literal(env("DR_PASSWORD")), sql.Identifier(OWNER), sql.Identifier(DB)))
        return "made"

    def holds(self, q):  # what a login has in this database; the right to connect is not in it, but on the server
        with self.conn() as c:
            return column(c, "SELECT pg_describe_object(d.classid, d.objid, d.objsubid) FROM pg_shdepend d JOIN pg_roles r ON r.oid = d.refobjid JOIN pg_database b ON b.oid = d.dbid "
                             "WHERE d.refclassid = 'pg_authid'::regclass AND r.rolname = %s AND b.datname = current_database() ORDER BY 1", login(q["release"]))

    def drop_login(self, q):  # in one transaction: what the platform gave, and the login; nothing that the migrator gave
        with self.conn() as c, c.transaction():
            n = sql.Identifier(login(q["release"]))
            c.execute(sql.SQL("REVOKE CONNECT ON DATABASE {} FROM {}").format(sql.Identifier(DB), n))
            c.execute(sql.SQL("DROP ROLE {}").format(n))
        return "dropped"

    def mark(self, q):
        return self.sql({"sql": "UPDATE release.state SET owner_mark = true"})

    def unmark(self, q):  # as in a database that a person has adopted
        return self.sql({"sql": "UPDATE release.state SET owner_mark = false"})

    def settle(self, q):
        with self.conn() as c, c.transaction():
            c.execute("UPDATE app.item SET code = %s WHERE id = %s", (q["code"], q["id"]))
            return c.execute("UPDATE release.kept_code SET settled = true WHERE item = %s", (q["id"],)).rowcount

    def sql(self, q):
        with self.conn() as c:
            r = c.execute(q["sql"])
            return [list(x) for x in r.fetchall()] if r.description else r.rowcount

    def number(self, q):  # behind the application's back
        with self.conn() as c:
            return c.execute("UPDATE app.item SET number = %s WHERE id = %s", (q["number"], q["id"])).rowcount

    def hold(self, q):
        self.held = self.conn()
        self.held.execute("BEGIN")
        self.held.execute("UPDATE app.item SET label = label WHERE id = %s", (q["id"],))
        return "held"

    def unhold(self, q):
        self.held.close()
        return "free"

    def facts(self, q):
        with self.conn() as c:
            if one(c, "SELECT to_regclass('release.state') IS NULL"):
                return None
            f = facts(c)
            app = one(c, "SELECT to_regclass('app.item') IS NOT NULL")
            has = [n for n in own(column(c, "SELECT rolname::text FROM pg_roles")) if app and one(c, "SELECT has_table_privilege(%s, 'app.item', 'INSERT') OR has_table_privilege(%s, 'app.item', 'UPDATE') OR has_table_privilege(%s, 'app.item', 'SELECT')", n, n, n)]
            b = c.execute("SELECT status, position FROM release.backfill").fetchone()
            return {"pair": [f["newest"], f["previous"]], "newestBuild": f["newest_build"], "isNew": f["new"], "last": f["last"], "list": sorted(f["list"]), "shut": sorted(f["shut"]),
                    "rights": sorted(names.release_of(OWNER, n) for n in has), "backfill": b[0] if b else None, "position": b[1] if b else None,
                    "columns": sorted(column(c, "SELECT column_name::text FROM information_schema.columns WHERE table_schema = 'app' AND table_name = 'item'")),
                    "indexes": sorted(column(c, "SELECT c.relname || CASE WHEN i.indisvalid THEN '' ELSE ' INVALID' END FROM pg_index i JOIN pg_class c ON c.oid = i.indexrelid JOIN pg_class t ON t.oid = i.indrelid WHERE t.relname = 'item'")) if app else [],
                    "copies": one(c, "SELECT count(*) FROM release.copies"), "kept": [list(r) for r in c.execute("SELECT item, value, settled FROM release.kept_code ORDER BY 1, 2").fetchall()],
                    "sessions": {n: k for n, k in c.execute("SELECT usename::text, count(*) FROM pg_stat_activity WHERE usename IS NOT NULL GROUP BY 1").fetchall() if n == OWNER or own([n])}}

    def rows(self, q):
        cols = [x for x in ("code", "number") if x in self.facts({})["columns"]]
        with self.conn() as c:
            return {str(r[0]): dict(zip(["label", "status", *cols], r[1:])) for r in c.execute(f"SELECT id, label, status, {', '.join(cols)} FROM app.item ORDER BY id").fetchall()}

    def snapshot(self, q):
        with self.conn("postgres") as c:
            c.execute(sql.SQL("DROP DATABASE IF EXISTS {0} WITH (FORCE)").format(sql.Identifier(f"moment_{DB}")))
            c.execute("SELECT pg_terminate_backend(pid, 5000) FROM pg_stat_activity WHERE datname = %s", (DB,))
            c.execute(sql.SQL("CREATE DATABASE {0} TEMPLATE {1}").format(sql.Identifier(f"moment_{DB}"), sql.Identifier(DB)))
        return "kept"

    def restore(self, q):
        with self.conn("postgres") as c:
            c.execute(sql.SQL("DROP DATABASE {0} WITH (FORCE)").format(sql.Identifier(DB)))
            c.execute(sql.SQL("ALTER DATABASE {0} RENAME TO {1}").format(sql.Identifier(f"moment_{DB}"), sql.Identifier(DB)))
            c.execute(sql.SQL("ALTER DATABASE {0} OWNER TO {0}").format(sql.Identifier(DB)))
        with self.conn() as c:  # no right comes back with it: the migrator has to give them
            for r in own(column(c, "SELECT rolname::text FROM pg_roles")):
                c.execute(sql.SQL("REVOKE ALL ON ALL TABLES IN SCHEMA app, release FROM {0}; REVOKE ALL (build) ON release.started FROM {0}").format(sql.Identifier(r)))
        return "restored"

    def unique(self, keep):
        with self.conn() as c:
            c.execute("CREATE UNIQUE INDEX ux_code_if_present ON app.item (code) WHERE code IS NOT NULL" if keep else "DROP INDEX app.ux_code_if_present")
        return "done"

    def seed(self, q):  # rows that nobody's rules have looked at
        with self.conn() as c, c.cursor() as k:
            k.executemany("INSERT INTO app.item (id, label, code) VALUES (%s, %s, %s)", [(i, "seed", v) for i, v in q["rows"]])
            return len(q["rows"])

    def do(self, q):
        if q["op"].endswith("-unique-code"):
            return self.unique(q["op"].startswith("keep"))
        return getattr(self, q["op"].replace("-", "_"))(q)


def main():
    verb = sys.argv[1]
    try:
        if verb == "migrate":
            migrate("--until-shut" in sys.argv)
        elif verb == "backfill":
            backfill()
        elif verb == "tool-alone":  # what the native tool does by itself, without the rules of the migrator
            run_tool(connect())
            say("the tool ended without an error")
        elif verb == "app":
            app = App()
            serve_lines(app.do)
        elif verb == "serve":
            serve()
        elif verb == "admin":
            serve_lines(Admin().do)
        else:
            raise Stop(2, f"unknown command {verb}")
    except Stop as e:
        say(e)
        sys.exit(e.code)
    except (errors.LockNotAvailable, psycopg.OperationalError) as e:
        say(f"busy: {str(e).splitlines()[0]}")
        sys.exit(12)


if __name__ == "__main__":
    main()
