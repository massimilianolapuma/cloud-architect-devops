-- PostgreSQL 17 setup for the tenant-data proof. Run once per run by the
-- image's superuser over the local socket:
--   psql -X -U postgres -d postgres -v ON_ERROR_STOP=1 < setup.sql
-- Passwords come from the environment of that psql (\getenv), never from
-- this file.
--
-- Part 1, the recommendation: one database per tenant, one role per tenant,
-- CONNECT revoked from PUBLIC. Part 2, the deviation: shared tables with
-- row-level security and the tenant set per transaction.

\getenv pw_tenant_a PW_TENANT_A
\getenv pw_tenant_b PW_TENANT_B
\getenv pw_app_owner PW_APP_OWNER
\getenv pw_app_rw PW_APP_RW

-- ---------------------------------------------------------------------------
-- Part 1: database per tenant
-- ---------------------------------------------------------------------------

CREATE ROLE tenant_a LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD :'pw_tenant_a';
CREATE ROLE tenant_b LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD :'pw_tenant_b';

CREATE DATABASE tenant_a;
CREATE DATABASE tenant_b;
-- Every role may connect to a new database until this is revoked.
REVOKE CONNECT ON DATABASE tenant_a FROM PUBLIC;
REVOKE CONNECT ON DATABASE tenant_b FROM PUBLIC;
GRANT CONNECT ON DATABASE tenant_a TO tenant_a;
GRANT CONNECT ON DATABASE tenant_b TO tenant_b;

-- A database where CONNECT is left as PostgreSQL creates it (the default).
CREATE DATABASE open_c;

\connect tenant_a
CREATE TABLE public.items (
  id        integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  tenant_id text NOT NULL,   -- kept in every tier, so a database can move
  payload   text NOT NULL
);
INSERT INTO public.items (tenant_id, payload) VALUES ('a', 'a-1'), ('a', 'a-2'), ('a', 'a-3');
GRANT SELECT, INSERT, UPDATE, DELETE ON public.items TO tenant_a;

\connect tenant_b
CREATE TABLE public.items (
  id        integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  tenant_id text NOT NULL,
  payload   text NOT NULL
);
INSERT INTO public.items (tenant_id, payload) VALUES ('b', 'b-1'), ('b', 'b-2');
GRANT SELECT, INSERT, UPDATE, DELETE ON public.items TO tenant_b;

-- ---------------------------------------------------------------------------
-- Part 2: shared tables with row-level security (the deviation)
-- ---------------------------------------------------------------------------

\connect postgres
-- The table owner is not a superuser; the application role is neither the
-- owner nor allowed to bypass row-level security.
CREATE ROLE app_owner LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD :'pw_app_owner';
CREATE ROLE app_rw    LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS PASSWORD :'pw_app_rw';
CREATE DATABASE shared;
REVOKE CONNECT ON DATABASE shared FROM PUBLIC;
GRANT CONNECT ON DATABASE shared TO app_owner, app_rw;

\connect shared
CREATE TABLE public.items (
  id        integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  tenant_id text NOT NULL,
  payload   text NOT NULL
);
-- Seeded by the superuser before the policy exists.
INSERT INTO public.items (tenant_id, payload)
VALUES ('a', 'a-1'), ('a', 'a-2'), ('a', 'a-3'), ('b', 'b-1'), ('b', 'b-2');
ALTER TABLE public.items OWNER TO app_owner;

ALTER TABLE public.items ENABLE ROW LEVEL SECURITY;
-- FORCE: the policy applies to the table owner too.
ALTER TABLE public.items FORCE ROW LEVEL SECURITY;

-- One policy for all commands. With no WITH CHECK clause, USING also checks
-- the rows that INSERT and UPDATE write. NULLIF: neither an unset (NULL) nor
-- an empty setting matches a tenant.
CREATE POLICY tenant_isolation ON public.items
  USING (tenant_id = NULLIF(current_setting('app.tenant_id', true), ''));

GRANT SELECT, INSERT, UPDATE ON public.items TO app_rw;

-- The application sets the tenant inside each transaction only:
--   BEGIN;
--   SELECT set_config('app.tenant_id', '<tenant>', true);  -- true = this transaction
--   ...
--   COMMIT;
