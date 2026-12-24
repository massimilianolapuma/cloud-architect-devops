-- The facts that the migrator keeps in the tenant's database. The owner writes them; an application login
-- reads the pair, the list, the backfills and the copies, and may only insert its start row: it gets the
-- right on the column "build" alone, so the login in the row is always its own.
CREATE SCHEMA IF NOT EXISTS release;
CREATE TABLE IF NOT EXISTS release.state (one int PRIMARY KEY CHECK (one = 1), newest text, previous text, newest_build text, is_new boolean NOT NULL DEFAULT false, owner_mark boolean NOT NULL DEFAULT false);
CREATE TABLE IF NOT EXISTS release.log (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, release text NOT NULL, build text NOT NULL, attempt int NOT NULL, direction text NOT NULL, result int NOT NULL, at timestamptz NOT NULL DEFAULT clock_timestamp());
CREATE TABLE IF NOT EXISTS release.applied (id text PRIMARY KEY, at timestamptz NOT NULL DEFAULT clock_timestamp());
CREATE TABLE IF NOT EXISTS release.started (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, login text NOT NULL DEFAULT current_user, build text NOT NULL, at timestamptz NOT NULL DEFAULT clock_timestamp());
CREATE TABLE IF NOT EXISTS release.backfill (name text PRIMARY KEY, release text NOT NULL, status text NOT NULL CHECK (status IN ('open', 'final', 'complete')), position bigint NOT NULL DEFAULT 0, differences bigint NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS release.shut (release text PRIMARY KEY);
CREATE TABLE IF NOT EXISTS release.kept_code (item bigint NOT NULL, value text NOT NULL, settled boolean NOT NULL DEFAULT false, PRIMARY KEY (item, value));
CREATE TABLE IF NOT EXISTS release.copies (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, object text NOT NULL, build text NOT NULL, attempt int NOT NULL, place text NOT NULL, sha256 text NOT NULL, expires date NOT NULL, at timestamptz NOT NULL DEFAULT clock_timestamp());
