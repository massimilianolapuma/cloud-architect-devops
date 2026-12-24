-- Registry of tenant-manager (ADR 0006). Applied at startup when
-- Registry:ApplySchema is true and this very text was not the last one applied; every statement is idempotent.

-- Which schema was applied last, by the digest of this file: a start that finds its own takes no lock on
-- the tables below (RegistrySchema.cs).
CREATE TABLE IF NOT EXISTS registry_schema (
    single     boolean     PRIMARY KEY DEFAULT true CHECK (single),
    digest     text        NOT NULL,
    applied_at timestamptz NOT NULL DEFAULT now()
);
-- And what the tables looked like then: an older dump over them does not touch this table.
ALTER TABLE registry_schema ADD COLUMN IF NOT EXISTS shape text;

-- One row per id for ever: a deleted tenant keeps its row in state 'deleted',
-- and onboarding the same id again raises its generation. Uniqueness of id is
-- the primary key's, never a read before the insert.
CREATE TABLE IF NOT EXISTS tenants (
    id           text        PRIMARY KEY
                 CHECK (id ~ '^[a-z][a-z0-9-]{1,28}[a-z0-9]$' AND position('--' IN id) = 0),
    display_name text        NOT NULL CHECK (length(btrim(display_name)) > 0),
    tier         text        NOT NULL CHECK (tier IN ('standard', 'premium')),
    state        text        NOT NULL CHECK (state IN ('provisioning', 'ready', 'migrating',
                                                       'suspended', 'deleting', 'deleted', 'failed')),
    generation   integer     NOT NULL CHECK (generation > 0),
    updated_at   timestamptz NOT NULL
);

-- The phase of a tier change (design D10): 'copy', then 'retire', then NULL while the
-- state is still 'migrating'; NULL outside a tier change.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS move_phase text CHECK (move_phase IN ('copy', 'retire'));

-- Environment and cluster, both chosen at creation (ADR 0012). Added without a value: a row of an
-- older registry gets one from RegistrySchema, which takes it from an explicit setting and refuses
-- to start without it; only then are the columns NOT NULL.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS env text CHECK (env IN ('dev', 'test', 'preprod', 'prod'));
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS cluster text CHECK (cluster ~ '^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$');

-- Customer or internal unit. Until the class was stored the API took none and every file said customer.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS class text CHECK (class IN ('customer', 'internal'));
UPDATE tenants SET class = 'customer' WHERE class IS NULL;
ALTER TABLE tenants ALTER COLUMN class SET NOT NULL;

-- The release ring (ADR 0009). A row without one gets the default of its tier: it follows from what the
-- row already holds, and a row from before is a customer's.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS ring text CHECK (ring IN ('internal', 'early', 'standard', 'premium'));
UPDATE tenants SET ring = CASE tier WHEN 'premium' THEN 'premium' ELSE 'standard' END WHERE ring IS NULL;
ALTER TABLE tenants ALTER COLUMN ring SET NOT NULL;

-- What the observer saw and when a purge may start (ADR 0006, ADR 0012). suspension_applied_at is
-- NULL while a suspension is only asked for; purge_after is set by the approval of an offboarding;
-- held_since says that the tenant waits for a closed sync window. An offboarding approved before these
-- columns existed has no purge_after and is never purged: a person has to look at it.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS suspension_applied_at timestamptz;
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS purge_after timestamptz;
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS held_since timestamptz;
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS held_reason text;

-- A purge that the comparison after a disaster holds until a person confirms it or two withdraw it
-- (platform recovery). The checks make sure that nothing leaves the suspension, or gives the row
-- another generation, while the mark is there: the change fails instead of losing the purge.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS purge_held_generation integer;
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS purge_held_since timestamptz;
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS purge_held_reason text;
-- The date that the approval had set, while the purge waits: a confirmation never brings it forward.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS purge_not_before timestamptz;
ALTER TABLE tenants DROP CONSTRAINT IF EXISTS tenants_purge_not_before;
ALTER TABLE tenants ADD CONSTRAINT tenants_purge_not_before CHECK (
    purge_not_before IS NULL OR purge_held_generation IS NOT NULL);

-- Who asked to withdraw the purge, until a second person answers. No purge starts meanwhile, not even one
-- that was confirmed before: the check refuses the change of state.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS purge_withdrawal_by text;
ALTER TABLE tenants DROP CONSTRAINT IF EXISTS tenants_purge_withdrawal;
ALTER TABLE tenants ADD CONSTRAINT tenants_purge_withdrawal CHECK (purge_withdrawal_by IS NULL OR state = 'suspended');
ALTER TABLE tenants DROP CONSTRAINT IF EXISTS tenants_purge_held;
ALTER TABLE tenants ADD CONSTRAINT tenants_purge_held CHECK (
    (purge_held_generation IS NULL AND purge_held_since IS NULL AND purge_held_reason IS NULL)
    OR (purge_held_generation IS NOT NULL AND purge_held_generation = generation AND state = 'suspended' AND purge_after IS NULL
        AND purge_held_since IS NOT NULL AND purge_held_reason IS NOT NULL));

