-- The same facts as postgres.sql. SQL Server has no right to insert one column only, so a check makes the
-- login in a start row the session's own.
IF SCHEMA_ID('release') IS NULL EXEC('CREATE SCHEMA release');
IF SCHEMA_ID('app') IS NULL EXEC('CREATE SCHEMA app');
CREATE TABLE release.state (one int PRIMARY KEY CHECK (one = 1), newest varchar(20), previous varchar(20), newest_build varchar(20), is_new bit NOT NULL DEFAULT 0, owner_mark bit NOT NULL DEFAULT 0);
CREATE TABLE release.log (id bigint IDENTITY PRIMARY KEY, release varchar(20) NOT NULL, build varchar(20) NOT NULL, attempt int NOT NULL, direction varchar(10) NOT NULL, result int NOT NULL, at datetime2 NOT NULL DEFAULT sysutcdatetime());
CREATE TABLE release.started (id bigint IDENTITY PRIMARY KEY, login sysname NOT NULL DEFAULT suser_sname() CHECK (login = suser_sname()), build varchar(20) NOT NULL, at datetime2 NOT NULL DEFAULT sysutcdatetime());
CREATE TABLE release.backfill (name varchar(50) PRIMARY KEY, release varchar(20) NOT NULL, status varchar(10) NOT NULL CHECK (status IN ('open', 'final', 'complete')), position bigint NOT NULL DEFAULT 0, differences bigint NOT NULL DEFAULT 0);
CREATE TABLE release.shut (release varchar(20) PRIMARY KEY);
CREATE TABLE release.kept_code (item bigint NOT NULL, value varchar(50) NOT NULL, settled bit NOT NULL DEFAULT 0, PRIMARY KEY (item, value));
CREATE TABLE release.copies (id bigint IDENTITY PRIMARY KEY, object varchar(100) NOT NULL, build varchar(20) NOT NULL, attempt int NOT NULL, place varchar(400) NOT NULL, sha256 varchar(64) NOT NULL, expires date NOT NULL, at datetime2 NOT NULL DEFAULT sysutcdatetime());
