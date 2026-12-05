-- SQL Server 2022 setup for the tenant-data proof. Run once per run as sa:
--   sqlcmd -C -S 127.0.0.1 -U sa -d master -I -b < setup.sql
-- $(PW_...) are sqlcmd scripting variables resolved from the environment;
-- no password is stored in this file.
--
-- Part 1, the recommendation: one database per tenant, one login per tenant
-- with a user in its own database only. Part 2, the deviation: shared tables
-- with a security policy (filter predicate plus AFTER INSERT and AFTER UPDATE
-- block predicates) and a column DENY on tenant_id.
SET NOCOUNT ON;
GO

-- ---------------------------------------------------------------------------
-- Part 1: database per tenant
-- ---------------------------------------------------------------------------
CREATE DATABASE tenant_a;
CREATE DATABASE tenant_b;
GO
CREATE LOGIN tenant_a WITH PASSWORD = N'$(PW_TENANT_A)', DEFAULT_DATABASE = tenant_a, CHECK_EXPIRATION = OFF;
CREATE LOGIN tenant_b WITH PASSWORD = N'$(PW_TENANT_B)', DEFAULT_DATABASE = tenant_b, CHECK_EXPIRATION = OFF;
GO

USE tenant_a;
GO
CREATE TABLE dbo.items (
  id        int IDENTITY PRIMARY KEY,
  tenant_id nvarchar(64)  NOT NULL,  -- kept in every tier, so a database can move
  payload   nvarchar(200) NOT NULL
);
INSERT INTO dbo.items (tenant_id, payload) VALUES (N'a', N'a-1'), (N'a', N'a-2'), (N'a', N'a-3');
-- The login gets a user in this database only.
CREATE USER tenant_a FOR LOGIN tenant_a;
GRANT SELECT, INSERT ON dbo.items TO tenant_a;
GO

USE tenant_b;
GO
CREATE TABLE dbo.items (
  id        int IDENTITY PRIMARY KEY,
  tenant_id nvarchar(64)  NOT NULL,
  payload   nvarchar(200) NOT NULL
);
INSERT INTO dbo.items (tenant_id, payload) VALUES (N'b', N'b-1'), (N'b', N'b-2');
CREATE USER tenant_b FOR LOGIN tenant_b;
GRANT SELECT, INSERT ON dbo.items TO tenant_b;
GO

-- ---------------------------------------------------------------------------
-- Part 2: shared tables with row-level security (the deviation)
-- ---------------------------------------------------------------------------
USE master;
GO
CREATE DATABASE shared;
GO
CREATE LOGIN app_user  WITH PASSWORD = N'$(PW_APP_USER)',  DEFAULT_DATABASE = shared, CHECK_EXPIRATION = OFF;
CREATE LOGIN app_probe WITH PASSWORD = N'$(PW_APP_PROBE)', DEFAULT_DATABASE = shared, CHECK_EXPIRATION = OFF;
GO

USE shared;
GO
CREATE TABLE dbo.items (
  id        int IDENTITY PRIMARY KEY,
  tenant_id nvarchar(64)  NOT NULL,
  payload   nvarchar(200) NOT NULL
);
-- Seeded by sa before the policy exists.
INSERT INTO dbo.items (tenant_id, payload)
VALUES (N'a', N'a-1'), (N'a', N'a-2'), (N'a', N'a-3'), (N'b', N'b-1'), (N'b', N'b-2');
GO

-- The predicate and the policy live in their own schema, which the
-- application users cannot alter.
CREATE SCHEMA security;
GO
CREATE FUNCTION security.fn_tenant_predicate (@tenant_id nvarchar(64))
  RETURNS TABLE
  WITH SCHEMABINDING
AS
  RETURN SELECT 1 AS allowed
  WHERE @tenant_id = CAST(SESSION_CONTEXT(N'tenant_id') AS nvarchar(64));
GO
-- Filter: other tenants' rows are invisible to SELECT, UPDATE and DELETE.
-- Block AFTER INSERT and AFTER UPDATE: no write may leave a row of another
-- tenant. BEFORE UPDATE and BEFORE DELETE are not needed: the filter already
-- hides other tenants' rows from UPDATE and DELETE.
CREATE SECURITY POLICY security.tenant_policy
  ADD FILTER PREDICATE security.fn_tenant_predicate(tenant_id) ON dbo.items,
  ADD BLOCK PREDICATE security.fn_tenant_predicate(tenant_id) ON dbo.items AFTER INSERT,
  ADD BLOCK PREDICATE security.fn_tenant_predicate(tenant_id) ON dbo.items AFTER UPDATE
  WITH (STATE = ON);
GO

-- app_user: the application. Not dbo, not db_owner, no ALTER ANY SECURITY
-- POLICY, no ALTER on schema security, and tenant_id cannot be updated.
CREATE USER app_user FOR LOGIN app_user;
GRANT SELECT, INSERT, UPDATE ON dbo.items TO app_user;
DENY UPDATE ON dbo.items (tenant_id) TO app_user;
-- app_probe: the same grants without the column DENY, so that the AFTER
-- UPDATE block predicate is tested on its own.
CREATE USER app_probe FOR LOGIN app_probe;
GRANT SELECT, INSERT, UPDATE ON dbo.items TO app_probe;
GO

-- The application sets the tenant once per session or unit of work, read-only:
--   EXEC sp_set_session_context N'tenant_id', N'<tenant>', @read_only = 1;