-- The tenant's database was dropped by a purge that a recovery then held ('gone'), or nobody can tell
-- ('unknown'). A sync makes an empty database again under the same name, so the check keeps the tenant
-- closed until an offboarder records the restore.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS data_gone text;
ALTER TABLE tenants DROP CONSTRAINT IF EXISTS tenants_data_gone;
ALTER TABLE tenants ADD CONSTRAINT tenants_data_gone CHECK (
    data_gone IS NULL OR (data_gone IN ('gone', 'unknown') AND state IN ('suspended', 'deleting', 'deleted')));

-- Which write of the row this is. What the observer or a recovery decided on a row is written only while
-- the row is still the one that was read. The trigger raises it at every update, whoever writes and
-- whatever changes: updated_at cannot say it, as not every write moves it and two may have the same.
ALTER TABLE tenants ADD COLUMN IF NOT EXISTS version bigint NOT NULL DEFAULT 1;

CREATE OR REPLACE FUNCTION tenants_next_version() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    NEW.version := OLD.version + 1;
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS tenants_version ON tenants;
CREATE TRIGGER tenants_version
    BEFORE UPDATE ON tenants
    FOR EACH ROW EXECUTE FUNCTION tenants_next_version();

-- Append-only: who, what, when, request id, generation, commit SHA, outcome.
CREATE TABLE IF NOT EXISTS tenant_events (
    id         bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tenant_id  text        NOT NULL,
    generation integer     NOT NULL,
    kind       text        NOT NULL,
    subject    text        NOT NULL,
    request_id text        NOT NULL,
    at         timestamptz NOT NULL DEFAULT now(),
    commit_sha text,
    outcome    text        NOT NULL
);

-- What the service observed, for its own events: the evidence of a deletion, the Job that
-- verified a purge, the reason of a failure. Never tenant data, never a credential.
ALTER TABLE tenant_events ADD COLUMN IF NOT EXISTS detail jsonb;

CREATE INDEX IF NOT EXISTS tenant_events_tenant ON tenant_events (tenant_id, generation, id);
CREATE INDEX IF NOT EXISTS tenant_events_commit ON tenant_events (commit_sha) WHERE commit_sha IS NOT NULL;

-- The head of the tenants repository that this registry recorded: the service writes on it and on no other
-- (GitOps/RepositoryHeads.cs). `tables` holds the numbers that PostgreSQL gave to tenants and tenant_events: a
-- dump restored over them makes new ones, and the row counts no more. No row, or an empty `tables`: not recorded.
CREATE TABLE IF NOT EXISTS repository_head (
    single        boolean PRIMARY KEY DEFAULT true CHECK (single),
    tables        text    NOT NULL,
    last_head     text,
    pending_heads text[]  NOT NULL DEFAULT '{}',
    -- The first of two people who confirm a head: which, who, on which tables and when.
    asked_head    text,
    asked_by      text,
    asked_tables  text,
    asked_at      timestamptz
);

CREATE OR REPLACE FUNCTION tenant_events_append_only() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
    RAISE EXCEPTION 'tenant_events is append-only: % refused', TG_OP;
END;
$$;

DROP TRIGGER IF EXISTS tenant_events_no_change ON tenant_events;
CREATE TRIGGER tenant_events_no_change
    BEFORE UPDATE OR DELETE ON tenant_events
    FOR EACH ROW EXECUTE FUNCTION tenant_events_append_only();

DROP TRIGGER IF EXISTS tenant_events_no_truncate ON tenant_events;
CREATE TRIGGER tenant_events_no_truncate
    BEFORE TRUNCATE ON tenant_events
    FOR EACH STATEMENT EXECUTE FUNCTION tenant_events_append_only();

-- One entry per change of the GitOps repository; the worker (Task 9) turns
-- each into one commit and sets processed_at.
CREATE TABLE IF NOT EXISTS outbox (
    id           bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tenant_id    text        NOT NULL REFERENCES tenants (id),
    generation   integer     NOT NULL,
    kind         text        NOT NULL CHECK (kind IN ('onboard', 'change-tier', 'change-ring', 'suspend', 'resume', 'purge')),
    created_at   timestamptz NOT NULL DEFAULT now(),
    processed_at timestamptz
);

CREATE INDEX IF NOT EXISTS outbox_pending ON outbox (id) WHERE processed_at IS NULL;

-- An outbox made before the ring knows one kind less.
ALTER TABLE outbox DROP CONSTRAINT IF EXISTS outbox_kind_check;
ALTER TABLE outbox ADD CONSTRAINT outbox_kind_check
    CHECK (kind IN ('onboard', 'change-tier', 'change-ring', 'suspend', 'resume', 'purge'));
