-- ============================================================================
-- 0001: the engine's schema exactly as it was imported (see docs/REUSE.md): its tables, functions, views and grants,
-- with the comments rewritten. Never edited: 0002 turns its host-specific values into generic ones, and both arrive in
-- the same commit, so no build carries this script without the next.
-- ============================================================================

-- ============================================================================
-- tables
-- ============================================================================
-- ============================================================================
-- Support: schema, roles, tables
-- ============================================================================
-- The support engine's records live in their own schema, `support`, in the community database, apart from the
-- community bots' own tables in `public`. Nothing here references a `public` table or a platform table.
--
-- Who owns what:
--   support_owner NOLOGIN. Owns the schema and every object in it, so the SECURITY DEFINER functions run with
--                   rights on this schema only (never the cluster superuser's).
--   support_runtime NOLOGIN group. USAGE on the schema, EXECUTE on support.fn_*, SELECT on support.vw_* (granted by
--                   views/03_support_grants.sql, the last file), nothing on any table and nothing on `public`.
--                   The service's login (SUPPORT_DB_USER) is created by the owner's rotation step and granted this
--                   role; the migration never creates a login and never sets a password (no secret in a replay).
--
-- Every tenant-scoped table carries tenant_id, and a child references its parent through (tenant_id, id), so a row
-- can never point at another tenant's ticket, message or category. Every unique constraint includes tenant_id, except
-- where names a deliberately global one (support_identities, the live channel binding).
--
-- Replayed on every boot (the boot migration), also while the service is serving, so every statement is idempotent
-- and an existing object costs catalog reads only: indexes and triggers are created through support_ensure (no
-- SHARE lock on a live table when the index already exists), roles and ownership are changed only when they differ.
-- ============================================================================

-- ----------------------------------------------------------------------------
-- Roles (cluster-wide: several scratch databases replay this at once on a test server, so a concurrent CREATE ROLE
-- is caught rather than failing the replay).
-- ----------------------------------------------------------------------------
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'support_owner') THEN
        BEGIN
            CREATE ROLE support_owner NOLOGIN;
        EXCEPTION WHEN duplicate_object OR unique_violation THEN
            NULL;
        END;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'support_runtime') THEN
        BEGIN
            CREATE ROLE support_runtime NOLOGIN;
        EXCEPTION WHEN duplicate_object OR unique_violation THEN
            NULL;
        END;
    END IF;
    -- Neither may ever log in, nor be more than a plain role: a login is a separate role granted support_runtime.
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'support_owner'
               AND (rolcanlogin OR rolsuper OR rolcreaterole OR rolcreatedb OR rolbypassrls)) THEN
        ALTER ROLE support_owner NOLOGIN NOSUPERUSER NOCREATEROLE NOCREATEDB NOBYPASSRLS;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'support_runtime'
               AND (rolcanlogin OR rolsuper OR rolcreaterole OR rolcreatedb OR rolbypassrls)) THEN
        ALTER ROLE support_runtime NOLOGIN NOSUPERUSER NOCREATEROLE NOCREATEDB NOBYPASSRLS;
    END IF;
END $$;

-- ----------------------------------------------------------------------------
-- Schema
-- ----------------------------------------------------------------------------
CREATE SCHEMA IF NOT EXISTS support AUTHORIZATION support_owner;

DO $$
BEGIN
    IF (SELECT nspowner::regrole::text FROM pg_namespace WHERE nspname = 'support') <> 'support_owner' THEN
        ALTER SCHEMA support OWNER TO support_owner;
    END IF;
    -- Nothing reaches the schema by default; support_runtime gets USAGE and nothing else on it.
    IF has_schema_privilege('public', 'support', 'USAGE') OR has_schema_privilege('public', 'support', 'CREATE') THEN
        REVOKE ALL ON SCHEMA support FROM PUBLIC;
    END IF;
    IF NOT has_schema_privilege('support_runtime', 'support', 'USAGE') THEN
        GRANT USAGE ON SCHEMA support TO support_runtime;
    END IF;
    IF has_schema_privilege('support_runtime', 'support', 'CREATE') THEN
        REVOKE CREATE ON SCHEMA support FROM support_runtime;
    END IF;
END $$;

-- A function support_owner creates is not executable by PUBLIC (PostgreSQL's default grants EXECUTE to PUBLIC; a
-- per-schema default can't take a global one away, so this is the role-wide default). views/03_support_grants.sql
-- also revokes it explicitly from every function, for one created before this default existed.
ALTER DEFAULT PRIVILEGES FOR ROLE support_owner REVOKE EXECUTE ON FUNCTIONS FROM PUBLIC;

-- Everything below is created by support_owner, so it owns it. RESET ROLE at the end of this file.
SET ROLE support_owner;

-- Runs p_ddl unless the relation (index) p_relname already exists in schema support: a replay over a live table takes
-- no lock for an index that is already there.
CREATE OR REPLACE FUNCTION support.support_ensure(p_relname TEXT, p_ddl TEXT)
RETURNS VOID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF to_regclass('support.' || p_relname) IS NULL THEN
        EXECUTE p_ddl;
    END IF;
END;
$$;

-- Runs p_ddl unless trigger p_trigger already exists on support.p_table.
CREATE OR REPLACE FUNCTION support.support_ensure_trigger(p_table TEXT, p_trigger TEXT, p_ddl TEXT)
RETURNS VOID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_trigger tg
        WHERE tg.tgrelid = ('support.' || p_table)::regclass
          AND tg.tgname = p_trigger
          AND NOT tg.tgisinternal
    ) THEN
        EXECUTE p_ddl;
    END IF;
END;
$$;

-- ----------------------------------------------------------------------------
-- Tenants
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_tenants (
    id                          UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    key                         TEXT        NOT NULL,
    kind                        TEXT        NOT NULL,
    guild_id                    BIGINT      NULL,
    state                       TEXT        NOT NULL DEFAULT 'provisioning',
    discoverable                BOOLEAN     NOT NULL DEFAULT FALSE,
    -- Who may act here: an identity whose issuer equals this value. NULL until the service sets it at startup
    -- (fn_set_tenant_issuer), never seeded; set once, a change is a reviewed migration.
    identity_issuer             TEXT        NULL,
    capability_source           TEXT        NOT NULL,
    attachment_ceiling_bytes    BIGINT      NOT NULL,
    -- The next ticket number a new ticket takes. On activation it moves past every ingested legacy number.
    next_number                 BIGINT      NOT NULL DEFAULT 1,
    created_at                  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at                  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    activated_at                TIMESTAMPTZ NULL,
    CONSTRAINT support_tenants_key_unique UNIQUE (key),
    CONSTRAINT support_tenants_key_format CHECK (key ~ '^[a-z0-9][a-z0-9-]{0,31}$'),
    CONSTRAINT support_tenants_kind_check CHECK (kind IN ('eod_reserved', 'community')),
    CONSTRAINT support_tenants_state_check CHECK (state IN ('provisioning', 'active', 'suspended')),
    CONSTRAINT support_tenants_capability_source_check CHECK (capability_source IN ('eod_adapter', 'members')),
    -- The integrated tenant is guild-less, never discoverable, and takes its capabilities from the adapter; a
    -- tenant with that shape is the integrated tenant.
    CONSTRAINT support_tenants_reserved_shape CHECK (
        (kind = 'eod_reserved') = (guild_id IS NULL AND discoverable = FALSE AND capability_source = 'eod_adapter')),
    CONSTRAINT support_tenants_guild_positive CHECK (guild_id IS NULL OR guild_id > 0),
    CONSTRAINT support_tenants_issuer_nonblank CHECK (identity_issuer IS NULL OR btrim(identity_issuer) <> ''),
    CONSTRAINT support_tenants_ceiling_positive CHECK (attachment_ceiling_bytes > 0),
    CONSTRAINT support_tenants_next_number_positive CHECK (next_number >= 1),
    CONSTRAINT support_tenants_activated_when_left_provisioning CHECK (state = 'provisioning' OR activated_at IS NOT NULL)
);

COMMENT ON TABLE support.support_tenants IS
    'A support tenant: the one guild-less eod_reserved row (key eod) or a community server. Its identity_issuer names who may act in it.';

-- One integrated tenant, ever.
SELECT support.support_ensure('ux_support_tenants_one_reserved',
    'CREATE UNIQUE INDEX ux_support_tenants_one_reserved ON support.support_tenants (kind) WHERE kind = ''eod_reserved''');
-- The tenant comes from the issuer, so an issuer names at most one tenant.
SELECT support.support_ensure('ux_support_tenants_identity_issuer',
    'CREATE UNIQUE INDEX ux_support_tenants_identity_issuer ON support.support_tenants (identity_issuer) WHERE identity_issuer IS NOT NULL');

-- The integrated tenant. DO NOTHING, never DO UPDATE: state and identity_issuer move after the seed, and a replay must
-- not put them back. 50 MB per file (today's top tier, in the 1024² megabytes ticket uploads count in).
INSERT INTO support.support_tenants
    (id, key, kind, guild_id, state, discoverable, identity_issuer, capability_source, attachment_ceiling_bytes)
VALUES
    ('e0d00000-0000-4000-8000-000000000001', 'eod', 'eod_reserved', NULL, 'provisioning', FALSE, NULL, 'eod_adapter',
     50 * 1024 * 1024)
ON CONFLICT (key) DO NOTHING;

-- ----------------------------------------------------------------------------
-- Identities: global, a person is one identity; what they may do is per tenant.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_identities (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    issuer                  TEXT        NOT NULL,
    subject                 TEXT        NOT NULL,
    display_name            TEXT        NULL,
    display_refreshed_at    TIMESTAMPTZ NULL,
    erased_at               TIMESTAMPTZ NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_identities_issuer_subject_unique UNIQUE (issuer, subject),
    CONSTRAINT support_identities_nonblank CHECK (btrim(issuer) <> '' AND btrim(subject) <> ''),
    -- Erasure keeps the row (every ticket, message and event still points at it) and replaces who it was: the subject
    -- becomes the erased:<id> sentinel and the name goes.
    CONSTRAINT support_identities_erased_shape CHECK (
        erased_at IS NULL OR (subject = 'erased:' || id::text AND display_name IS NULL)),
    CONSTRAINT support_identities_sentinel_only_when_erased CHECK (
        erased_at IS NOT NULL OR subject NOT LIKE 'erased:%')
);

COMMENT ON TABLE support.support_identities IS
    'A person as (issuer, subject). Erased in place: subject erased:<id>, no display name. Merged: merged_into names who they became.';

-- Merged (identities/merge,: the platform's orphan-account merge). A merged identity keeps its row and every row that
-- points at it (messages, events: history is never rewritten); merged_into names the identity it became, and reads
-- resolve through it (fn_support_ensure_identity, the vw_* author/actor columns). One level only: the merge resolves a
-- target that is itself merged and re-points the identities merged into the source (flatten), so a read resolves in one
-- hop. Added after the table, guarded on the catalog, so a replay over the live table takes no lock (the
-- support_deliveries recipient shape below).
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_attribute
                   WHERE attrelid = 'support.support_identities'::regclass AND attname = 'merged_into'
                     AND NOT attisdropped) THEN
        ALTER TABLE support.support_identities
            ADD COLUMN merged_into UUID NULL REFERENCES support.support_identities (id);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_attribute
                   WHERE attrelid = 'support.support_identities'::regclass AND attname = 'merged_at'
                     AND NOT attisdropped) THEN
        ALTER TABLE support.support_identities ADD COLUMN merged_at TIMESTAMPTZ NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conrelid = 'support.support_identities'::regclass
                     AND conname = 'support_identities_not_merged_into_self') THEN
        ALTER TABLE support.support_identities
            ADD CONSTRAINT support_identities_not_merged_into_self CHECK (merged_into <> id);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conrelid = 'support.support_identities'::regclass
                     AND conname = 'support_identities_merged_stamp') THEN
        ALTER TABLE support.support_identities
            ADD CONSTRAINT support_identities_merged_stamp CHECK ((merged_into IS NULL) = (merged_at IS NULL));
    END IF;
END $$;

-- The flatten and erasure's sweep of the identities merged into a person read by it.
SELECT support.support_ensure('ix_support_identities_merged_into',
    'CREATE INDEX ix_support_identities_merged_into ON support.support_identities (merged_into) '
    || 'WHERE merged_into IS NOT NULL');

-- ----------------------------------------------------------------------------
-- Categories. Soft delete only (is_active).
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_categories (
    id                  UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id           UUID        NOT NULL REFERENCES support.support_tenants (id),
    name                TEXT        NOT NULL,
    description         TEXT        NULL,
    emoji               TEXT        NULL,
    is_active           BOOLEAN     NOT NULL DEFAULT TRUE,
    sort_order          INTEGER     NOT NULL DEFAULT 0,
    default_priority    TEXT        NOT NULL DEFAULT 'normal',
    -- Whether new tickets from requesters (web, Discord, Echo Guide intake) may be filed in it. Staff-created and
    -- security-report tickets ignore it. FALSE for the categories filed reports replaced.
    accepts_intake      BOOLEAN     NOT NULL DEFAULT TRUE,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_categories_tenant_name_unique UNIQUE (tenant_id, name),
    CONSTRAINT support_categories_tenant_id_unique UNIQUE (tenant_id, id),
    CONSTRAINT support_categories_name_length CHECK (char_length(btrim(name)) BETWEEN 1 AND 100),
    CONSTRAINT support_categories_description_length CHECK (description IS NULL OR char_length(description) <= 500),
    CONSTRAINT support_categories_emoji_length CHECK (emoji IS NULL OR char_length(emoji) <= 32),
    CONSTRAINT support_categories_priority_check CHECK (default_priority IN ('low', 'normal', 'high', 'urgent'))
);

COMMENT ON TABLE support.support_categories IS 'Ticket categories per tenant; soft delete only (is_active).';

-- ----------------------------------------------------------------------------
-- Tickets
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_tickets (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL REFERENCES support.support_tenants (id),
    number                  BIGINT      NOT NULL,
    category_id             UUID        NULL,
    requester_identity_id   UUID        NOT NULL REFERENCES support.support_identities (id),
    assignee_identity_id    UUID        NULL REFERENCES support.support_identities (id),
    status                  TEXT        NOT NULL DEFAULT 'open',
    priority                TEXT        NOT NULL DEFAULT 'normal',
    subject                 TEXT        NOT NULL,
    -- Where the ticket was opened, as today (immutable).
    origin                  TEXT        NOT NULL,
    created_via             TEXT        NOT NULL,
    migrated                BOOLEAN     NOT NULL DEFAULT FALSE,
    identity_mode           TEXT        NOT NULL DEFAULT 'identified',
    -- Set once and never cleared: any Discord origin, binding or message (erasure treats it differently).
    discord_tainted         BOOLEAN     NOT NULL DEFAULT FALSE,
    legal_hold_until        TIMESTAMPTZ NULL,
    legal_hold_reason       TEXT        NULL,
    closed_at               TIMESTAMPTZ NULL,
    closed_by_identity_id   UUID        NULL REFERENCES support.support_identities (id),
    -- The requester's create key: the same clientRequestId (or filing idempotencyKey) yields the same ticket.
    client_request_id       TEXT        NULL,
    -- A requester's pending "request reopen" on a closed ticket (one at a time).
    reopen_requested_at     TIMESTAMPTZ NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    -- The requester was erased: no reopen.
    redacted_at             TIMESTAMPTZ NULL,
    CONSTRAINT support_tickets_tenant_number_unique UNIQUE (tenant_id, number),
    CONSTRAINT support_tickets_tenant_id_unique UNIQUE (tenant_id, id),
    CONSTRAINT support_tickets_category_fk FOREIGN KEY (tenant_id, category_id)
        REFERENCES support.support_categories (tenant_id, id),
    CONSTRAINT support_tickets_number_positive CHECK (number > 0),
    CONSTRAINT support_tickets_status_check CHECK (status IN ('open', 'in_progress', 'waiting', 'resolved', 'closed')),
    CONSTRAINT support_tickets_priority_check CHECK (priority IN ('low', 'normal', 'high', 'urgent')),
    CONSTRAINT support_tickets_subject_length CHECK (char_length(subject) BETWEEN 1 AND 300),
    CONSTRAINT support_tickets_origin_check CHECK (origin IN ('web', 'discord')),
    CONSTRAINT support_tickets_created_via_check CHECK (
        created_via IN ('web', 'discord', 'intake', 'security_report', 'staff')),
    CONSTRAINT support_tickets_identity_mode_check CHECK (
        identity_mode IN ('identified', 'staff_hidden', 'requester_hidden', 'both_hidden')),
    CONSTRAINT support_tickets_discord_origin_is_tainted CHECK (origin <> 'discord' OR discord_tainted),
    CONSTRAINT support_tickets_reopen_request_only_when_closed CHECK (reopen_requested_at IS NULL OR status = 'closed'),
    CONSTRAINT support_tickets_client_request_id_length CHECK (
        client_request_id IS NULL OR char_length(client_request_id) BETWEEN 1 AND 128),
    CONSTRAINT support_tickets_legal_hold_reason_length CHECK (
        legal_hold_reason IS NULL OR char_length(legal_hold_reason) <= 500)
);

COMMENT ON TABLE support.support_tickets IS
    'A ticket in a tenant, numbered per tenant (a migrated ticket keeps its legacy id as its number).';

SELECT support.support_ensure('ux_support_tickets_client_request',
    'CREATE UNIQUE INDEX ux_support_tickets_client_request ON support.support_tickets '
    || '(tenant_id, requester_identity_id, client_request_id) WHERE client_request_id IS NOT NULL');
SELECT support.support_ensure('ix_support_tickets_requester',
    'CREATE INDEX ix_support_tickets_requester ON support.support_tickets (tenant_id, requester_identity_id, updated_at DESC)');
SELECT support.support_ensure('ix_support_tickets_status',
    'CREATE INDEX ix_support_tickets_status ON support.support_tickets (tenant_id, status, updated_at DESC)');
SELECT support.support_ensure('ix_support_tickets_updated',
    'CREATE INDEX ix_support_tickets_updated ON support.support_tickets (tenant_id, updated_at DESC)');
SELECT support.support_ensure('ix_support_tickets_assignee',
    'CREATE INDEX ix_support_tickets_assignee ON support.support_tickets (tenant_id, assignee_identity_id) '
    || 'WHERE assignee_identity_id IS NOT NULL');
SELECT support.support_ensure('ix_support_tickets_closed_by',
    'CREATE INDEX ix_support_tickets_closed_by ON support.support_tickets (closed_by_identity_id) '
    || 'WHERE closed_by_identity_id IS NOT NULL');

-- What a ticket is never changes: tenant, number, origin, how it was created, whether it was migrated. And the Discord
-- taint is permanent.
CREATE OR REPLACE FUNCTION support.tg_support_tickets_guard()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF NEW.tenant_id <> OLD.tenant_id OR NEW.number <> OLD.number OR NEW.origin <> OLD.origin
       OR NEW.created_via <> OLD.created_via OR NEW.migrated <> OLD.migrated THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'ticket_immutable_column',
            DETAIL = 'tenant_id, number, origin, created_via and migrated never change.';
    END IF;
    IF OLD.discord_tainted AND NOT NEW.discord_tainted THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'discord_taint_is_permanent';
    END IF;
    RETURN NEW;
END;
$$;

SELECT support.support_ensure_trigger('support_tickets', 'trg_support_tickets_guard',
    'CREATE TRIGGER trg_support_tickets_guard BEFORE UPDATE ON support.support_tickets '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_tickets_guard()');

-- ----------------------------------------------------------------------------
-- Typed entity references: opaque <kind>:<id>, parsed in Support.Core, validated by the adapter at create.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_ticket_refs (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL,
    ticket_id               UUID        NOT NULL,
    ref_kind                TEXT        NOT NULL,
    ref_id                  TEXT        NOT NULL,
    added_by_identity_id    UUID        NULL REFERENCES support.support_identities (id),
    validated_at            TIMESTAMPTZ NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_ticket_refs_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_ticket_refs_unique UNIQUE (tenant_id, ticket_id, ref_kind, ref_id),
    CONSTRAINT support_ticket_refs_kind_format CHECK (ref_kind ~ '^[a-z][a-z_]{0,31}$'),
    CONSTRAINT support_ticket_refs_id_format CHECK (ref_id ~ '^[^[:space:]]{1,128}$')
);

COMMENT ON TABLE support.support_ticket_refs IS 'Typed entity references on a ticket (<kind>:<id>, opaque).';

-- ----------------------------------------------------------------------------
-- Ticket events: append-only.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_ticket_events (
    id                  BIGINT      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tenant_id           UUID        NOT NULL,
    ticket_id           UUID        NOT NULL,
    kind                TEXT        NOT NULL,
    actor_identity_id   UUID        NULL REFERENCES support.support_identities (id),
    -- The service caller that caused it (platform, bot, importer); NULL for a person on the console.
    via_caller          TEXT        NULL,
    from_value          TEXT        NULL,
    to_value            TEXT        NULL,
    note                TEXT        NULL,
    audience            TEXT        NOT NULL,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_ticket_events_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_ticket_events_kind_check CHECK (kind IN (
        'created', 'status', 'priority', 'category', 'assigned', 'reopened', 'reopen_requested', 'reopen_declined',
        'transport_bound', 'transport_unbound', 'legal_hold', 'redacted', 'migrated')),
    CONSTRAINT support_ticket_events_audience_check CHECK (audience IN ('requester', 'staff')),
    -- The audience follows from the kind (the requester's event subset), so no writer can mislabel one.
    CONSTRAINT support_ticket_events_audience_by_kind CHECK (
        (audience = 'requester') = (kind IN ('created', 'status', 'reopened', 'reopen_requested', 'reopen_declined', 'redacted'))),
    CONSTRAINT support_ticket_events_via_caller_format CHECK (via_caller IS NULL OR via_caller ~ '^[a-z][a-z0-9-]{0,63}$')
);

COMMENT ON TABLE support.support_ticket_events IS
    'Append-only ticket history. Only erasure may change a row, and only its note, to the redaction text.';

SELECT support.support_ensure('ix_support_ticket_events_ticket',
    'CREATE INDEX ix_support_ticket_events_ticket ON support.support_ticket_events (ticket_id, id)');
SELECT support.support_ensure('ix_support_ticket_events_actor',
    'CREATE INDEX ix_support_ticket_events_actor ON support.support_ticket_events (actor_identity_id) '
    || 'WHERE actor_identity_id IS NOT NULL');

-- The append-only guard. An UPDATE is let through only when it changes nothing but the note, and only to NULL or the
-- erasure text: that is the erasure function's redaction, and nothing else can look like it. A DELETE is let through
-- only while the event's tenant is still provisioning: an aborted migration wipes the tenant's copied rows before it is
-- re-run; an active tenant's history is never deleted. TRUNCATE never.
CREATE OR REPLACE FUNCTION support.tg_support_ticket_events_append_only()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF (NEW.id, NEW.tenant_id, NEW.ticket_id, NEW.kind, NEW.actor_identity_id, NEW.via_caller,
            NEW.from_value, NEW.to_value, NEW.audience, NEW.created_at)
           IS NOT DISTINCT FROM
           (OLD.id, OLD.tenant_id, OLD.ticket_id, OLD.kind, OLD.actor_identity_id, OLD.via_caller,
            OLD.from_value, OLD.to_value, OLD.audience, OLD.created_at)
           AND (NEW.note IS NULL OR NEW.note = '[note deleted - account removed]') THEN
            RETURN NEW;
        END IF;
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'events_append_only',
            DETAIL = 'support_ticket_events rows are never changed, except erasure redacting a note.';
    ELSIF TG_OP = 'DELETE' THEN
        IF EXISTS (SELECT 1 FROM support.support_tenants t WHERE t.id = OLD.tenant_id AND t.state = 'provisioning') THEN
            RETURN OLD;
        END IF;
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'events_append_only',
            DETAIL = 'support_ticket_events rows are never deleted while their tenant is not provisioning.';
    END IF;
    RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'events_append_only', DETAIL = 'support_ticket_events is never truncated.';
END;
$$;

SELECT support.support_ensure_trigger('support_ticket_events', 'trg_support_ticket_events_append_only',
    'CREATE TRIGGER trg_support_ticket_events_append_only BEFORE UPDATE OR DELETE ON support.support_ticket_events '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_ticket_events_append_only()');
SELECT support.support_ensure_trigger('support_ticket_events', 'trg_support_ticket_events_no_truncate',
    'CREATE TRIGGER trg_support_ticket_events_no_truncate BEFORE TRUNCATE ON support.support_ticket_events '
    || 'FOR EACH STATEMENT EXECUTE FUNCTION support.tg_support_ticket_events_append_only()');

-- ----------------------------------------------------------------------------
-- Messages
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_messages (
    id                  UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id           UUID        NOT NULL,
    ticket_id           UUID        NOT NULL,
    -- The cursor (newest-anchored windowing, before=<seq>).
    seq                 BIGINT      GENERATED ALWAYS AS IDENTITY,
    author_identity_id  UUID        NULL REFERENCES support.support_identities (id),
    -- participant = a Discord channel member who is neither the requester nor staff.
    author_role         TEXT        NOT NULL,
    visibility          TEXT        NOT NULL,
    -- Today's is_anonymous: a staff reply posted as "Support Team".
    staff_masked        BOOLEAN     NOT NULL DEFAULT FALSE,
    is_assistant        BOOLEAN     NOT NULL DEFAULT FALSE,
    content             TEXT        NOT NULL,
    origin              TEXT        NOT NULL,
    client_message_id   TEXT        NULL,
    discord_message_id  BIGINT      NULL,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    redacted_at         TIMESTAMPTZ NULL,
    CONSTRAINT support_messages_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_messages_seq_unique UNIQUE (seq),
    CONSTRAINT support_messages_tenant_ticket_id_unique UNIQUE (tenant_id, ticket_id, id),
    -- Idempotent send (UNIQUE (ticket_id, client_message_id); the ticket names the tenant).
    CONSTRAINT support_messages_client_message_unique UNIQUE (tenant_id, ticket_id, client_message_id),
    CONSTRAINT support_messages_author_role_check CHECK (author_role IN ('requester', 'staff', 'participant', 'system')),
    CONSTRAINT support_messages_visibility_check CHECK (visibility IN ('public', 'internal')),
    CONSTRAINT support_messages_internal_by_staff_or_system CHECK (
        visibility <> 'internal' OR author_role IN ('staff', 'system')),
    CONSTRAINT support_messages_author_only_null_for_system CHECK (author_identity_id IS NOT NULL OR author_role = 'system'),
    CONSTRAINT support_messages_masked_only_staff CHECK (NOT staff_masked OR author_role = 'staff'),
    CONSTRAINT support_messages_origin_check CHECK (origin IN ('web', 'discord')),
    CONSTRAINT support_messages_client_message_id_length CHECK (
        client_message_id IS NULL OR char_length(client_message_id) BETWEEN 1 AND 128),
    CONSTRAINT support_messages_discord_message_positive CHECK (discord_message_id IS NULL OR discord_message_id > 0)
);

COMMENT ON TABLE support.support_messages IS
    'Ticket messages. visibility internal = staff notes and system dossiers; a file''s audience is its message''s.';

-- Catch-up and retries record a Discord message once.
SELECT support.support_ensure('ux_support_messages_discord',
    'CREATE UNIQUE INDEX ux_support_messages_discord ON support.support_messages (tenant_id, discord_message_id) '
    || 'WHERE discord_message_id IS NOT NULL');
SELECT support.support_ensure('ix_support_messages_ticket_seq',
    'CREATE INDEX ix_support_messages_ticket_seq ON support.support_messages (ticket_id, seq DESC)');
SELECT support.support_ensure('ix_support_messages_author',
    'CREATE INDEX ix_support_messages_author ON support.support_messages (author_identity_id) '
    || 'WHERE author_identity_id IS NOT NULL');

-- A message's place and audience never change: moving a note to public would publish its files.
CREATE OR REPLACE FUNCTION support.tg_support_messages_guard()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF NEW.tenant_id <> OLD.tenant_id OR NEW.ticket_id <> OLD.ticket_id OR NEW.seq <> OLD.seq
       OR NEW.author_role <> OLD.author_role OR NEW.visibility <> OLD.visibility OR NEW.origin <> OLD.origin
       OR NEW.created_at <> OLD.created_at THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'message_immutable_column',
            DETAIL = 'A message''s ticket, seq, author role, visibility, origin and time never change.';
    END IF;
    RETURN NEW;
END;
$$;

SELECT support.support_ensure_trigger('support_messages', 'trg_support_messages_guard',
    'CREATE TRIGGER trg_support_messages_guard BEFORE UPDATE ON support.support_messages '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_messages_guard()');

-- ----------------------------------------------------------------------------
-- Attachments. No visibility column: a file's visibility IS its message's.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_attachments (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL,
    ticket_id               UUID        NOT NULL,
    message_id              UUID        NOT NULL,
    uploader_identity_id    UUID        NOT NULL REFERENCES support.support_identities (id),
    object_key              TEXT        NOT NULL,
    file_name               TEXT        NOT NULL,
    size_bytes              BIGINT      NOT NULL,
    content_type            TEXT        NOT NULL,
    source                  TEXT        NOT NULL,
    discord_attachment_id   BIGINT      NULL,
    sha256                  TEXT        NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    deleted_at              TIMESTAMPTZ NULL,
    -- The message must be on this ticket in this tenant (gap 1's class: a file without a message has no audience).
    CONSTRAINT support_attachments_message_fk FOREIGN KEY (tenant_id, ticket_id, message_id)
        REFERENCES support.support_messages (tenant_id, ticket_id, id) ON DELETE CASCADE,
    CONSTRAINT support_attachments_object_key_unique UNIQUE (tenant_id, object_key),
    -- t/{tenantId}/k/{ticketId}/{random}: no file name and no identity in a key.
    CONSTRAINT support_attachments_object_key_shape CHECK (
        object_key ~ ('^t/' || tenant_id::text || '/k/' || ticket_id::text || '/[A-Za-z0-9_-]{16,64}$')),
    CONSTRAINT support_attachments_file_name_length CHECK (char_length(file_name) BETWEEN 1 AND 255),
    CONSTRAINT support_attachments_size_nonnegative CHECK (size_bytes >= 0),
    CONSTRAINT support_attachments_content_type_length CHECK (char_length(content_type) BETWEEN 1 AND 100),
    CONSTRAINT support_attachments_source_check CHECK (source IN ('web', 'discord', 'legacy')),
    CONSTRAINT support_attachments_sha256_format CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    CONSTRAINT support_attachments_discord_id_positive CHECK (discord_attachment_id IS NULL OR discord_attachment_id > 0)
);

COMMENT ON TABLE support.support_attachments IS
    'Sealed ticket files. Always on a message; visible exactly where the message is.';

SELECT support.support_ensure('ux_support_attachments_discord',
    'CREATE UNIQUE INDEX ux_support_attachments_discord ON support.support_attachments (tenant_id, discord_attachment_id) '
    || 'WHERE discord_attachment_id IS NOT NULL');
SELECT support.support_ensure('ix_support_attachments_message',
    'CREATE INDEX ix_support_attachments_message ON support.support_attachments (message_id)');
SELECT support.support_ensure('ix_support_attachments_uploader',
    'CREATE INDEX ix_support_attachments_uploader ON support.support_attachments (uploader_identity_id)');

-- ----------------------------------------------------------------------------
-- Upload records: single use, 24 h, bound to tenant + uploader (+ ticket when one exists); the message binds at
-- send. At most 10 open per identity (fn_support_mint_upload).
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_upload_records (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL REFERENCES support.support_tenants (id),
    ticket_id               UUID        NULL,
    uploader_identity_id    UUID        NOT NULL REFERENCES support.support_identities (id),
    staging_key             TEXT        NOT NULL,
    file_name               TEXT        NOT NULL,
    content_type            TEXT        NOT NULL,
    ceiling_bytes           BIGINT      NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at              TIMESTAMPTZ NOT NULL,
    consumed_at             TIMESTAMPTZ NULL,
    attachment_id           UUID        NULL REFERENCES support.support_attachments (id) ON DELETE CASCADE,
    CONSTRAINT support_upload_records_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_upload_records_staging_key_shape CHECK (staging_key = 'stg/' || id::text),
    CONSTRAINT support_upload_records_consumed_with_attachment CHECK ((consumed_at IS NULL) = (attachment_id IS NULL)),
    CONSTRAINT support_upload_records_expiry_after_creation CHECK (expires_at > created_at),
    CONSTRAINT support_upload_records_ceiling_positive CHECK (ceiling_bytes > 0),
    CONSTRAINT support_upload_records_file_name_length CHECK (char_length(file_name) BETWEEN 1 AND 255),
    CONSTRAINT support_upload_records_content_type_length CHECK (char_length(content_type) BETWEEN 1 AND 100)
);

COMMENT ON TABLE support.support_upload_records IS
    'A staged upload waiting for the message it goes with (24 h). Consumed once, at send.';

SELECT support.support_ensure('ix_support_upload_records_open_by_uploader',
    'CREATE INDEX ix_support_upload_records_open_by_uploader ON support.support_upload_records '
    || '(uploader_identity_id, expires_at) WHERE consumed_at IS NULL');
SELECT support.support_ensure('ix_support_upload_records_open_expiry',
    'CREATE INDEX ix_support_upload_records_open_expiry ON support.support_upload_records (tenant_id, expires_at) '
    || 'WHERE consumed_at IS NULL');

-- ----------------------------------------------------------------------------
-- Transport bindings: a ticket's Discord channel.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_transport_bindings (
    id              UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id       UUID        NOT NULL,
    ticket_id       UUID        NOT NULL,
    application_id  BIGINT      NOT NULL,
    -- Cleared by erasure on an unbound binding ("the binding's ids cleared"); a live binding always has both.
    guild_id        BIGINT      NULL,
    channel_id      BIGINT      NULL,
    bound_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    unbound_at      TIMESTAMPTZ NULL,
    unbound_reason  TEXT        NULL,
    CONSTRAINT support_transport_bindings_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_transport_bindings_application_positive CHECK (application_id > 0),
    CONSTRAINT support_transport_bindings_ids_positive CHECK (
        (guild_id IS NULL OR guild_id > 0) AND (channel_id IS NULL OR channel_id > 0)),
    CONSTRAINT support_transport_bindings_live_has_ids CHECK (
        unbound_at IS NOT NULL OR (guild_id IS NOT NULL AND channel_id IS NOT NULL)),
    CONSTRAINT support_transport_bindings_reason_when_unbound CHECK (unbound_reason IS NULL OR unbound_at IS NOT NULL),
    CONSTRAINT support_transport_bindings_reason_length CHECK (unbound_reason IS NULL OR char_length(unbound_reason) <= 200)
);

COMMENT ON TABLE support.support_transport_bindings IS
    'A ticket''s Discord channel binding. One live per ticket; a channel is live for one ticket per application.';

SELECT support.support_ensure('ux_support_transport_bindings_live_ticket',
    'CREATE UNIQUE INDEX ux_support_transport_bindings_live_ticket ON support.support_transport_bindings (ticket_id) '
    || 'WHERE unbound_at IS NULL');
-- Global by design: a Discord channel is one physical thing, whichever tenant binds it.
SELECT support.support_ensure('ux_support_transport_bindings_live_channel',
    'CREATE UNIQUE INDEX ux_support_transport_bindings_live_channel ON support.support_transport_bindings '
    || '(application_id, channel_id) WHERE unbound_at IS NULL');

-- ----------------------------------------------------------------------------
-- Delivery owners: exactly one owner per tenant per transport (the integrated tenant's is never transferred).
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_delivery_owners (
    tenant_id       UUID        NOT NULL REFERENCES support.support_tenants (id),
    transport       TEXT        NOT NULL,
    application_id  BIGINT      NOT NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (tenant_id, transport),
    CONSTRAINT support_delivery_owners_transport_check CHECK (transport IN ('discord')),
    CONSTRAINT support_delivery_owners_application_positive CHECK (application_id > 0)
);

COMMENT ON TABLE support.support_delivery_owners IS 'The one application that delivers a tenant''s transport outbox.';

-- ----------------------------------------------------------------------------
-- Discord settings: today's ticket_discord_settings, tenant-scoped.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_discord_settings (
    tenant_id                   UUID        NOT NULL REFERENCES support.support_tenants (id),
    application_id              BIGINT      NOT NULL,
    guild_id                    BIGINT      NOT NULL,
    ticket_channel_category_id  BIGINT      NULL,
    log_channel_id              BIGINT      NULL,
    admin_role_id               BIGINT      NULL,
    support_role_id             BIGINT      NULL,
    max_open_per_requester      INTEGER     NOT NULL DEFAULT 3,
    welcome_message             TEXT        NULL,
    created_at                  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at                  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (tenant_id, application_id, guild_id),
    CONSTRAINT support_discord_settings_ids_positive CHECK (
        application_id > 0 AND guild_id > 0
        AND (ticket_channel_category_id IS NULL OR ticket_channel_category_id > 0)
        AND (log_channel_id IS NULL OR log_channel_id > 0)
        AND (admin_role_id IS NULL OR admin_role_id > 0)
        AND (support_role_id IS NULL OR support_role_id > 0)),
    CONSTRAINT support_discord_settings_max_open_range CHECK (max_open_per_requester BETWEEN 1 AND 100)
);

COMMENT ON TABLE support.support_discord_settings IS 'Per-server Discord ticket settings (channel category, log channel, roles).';

-- ----------------------------------------------------------------------------
-- Deliveries: the outbox for the Discord relay and for the platform events/notifications. payload is already projected for
-- its audience and carries attachment ids, never a signed URL.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_deliveries (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL,
    ticket_id               UUID        NOT NULL,
    message_id              UUID        NULL,
    owner_kind              TEXT        NOT NULL,
    owner_application_id    BIGINT      NULL,
    kind                    TEXT        NOT NULL,
    payload                 JSONB       NOT NULL,
    state                   TEXT        NOT NULL DEFAULT 'pending',
    attempts                INTEGER     NOT NULL DEFAULT 0,
    claimed_until           TIMESTAMPTZ NULL,
    -- When a pending row may be claimed: now, or later after a retryable failure (backoff).
    available_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    delivered_ref           TEXT        NULL,
    last_error              TEXT        NULL,
    idempotency_key         TEXT        NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_deliveries_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_deliveries_message_fk FOREIGN KEY (tenant_id, ticket_id, message_id)
        REFERENCES support.support_messages (tenant_id, ticket_id, id) ON DELETE CASCADE,
    CONSTRAINT support_deliveries_idempotency_unique UNIQUE (tenant_id, idempotency_key),
    CONSTRAINT support_deliveries_owner_kind_check CHECK (owner_kind IN ('discord_app', 'eod_adapter')),
    CONSTRAINT support_deliveries_owner_application CHECK (
        (owner_kind = 'discord_app') = (owner_application_id IS NOT NULL)),
    CONSTRAINT support_deliveries_kind_check CHECK (
        kind IN ('channel_message', 'channel_close', 'user_event', 'staff_event', 'notification')),
    -- Channel work is the Discord application's; events and notifications are the adapter's.
    CONSTRAINT support_deliveries_kind_matches_owner CHECK (
        (owner_kind = 'discord_app') = (kind IN ('channel_message', 'channel_close'))),
    CONSTRAINT support_deliveries_state_check CHECK (state IN ('pending', 'claimed', 'delivered', 'failed')),
    CONSTRAINT support_deliveries_claim_has_lease CHECK (state <> 'claimed' OR claimed_until IS NOT NULL),
    CONSTRAINT support_deliveries_payload_object CHECK (jsonb_typeof(payload) = 'object'),
    CONSTRAINT support_deliveries_attempts_nonnegative CHECK (attempts >= 0),
    CONSTRAINT support_deliveries_idempotency_length CHECK (char_length(idempotency_key) BETWEEN 1 AND 200)
);

COMMENT ON TABLE support.support_deliveries IS
    'Outbox: Discord channel work for the owning application, EoD events and notifications for the adapter.';

-- Who a user_event / notification is for, as a column rather than a key inside the payload: erasure finds and scrubs a
-- person's deliveries by it, never by matching JSON. Staff events and channel work have none. Added after the
-- table, guarded on the catalog, so a replay over the live table takes no lock (and a database built before it gains it).
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_attribute
                   WHERE attrelid = 'support.support_deliveries'::regclass AND attname = 'recipient_identity_id'
                     AND NOT attisdropped) THEN
        ALTER TABLE support.support_deliveries
            ADD COLUMN recipient_identity_id UUID NULL REFERENCES support.support_identities (id);
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conrelid = 'support.support_deliveries'::regclass
                     AND conname = 'support_deliveries_recipient_by_kind') THEN
        ALTER TABLE support.support_deliveries
            ADD CONSTRAINT support_deliveries_recipient_by_kind CHECK (
                (kind IN ('user_event', 'notification')) = (recipient_identity_id IS NOT NULL));
    END IF;
    -- Channel work always relays one message, so the internal-message refusal can never be skipped by leaving it out.
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conrelid = 'support.support_deliveries'::regclass
                     AND conname = 'support_deliveries_channel_message_has_message') THEN
        ALTER TABLE support.support_deliveries
            ADD CONSTRAINT support_deliveries_channel_message_has_message CHECK (
                kind <> 'channel_message' OR message_id IS NOT NULL);
    END IF;
    -- The relay's wait (today's sync,). send_waiting_since: when the bot first
    -- deferred this delivery for a failure before the send, the clock that failure waits 30 minutes on before it counts;
    -- a send with no answer, Discord refusing the message and a lease that ran out start it again (today's sync forgets
    -- it then). deferrals: waits in a row since the last counted attempt; it spaces the next try (30 s doubling, at most
    -- 5 minutes). send_wait: the delivery waits on a send that got no answer; a channel message waiting so holds the
    -- ticket's later ones back, so they reach the channel in order. The relay's own state: nothing else reads them.
    IF NOT EXISTS (SELECT 1 FROM pg_attribute
                   WHERE attrelid = 'support.support_deliveries'::regclass AND attname = 'send_waiting_since'
                     AND NOT attisdropped) THEN
        ALTER TABLE support.support_deliveries ADD COLUMN send_waiting_since TIMESTAMPTZ NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_attribute
                   WHERE attrelid = 'support.support_deliveries'::regclass AND attname = 'deferrals'
                     AND NOT attisdropped) THEN
        ALTER TABLE support.support_deliveries ADD COLUMN deferrals INTEGER NOT NULL DEFAULT 0;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_attribute
                   WHERE attrelid = 'support.support_deliveries'::regclass AND attname = 'send_wait'
                     AND NOT attisdropped) THEN
        ALTER TABLE support.support_deliveries ADD COLUMN send_wait BOOLEAN NOT NULL DEFAULT FALSE;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_constraint
                   WHERE conrelid = 'support.support_deliveries'::regclass
                     AND conname = 'support_deliveries_deferrals_nonnegative') THEN
        ALTER TABLE support.support_deliveries
            ADD CONSTRAINT support_deliveries_deferrals_nonnegative CHECK (deferrals >= 0);
    END IF;
    -- seq: the order the rows were written, which a ticket's relays go out in (the claim's in-order hold and its order).
    -- created_at is the writing transaction's time and id a random UUID, so rows written in one transaction (a migrator
    -- batch's legacy relays) tie on created_at and fell to the UUID. A database built before it numbers its rows by
    -- their time, then their message's order (the column's own first numbers follow the table's storage, not the writes).
    IF NOT EXISTS (SELECT 1 FROM pg_attribute
                   WHERE attrelid = 'support.support_deliveries'::regclass AND attname = 'seq' AND NOT attisdropped) THEN
        ALTER TABLE support.support_deliveries ADD COLUMN seq BIGINT GENERATED BY DEFAULT AS IDENTITY;
        UPDATE support.support_deliveries d SET seq = r.n
        FROM (SELECT x.id, row_number() OVER (ORDER BY x.created_at, m.seq NULLS LAST, x.seq) AS n
              FROM support.support_deliveries x
              LEFT JOIN support.support_messages m ON m.id = x.message_id) r
        WHERE d.id = r.id AND d.seq <> r.n;
    END IF;
END $$;

SELECT support.support_ensure('ix_support_deliveries_recipient',
    'CREATE INDEX ix_support_deliveries_recipient ON support.support_deliveries (recipient_identity_id) '
    || 'WHERE recipient_identity_id IS NOT NULL');

SELECT support.support_ensure('ix_support_deliveries_claimable',
    'CREATE INDEX ix_support_deliveries_claimable ON support.support_deliveries '
    || '(tenant_id, owner_kind, owner_application_id, available_at) WHERE state IN (''pending'', ''claimed'')');
SELECT support.support_ensure('ix_support_deliveries_ticket',
    'CREATE INDEX ix_support_deliveries_ticket ON support.support_deliveries (ticket_id)');

-- ----------------------------------------------------------------------------
-- Jobs: erasure tracking with per-target state.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_jobs (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL REFERENCES support.support_tenants (id),
    kind                    TEXT        NOT NULL,
    subject_identity_id     UUID        NOT NULL REFERENCES support.support_identities (id),
    state                   TEXT        NOT NULL DEFAULT 'pending',
    -- [{ "kind": "rows"|"object"|"held", ..., "state": "pending"|"done" }]
    targets                 JSONB       NOT NULL DEFAULT '[]'::jsonb,
    attempts                INTEGER     NOT NULL DEFAULT 0,
    last_error              TEXT        NULL,
    requested_by_caller     TEXT        NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    completed_at            TIMESTAMPTZ NULL,
    CONSTRAINT support_jobs_kind_check CHECK (kind IN ('identity_erasure', 'legal_hold_expiry')),
    CONSTRAINT support_jobs_state_check CHECK (state IN ('pending', 'completed', 'failed')),
    CONSTRAINT support_jobs_completed_stamp CHECK ((state = 'completed') = (completed_at IS NOT NULL)),
    CONSTRAINT support_jobs_targets_array CHECK (jsonb_typeof(targets) = 'array'),
    CONSTRAINT support_jobs_attempts_nonnegative CHECK (attempts >= 0)
);

COMMENT ON TABLE support.support_jobs IS 'Erasure and legal-hold jobs, one target state per row set, object and binding.';

-- One open erasure per person per tenant: a repeated request returns it.
SELECT support.support_ensure('ux_support_jobs_one_pending',
    'CREATE UNIQUE INDEX ux_support_jobs_one_pending ON support.support_jobs (tenant_id, kind, subject_identity_id) '
    || 'WHERE state = ''pending''');

-- ----------------------------------------------------------------------------
-- Legacy map: the platform v1 ids to Support ids (the migrator's upsert key).
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_legacy_map (
    id                  UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id           UUID        NOT NULL REFERENCES support.support_tenants (id),
    source              TEXT        NOT NULL,
    legacy_kind         TEXT        NOT NULL,
    legacy_id           BIGINT      NOT NULL,
    support_id          UUID        NOT NULL,
    checkpoint_batch    BIGINT      NULL,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_legacy_map_unique UNIQUE (tenant_id, source, legacy_kind, legacy_id),
    CONSTRAINT support_legacy_map_source_check CHECK (source IN ('eod_v1')),
    CONSTRAINT support_legacy_map_kind_check CHECK (legacy_kind IN ('ticket', 'message', 'attachment', 'category')),
    CONSTRAINT support_legacy_map_legacy_id_positive CHECK (legacy_id > 0)
);

COMMENT ON TABLE support.support_legacy_map IS 'Which Support row each migrated EoD v1 row became.';

RESET ROLE;

-- ============================================================================
-- functions
-- ============================================================================
-- ============================================================================
-- Support: every write
-- ============================================================================
-- support.fn_* are the only way support_runtime changes anything. Each is SECURITY DEFINER, owned by support_owner
-- (SET ROLE below), with search_path pinned to support, pg_temp. Every one takes p_tenant_id first and filters on it,
-- except the one the plan names by key, fn_set_tenant_issuer(key, issuer).
--
-- Refusals: RAISE with SQLSTATE 'SU' + the HTTP status the API answers, and MESSAGE = a stable code token
-- (SU404 ticket_not_found, SU409 tenant_not_active, SU413 file_too_large, SU422 note_required, SU429 upload_limit_reached,
-- ...). A refusal aborts the transaction, so nothing a refused call did is kept. SU500 is an integrity guard (a trigger)
-- that no API path should reach. Repositories map SqlState "SU4xx" + MessageText to the answer; anything else is a 500.
--
-- Tenant state: a requester, staff, bot or intake write needs an `active` tenant (else SU409
-- tenant_not_active); the migrator's ingest (fn_support_ingest_batch) needs a `provisioning` one (else SU409
-- tenant_active); identity find-or-create, erasure and the outbox's own bookkeeping run in any state. Reads are
-- views, and the service answers 409 tenant_provisioning before reading a tenant that isn't active.
--
-- Status vocabulary and transitions are 's; the automatic ones are today's fn_add_ticket_message branches
-- (database/v1/functions/51_ticket_functions.sql).
-- ============================================================================

SET ROLE support_owner;

-- ----------------------------------------------------------------------------
-- Internal helpers. Not fn_*, so never granted to support_runtime; called only from the definers below.
-- ----------------------------------------------------------------------------

CREATE OR REPLACE FUNCTION support.support_refuse(p_status INTEGER, p_code TEXT, p_detail TEXT DEFAULT NULL)
RETURNS VOID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    RAISE EXCEPTION USING ERRCODE = 'SU' || p_status::text, MESSAGE = p_code, DETAIL = COALESCE(p_detail, '');
END;
$$;

-- The tenant, checked for what the caller is about to do: 'write' needs active, 'ingest' needs provisioning,
-- 'any' only that it exists.
CREATE OR REPLACE FUNCTION support.support_tenant_row(p_tenant_id UUID, p_need TEXT)
RETURNS support.support_tenants
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants;
BEGIN
    SELECT * INTO v_t FROM support_tenants t WHERE t.id = p_tenant_id;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'tenant_not_found');
    END IF;
    IF p_need = 'write' AND v_t.state <> 'active' THEN
        PERFORM support_refuse(409, 'tenant_not_active');
    ELSIF p_need = 'ingest' AND v_t.state <> 'provisioning' THEN
        PERFORM support_refuse(409, 'tenant_active');
    END IF;
    RETURN v_t;
END;
$$;

-- An identity that may act in the tenant: exists, not erased, and its issuer is the tenant's. Anything else is
-- the uniform not-found (no existence oracle across tenants).
-- FOR SHARE, held to the end of the write: a merge (FOR NO KEY UPDATE) or an erasure (FOR UPDATE) of this person waits
-- for the write to commit, and a write that starts after either one reads its result. So a write never lands on an
-- identity a merge has just emptied, or on one an erasure has just redacted. Every caller takes it BEFORE its ticket lock
-- (support_ticket_for_update), the order the merge and the erasure take theirs in: identity, then tickets.
-- A merged identity is SU409 identity_merged: the caller resolved it before the merge committed (a person's next request
-- resolves to the target, fn_support_ensure_identity).
CREATE OR REPLACE FUNCTION support.support_require_identity(p_tenant support.support_tenants, p_identity_id UUID)
RETURNS support.support_identities
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_i support_identities;
BEGIN
    SELECT * INTO v_i FROM support_identities i WHERE i.id = p_identity_id FOR SHARE;
    IF NOT FOUND OR v_i.erased_at IS NOT NULL THEN
        PERFORM support_refuse(404, 'identity_not_found');
    END IF;
    IF p_tenant.identity_issuer IS NULL OR v_i.issuer <> p_tenant.identity_issuer THEN
        PERFORM support_refuse(404, 'tenant_mismatch');
    END IF;
    IF v_i.merged_into IS NOT NULL THEN
        PERFORM support_refuse(409, 'identity_merged');
    END IF;
    RETURN v_i;
END;
$$;

-- The ticket (tenant, number), row-locked for the write that follows.
CREATE OR REPLACE FUNCTION support.support_ticket_for_update(p_tenant_id UUID, p_number BIGINT)
RETURNS support.support_tickets
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_k support_tickets;
BEGIN
    SELECT * INTO v_k FROM support_tickets k WHERE k.tenant_id = p_tenant_id AND k.number = p_number FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'ticket_not_found');
    END IF;
    RETURN v_k;
END;
$$;

-- The audience an event kind is shown to. The table's CHECK holds the same rule.
CREATE OR REPLACE FUNCTION support.support_event_audience(p_kind TEXT)
RETURNS TEXT
LANGUAGE sql
IMMUTABLE
SET search_path = support, pg_temp
AS $$
    SELECT CASE WHEN p_kind IN ('created', 'status', 'reopened', 'reopen_requested', 'reopen_declined', 'redacted')
                THEN 'requester' ELSE 'staff' END;
$$;

CREATE OR REPLACE FUNCTION support.support_add_event(
    p_tenant_id UUID, p_ticket_id UUID, p_kind TEXT, p_actor_identity_id UUID, p_via_caller TEXT,
    p_from TEXT DEFAULT NULL, p_to TEXT DEFAULT NULL, p_note TEXT DEFAULT NULL)
RETURNS VOID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    INSERT INTO support_ticket_events (tenant_id, ticket_id, kind, actor_identity_id, via_caller, from_value, to_value, note, audience)
    VALUES (p_tenant_id, p_ticket_id, p_kind, p_actor_identity_id, p_via_caller, p_from, p_to, p_note,
            support_event_audience(p_kind));
END;
$$;

-- Ids-only signal for the service's staff stream (LISTEN support_events). audience 'staff' marks a change only staff
-- may learn of (an internal note), so a requester-facing listener drops it.
CREATE OR REPLACE FUNCTION support.support_notify(p_tenant_id UUID, p_number BIGINT, p_kind TEXT, p_audience TEXT,
                                                  p_status TEXT DEFAULT NULL)
RETURNS VOID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    PERFORM pg_notify('support_events', json_build_object(
        'tenantId', p_tenant_id, 'number', p_number, 'kind', p_kind, 'audience', p_audience, 'status', p_status)::text);
END;
$$;

-- the staff column: which status a staff member may move a ticket to by hand. closed is left only by reopen.
CREATE OR REPLACE FUNCTION support.support_staff_transition_allowed(p_from TEXT, p_to TEXT)
RETURNS BOOLEAN
LANGUAGE sql
IMMUTABLE
SET search_path = support, pg_temp
AS $$
    SELECT CASE p_from
        WHEN 'open'        THEN p_to IN ('in_progress', 'resolved', 'closed')
        WHEN 'in_progress' THEN p_to IN ('waiting', 'resolved', 'closed')
        WHEN 'waiting'     THEN p_to IN ('in_progress', 'resolved', 'closed')
        WHEN 'resolved'    THEN p_to IN ('open', 'in_progress', 'closed')
        ELSE FALSE
    END;
$$;

-- ----------------------------------------------------------------------------
-- Tenant lifecycle
-- ----------------------------------------------------------------------------

-- The service writes the tenant's issuer at startup: sets a NULL value, accepts the same value again (every
-- restart), refuses to change a set one (a change is a reviewed migration).
CREATE OR REPLACE FUNCTION support.fn_set_tenant_issuer(p_key TEXT, p_issuer TEXT)
RETURNS TABLE (tenant_id UUID, identity_issuer TEXT, changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t support_tenants;
BEGIN
    IF p_issuer IS NULL OR btrim(p_issuer) = '' OR p_issuer <> btrim(p_issuer) THEN
        PERFORM support_refuse(422, 'issuer_invalid');
    END IF;

    SELECT * INTO v_t FROM support_tenants t WHERE t.key = p_key FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'tenant_not_found');
    END IF;

    IF v_t.identity_issuer IS NULL THEN
        BEGIN
            UPDATE support_tenants t SET identity_issuer = p_issuer, updated_at = NOW() WHERE t.id = v_t.id;
        EXCEPTION WHEN unique_violation THEN
            PERFORM support_refuse(409, 'issuer_in_use', 'Another tenant already has this issuer.');
        END;
        RETURN QUERY SELECT v_t.id, p_issuer, TRUE;
        RETURN;
    ELSIF v_t.identity_issuer = p_issuer THEN
        RETURN QUERY SELECT v_t.id, p_issuer, FALSE;
        RETURN;
    END IF;

    PERFORM support_refuse(409, 'issuer_already_set', 'A tenant''s issuer changes only by a reviewed migration.');
END;
$$;

COMMENT ON FUNCTION support.fn_set_tenant_issuer(TEXT, TEXT) IS
    'Sets a tenant''s identity_issuer once (NULL -> value; same value again is a no-op; a different value is refused, SU409 issuer_already_set).';

-- provisioning -> active (the migrator's last step): new tickets continue after the last ingested number.
-- Only on the migrator's attestation item 5): the platform's ticket_store_state read 'support' (the platform can't write
-- tickets any more) and a final delta against that same read changed nothing; anything else is SU409
-- activation_unattested. The 1-argument version, before the attestation: a new parameter list is a new function.
DROP FUNCTION IF EXISTS support.fn_support_activate_tenant(UUID);

CREATE OR REPLACE FUNCTION support.fn_support_activate_tenant(
    p_tenant_id             UUID,
    p_eod_ticket_store      TEXT,
    p_final_delta_changes   INTEGER
)
RETURNS TABLE (tenant_id UUID, state TEXT, next_number BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants;
    v_next   BIGINT;
BEGIN
    SELECT * INTO v_t FROM support_tenants t WHERE t.id = p_tenant_id FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'tenant_not_found');
    END IF;
    IF v_t.state = 'active' THEN
        PERFORM support_refuse(409, 'tenant_active');
    ELSIF v_t.state <> 'provisioning' THEN
        PERFORM support_refuse(409, 'tenant_not_provisioning');
    END IF;
    -- Without its issuer nobody could reach the migrated tickets.
    IF v_t.identity_issuer IS NULL THEN
        PERFORM support_refuse(409, 'tenant_issuer_unset');
    END IF;
    IF p_eod_ticket_store IS DISTINCT FROM 'support' OR p_final_delta_changes IS DISTINCT FROM 0 THEN
        PERFORM support_refuse(409, 'activation_unattested',
            'Activation needs the migrator''s attestation: EoD''s ticket store reads support and a final delta changed nothing.');
    END IF;

    SELECT GREATEST(v_t.next_number, COALESCE(MAX(k.number), 0) + 1) INTO v_next
    FROM support_tickets k WHERE k.tenant_id = p_tenant_id;

    UPDATE support_tenants t
    SET state = 'active', next_number = v_next, activated_at = NOW(), updated_at = NOW()
    WHERE t.id = p_tenant_id;

    RETURN QUERY SELECT p_tenant_id, 'active'::text, v_next;
END;
$$;

COMMENT ON FUNCTION support.fn_support_activate_tenant(UUID, TEXT, INTEGER) IS
    'provisioning -> active; next_number = GREATEST(next_number, MAX(number) + 1). Needs the issuer set and the migrator''s attestation (store ''support'', final delta 0), else SU409 activation_unattested.';

-- Aborts a migration before activation: deletes every row the tenant holds, so the migrator can run again.
-- Returns the object keys (sealed attachments, staged uploads) the caller deletes from the bucket. Refused once active.
-- Erasure jobs are kept and their row work marked done (see below), so a pending erasure still answers its poll.
CREATE OR REPLACE FUNCTION support.fn_support_wipe_provisioning_tenant(p_tenant_id UUID)
RETURNS TABLE (object_key TEXT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t     support_tenants;
    v_keys  TEXT[];
BEGIN
    SELECT * INTO v_t FROM support_tenants t WHERE t.id = p_tenant_id FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'tenant_not_found');
    END IF;
    IF v_t.state <> 'provisioning' THEN
        PERFORM support_refuse(409, 'tenant_active');
    END IF;

    SELECT COALESCE(array_agg(a.object_key), '{}') INTO v_keys FROM support_attachments a WHERE a.tenant_id = p_tenant_id;
    v_keys := v_keys || (SELECT COALESCE(array_agg(u.staging_key), '{}') FROM support_upload_records u
                         WHERE u.tenant_id = p_tenant_id AND u.consumed_at IS NULL);

    -- Tickets take their refs, events, messages, attachments, upload records, bindings and deliveries with them.
    DELETE FROM support_upload_records u WHERE u.tenant_id = p_tenant_id;
    DELETE FROM support_tickets k WHERE k.tenant_id = p_tenant_id;
    DELETE FROM support_categories c WHERE c.tenant_id = p_tenant_id;
    DELETE FROM support_discord_settings s WHERE s.tenant_id = p_tenant_id;
    DELETE FROM support_delivery_owners o WHERE o.tenant_id = p_tenant_id;
    DELETE FROM support_legacy_map m WHERE m.tenant_id = p_tenant_id;

    -- A person waiting on an erasure here has nothing left in the tenant (no ticket, so no hold): erase the identity now,
    -- as fn_support_run_erasure would.
    UPDATE support_identities i
    SET subject = 'erased:' || i.id::text, display_name = NULL, display_refreshed_at = NULL, erased_at = NOW()
    WHERE i.erased_at IS NULL
      AND i.id IN (SELECT j.subject_identity_id FROM support_jobs j
                   WHERE j.tenant_id = p_tenant_id AND j.kind = 'identity_erasure' AND j.state = 'pending');

    -- Jobs stay: the platform's deletion report polls an erasure job by id. Their rows are gone with the tenant's data, so the
    -- row work and any hold are done; an object target an earlier run left pending stays pending (the erasure worker
    -- still deletes that object), so a job completes here only when nothing else is owed.
    UPDATE support_jobs j
    SET targets = x.targets,
        state = CASE WHEN EXISTS (SELECT 1 FROM jsonb_array_elements(x.targets) e WHERE e ->> 'state' = 'pending')
                     THEN 'pending' ELSE 'completed' END,
        completed_at = CASE WHEN EXISTS (SELECT 1 FROM jsonb_array_elements(x.targets) e WHERE e ->> 'state' = 'pending')
                            THEN NULL ELSE NOW() END,
        updated_at = NOW()
    FROM (
        SELECT j2.id,
               jsonb_build_array(jsonb_build_object('kind', 'rows', 'state', 'done', 'at', NOW(), 'reason', 'tenant_wiped'))
               || COALESCE((SELECT jsonb_agg(e) FROM jsonb_array_elements(j2.targets) e WHERE e ->> 'kind' = 'object'),
                           '[]'::jsonb) AS targets
        FROM support_jobs j2
        WHERE j2.tenant_id = p_tenant_id AND j2.state = 'pending'
    ) x
    WHERE j.id = x.id;
    UPDATE support_tenants t SET next_number = 1, updated_at = NOW() WHERE t.id = p_tenant_id;

    RETURN QUERY SELECT unnest(v_keys);
END;
$$;

COMMENT ON FUNCTION support.fn_support_wipe_provisioning_tenant(UUID) IS
    'Deletes a provisioning tenant''s rows (an aborted migration); returns the object keys to delete. Refused once active.';

-- ----------------------------------------------------------------------------
-- Identities
-- ----------------------------------------------------------------------------

-- Finds or creates the identity (issuer, subject) for a validated token. The issuer must be the tenant's: an
-- identity acts only in the tenant its issuer names (SU404 tenant_mismatch otherwise). p_display_name follows the
-- omit / empty / value rule: NULL keeps the stored name, '' clears it, a value sets it.
CREATE OR REPLACE FUNCTION support.fn_support_ensure_identity(
    p_tenant_id     UUID,
    p_issuer        TEXT,
    p_subject       TEXT,
    p_display_name  TEXT DEFAULT NULL
)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t     support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_name  TEXT := NULLIF(btrim(p_display_name), '');
    v_id    UUID;
BEGIN
    IF v_t.identity_issuer IS NULL OR p_issuer IS DISTINCT FROM v_t.identity_issuer THEN
        PERFORM support_refuse(404, 'tenant_mismatch');
    END IF;
    IF p_subject IS NULL OR btrim(p_subject) = '' OR p_subject LIKE 'erased:%' OR char_length(p_subject) > 200 THEN
        PERFORM support_refuse(422, 'subject_invalid');
    END IF;
    IF v_name IS NOT NULL AND char_length(v_name) > 200 THEN
        v_name := left(v_name, 200);
    END IF;

    INSERT INTO support_identities (issuer, subject, display_name, display_refreshed_at)
    VALUES (p_issuer, p_subject, v_name, CASE WHEN p_display_name IS NULL THEN NULL ELSE NOW() END)
    ON CONFLICT (issuer, subject) DO UPDATE
        SET display_name = CASE WHEN p_display_name IS NULL THEN support_identities.display_name ELSE v_name END,
            display_refreshed_at = CASE WHEN p_display_name IS NULL THEN support_identities.display_refreshed_at ELSE NOW() END
    -- A merged identity answers as the one it was merged into (fn_support_merge_identities), so every write that follows
    -- acts as that person. The upsert's row lock waits out a merge of this row in flight, then reads its merged_into.
    RETURNING COALESCE(merged_into, id) INTO v_id;

    RETURN v_id;
END;
$$;

COMMENT ON FUNCTION support.fn_support_ensure_identity(UUID, TEXT, TEXT, TEXT) IS
    'Find-or-create (issuer, subject) for the tenant whose issuer it is (SU404 tenant_mismatch otherwise); display name NULL keeps, '''' clears. A merged identity answers its merged_into.';

-- Merges the person p_from_subject into p_to_subject, both under p_issuer, the tenant's (identities/merge, :
-- The platform's orphan-account merge). Returns how many of THIS tenant's tickets changed requester.
--   A from-subject never seen: 0, nothing written (the platform outbox may deliver the same merge again).
--   The target is ensured (created when first seen) and resolved: one already merged stands for whom it became.
--   Moves the tenant's tickets' requester_identity_id from -> target: the ownership, so "my tickets" and every requester
--     write follow it. A moved ticket whose client_request_id the target already uses on another ticket loses it (the
--     key was the orphan's session's; the unique key per requester can't hold both). updated_at stays: ownership moving
--     is not activity on the ticket.
--   Never touches messages' authors, events' actors or any event: history is never rewritten; the vw_* resolve them
--     through merged_into. Records no event: the event vocabulary has no requester change.
--   Sets merged_into / merged_at on from and re-points every identity merged into from to the target (flatten: one hop
--     for every read).
--   from already merged into the same target: moves only tickets still left on from (0 on a plain re-run).
-- Refused: SU422 subject_invalid / merge_same_identity (from = to); SU409 identity_already_merged (from merged into
-- someone else, or to already merged into from); SU409 identity_erased (either side); SU409 identity_erasure_pending (from
-- has an open erasure job here: moving its tickets would take them out of it; a pending erasure of the target is fine,
-- fn_support_run_erasure takes the identities merged into its subject); the write gate (SU409 tenant_not_active);
-- SU404 tenant_mismatch (p_issuer is not the tenant's).
-- Locks: the per-issuer merge lock (fn_support_run_erasure takes it too, so a merge and an erasure of the same people
-- never interleave), then the target row (its upsert), then from and target in id order FOR NO KEY UPDATE, then the
-- tickets. NO KEY UPDATE: merged_into/merged_at are no key, so a concurrent insert's foreign-key check (KEY SHARE) on
-- either row still passes; it conflicts with support_require_identity's FOR SHARE, which every write takes before its
-- ticket lock, so a write acting as from either commits first (its ticket is then moved) or reads merged_into after
-- (SU409 identity_merged). Identity before tickets, the order every write takes them in.
CREATE OR REPLACE FUNCTION support.fn_support_merge_identities(
    p_tenant_id     UUID,
    p_issuer        TEXT,
    p_from_subject  TEXT,
    p_to_subject    TEXT
)
RETURNS INTEGER
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t         support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_from_id   UUID;
    v_to_id     UUID;
    v_from      support_identities;
    v_target    support_identities;
    v_moved     INTEGER;
BEGIN
    IF v_t.identity_issuer IS NULL OR p_issuer IS DISTINCT FROM v_t.identity_issuer THEN
        PERFORM support_refuse(404, 'tenant_mismatch');
    END IF;
    IF p_from_subject IS NULL OR btrim(p_from_subject) = '' OR p_from_subject LIKE 'erased:%' OR char_length(p_from_subject) > 200
       OR p_to_subject IS NULL OR btrim(p_to_subject) = '' OR p_to_subject LIKE 'erased:%' OR char_length(p_to_subject) > 200 THEN
        PERFORM support_refuse(422, 'subject_invalid');
    END IF;
    IF p_from_subject = p_to_subject THEN
        PERFORM support_refuse(422, 'merge_same_identity');
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext('support_identity_merge'), hashtext(p_issuer));

    SELECT i.id INTO v_from_id FROM support_identities i WHERE i.issuer = p_issuer AND i.subject = p_from_subject;
    IF NOT FOUND THEN
        RETURN 0;
    END IF;

    v_to_id := fn_support_ensure_identity(v_t.id, p_issuer, p_to_subject);
    IF v_to_id = v_from_id THEN
        -- to was merged into from earlier: they are one person already, the other way round.
        PERFORM support_refuse(409, 'identity_already_merged');
    END IF;

    PERFORM 1 FROM support_identities i WHERE i.id IN (v_from_id, v_to_id) ORDER BY i.id FOR NO KEY UPDATE;
    SELECT * INTO v_from FROM support_identities i WHERE i.id = v_from_id;
    SELECT * INTO v_target FROM support_identities i WHERE i.id = v_to_id;

    IF v_from.erased_at IS NOT NULL OR v_target.erased_at IS NOT NULL THEN
        PERFORM support_refuse(409, 'identity_erased');
    END IF;
    IF v_from.merged_into IS NOT NULL AND v_from.merged_into <> v_target.id THEN
        PERFORM support_refuse(409, 'identity_already_merged');
    END IF;
    IF EXISTS (SELECT 1 FROM support_jobs j
               WHERE j.tenant_id = v_t.id AND j.kind = 'identity_erasure' AND j.subject_identity_id = v_from.id
                 AND j.state = 'pending') THEN
        PERFORM support_refuse(409, 'identity_erasure_pending');
    END IF;

    WITH moved AS (
        UPDATE support_tickets k
        SET requester_identity_id = v_target.id,
            client_request_id = CASE
                WHEN k.client_request_id IS NOT NULL AND EXISTS (
                    SELECT 1 FROM support_tickets o
                    WHERE o.tenant_id = k.tenant_id AND o.requester_identity_id = v_target.id
                      AND o.client_request_id = k.client_request_id)
                THEN NULL ELSE k.client_request_id END
        WHERE k.tenant_id = v_t.id AND k.requester_identity_id = v_from.id
        RETURNING k.id
    )
    SELECT count(*)::int INTO v_moved FROM moved;

    IF v_from.merged_into IS NULL THEN
        UPDATE support_identities i SET merged_into = v_target.id, merged_at = NOW() WHERE i.id = v_from.id;
        UPDATE support_identities i SET merged_into = v_target.id WHERE i.merged_into = v_from.id;
    END IF;

    RETURN v_moved;
END;
$$;

COMMENT ON FUNCTION support.fn_support_merge_identities(UUID, TEXT, TEXT, TEXT) IS
    'Merges from-subject into to-subject (orphan-account merge): moves this tenant''s tickets'' requester, marks from merged_into the target (flattened); history untouched. Returns the moved count.';

-- ----------------------------------------------------------------------------
-- Categories
-- ----------------------------------------------------------------------------

CREATE OR REPLACE FUNCTION support.fn_support_create_category(
    p_tenant_id         UUID,
    p_name              TEXT,
    p_description       TEXT    DEFAULT NULL,
    p_emoji             TEXT    DEFAULT NULL,
    p_sort_order        INTEGER DEFAULT 0,
    p_default_priority  TEXT    DEFAULT 'normal',
    p_accepts_intake    BOOLEAN DEFAULT TRUE
)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t  support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_id UUID;
BEGIN
    BEGIN
        INSERT INTO support_categories (tenant_id, name, description, emoji, sort_order, default_priority, accepts_intake)
        VALUES (v_t.id, btrim(p_name), NULLIF(btrim(p_description), ''), NULLIF(btrim(p_emoji), ''),
                COALESCE(p_sort_order, 0), COALESCE(p_default_priority, 'normal'), COALESCE(p_accepts_intake, TRUE))
        RETURNING id INTO v_id;
    EXCEPTION
        WHEN unique_violation THEN PERFORM support_refuse(409, 'category_name_taken');
        WHEN check_violation OR not_null_violation THEN PERFORM support_refuse(422, 'category_invalid');
    END;
    RETURN v_id;
END;
$$;

COMMENT ON FUNCTION support.fn_support_create_category(UUID, TEXT, TEXT, TEXT, INTEGER, TEXT, BOOLEAN) IS
    'Creates a category in an active tenant (SU409 category_name_taken, SU422 category_invalid).';

-- Three-state: NULL keeps a field; '' clears description / emoji; the name can't be cleared.
CREATE OR REPLACE FUNCTION support.fn_support_update_category(
    p_tenant_id         UUID,
    p_category_id       UUID,
    p_name              TEXT    DEFAULT NULL,
    p_description       TEXT    DEFAULT NULL,
    p_emoji             TEXT    DEFAULT NULL,
    p_sort_order        INTEGER DEFAULT NULL,
    p_default_priority  TEXT    DEFAULT NULL,
    p_accepts_intake    BOOLEAN DEFAULT NULL,
    p_is_active         BOOLEAN DEFAULT NULL
)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t  support_tenants := support_tenant_row(p_tenant_id, 'write');
BEGIN
    BEGIN
        UPDATE support_categories c
        SET name             = COALESCE(btrim(p_name), c.name),
            description      = CASE WHEN p_description IS NULL THEN c.description ELSE NULLIF(btrim(p_description), '') END,
            emoji            = CASE WHEN p_emoji IS NULL THEN c.emoji ELSE NULLIF(btrim(p_emoji), '') END,
            sort_order       = COALESCE(p_sort_order, c.sort_order),
            default_priority = COALESCE(p_default_priority, c.default_priority),
            accepts_intake   = COALESCE(p_accepts_intake, c.accepts_intake),
            is_active        = COALESCE(p_is_active, c.is_active),
            updated_at       = NOW()
        WHERE c.tenant_id = v_t.id AND c.id = p_category_id;
    EXCEPTION
        WHEN unique_violation THEN PERFORM support_refuse(409, 'category_name_taken');
        WHEN check_violation OR not_null_violation THEN PERFORM support_refuse(422, 'category_invalid');
    END;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'category_not_found');
    END IF;
    RETURN p_category_id;
END;
$$;

COMMENT ON FUNCTION support.fn_support_update_category(UUID, UUID, TEXT, TEXT, TEXT, INTEGER, TEXT, BOOLEAN, BOOLEAN) IS
    'Updates a category (NULL keeps, '''' clears description/emoji).';

CREATE OR REPLACE FUNCTION support.fn_support_deactivate_category(p_tenant_id UUID, p_category_id UUID)
RETURNS BOOLEAN
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_active BOOLEAN;
BEGIN
    SELECT c.is_active INTO v_active FROM support_categories c
    WHERE c.tenant_id = v_t.id AND c.id = p_category_id FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'category_not_found');
    END IF;
    IF NOT v_active THEN
        RETURN FALSE;
    END IF;
    UPDATE support_categories c SET is_active = FALSE, updated_at = NOW() WHERE c.id = p_category_id;
    RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_deactivate_category(UUID, UUID) IS 'Soft-deletes a category; FALSE when it already was.';

-- ----------------------------------------------------------------------------
-- Tickets
-- ----------------------------------------------------------------------------

-- Opens a ticket. The number is the tenant's next (taken under the tenant row's lock, which also makes the
-- client_request_id check race-free). The same (requester, p_client_request_id) returns the existing ticket with
-- created = FALSE and changes nothing. p_refs = [{"kind": "...", "id": "..."}], already parsed by Support.Core and
-- validated by the adapter as the actor. The first message is a separate fn_support_add_message in the same
-- transaction (a filing carries up to four).
CREATE OR REPLACE FUNCTION support.fn_support_create_ticket(
    p_tenant_id             UUID,
    p_requester_identity_id UUID,
    p_subject               TEXT,
    p_origin                TEXT,
    p_created_via           TEXT,
    p_actor_identity_id     UUID  DEFAULT NULL,
    p_category_id           UUID  DEFAULT NULL,
    p_client_request_id     TEXT  DEFAULT NULL,
    p_refs                  JSONB DEFAULT '[]'::jsonb,
    p_via_caller            TEXT  DEFAULT NULL
)
RETURNS TABLE (ticket_id UUID, number BIGINT, created BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t         support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_actor     UUID := COALESCE(p_actor_identity_id, p_requester_identity_id);
    v_subject   TEXT := btrim(p_subject);
    v_cat       support_categories;
    v_priority  TEXT := 'normal';
    v_number    BIGINT;
    v_id        UUID;
    v_ref       JSONB;
BEGIN
    PERFORM support_require_identity(v_t, p_requester_identity_id);
    IF v_actor <> p_requester_identity_id THEN
        PERFORM support_require_identity(v_t, v_actor);
    END IF;

    IF v_subject IS NULL OR char_length(v_subject) NOT BETWEEN 1 AND 300 THEN
        PERFORM support_refuse(422, 'subject_invalid');
    END IF;
    IF p_origin IS NULL OR p_origin NOT IN ('web', 'discord') THEN
        PERFORM support_refuse(422, 'origin_invalid');
    END IF;
    IF p_created_via IS NULL OR p_created_via NOT IN ('web', 'discord', 'intake', 'security_report', 'staff') THEN
        PERFORM support_refuse(422, 'created_via_invalid');
    END IF;
    IF p_client_request_id IS NOT NULL AND char_length(p_client_request_id) NOT BETWEEN 1 AND 128 THEN
        PERFORM support_refuse(422, 'client_request_id_invalid');
    END IF;
    IF p_refs IS NOT NULL AND jsonb_typeof(p_refs) <> 'array' THEN
        PERFORM support_refuse(422, 'ref_invalid');
    END IF;

    IF p_category_id IS NOT NULL THEN
        SELECT * INTO v_cat FROM support_categories c WHERE c.tenant_id = v_t.id AND c.id = p_category_id;
        IF NOT FOUND THEN
            PERFORM support_refuse(404, 'category_not_found');
        END IF;
        IF NOT v_cat.is_active THEN
            PERFORM support_refuse(409, 'category_inactive');
        END IF;
        -- A requester's new ticket only where the category takes them (filed-report categories don't).
        IF NOT v_cat.accepts_intake AND p_created_via IN ('web', 'discord', 'intake') THEN
            PERFORM support_refuse(409, 'category_closed_to_intake');
        END IF;
        v_priority := v_cat.default_priority;
    END IF;

    -- Serializes ticket creation per tenant: the number and the request-id check below.
    PERFORM 1 FROM support_tenants t WHERE t.id = v_t.id FOR UPDATE;

    IF p_client_request_id IS NOT NULL THEN
        SELECT k.id, k.number INTO v_id, v_number FROM support_tickets k
        WHERE k.tenant_id = v_t.id AND k.requester_identity_id = p_requester_identity_id
          AND k.client_request_id = p_client_request_id;
        IF FOUND THEN
            RETURN QUERY SELECT v_id, v_number, FALSE;
            RETURN;
        END IF;
    END IF;

    UPDATE support_tenants t SET next_number = t.next_number + 1, updated_at = NOW()
    WHERE t.id = v_t.id
    RETURNING t.next_number - 1 INTO v_number;

    INSERT INTO support_tickets (tenant_id, number, category_id, requester_identity_id, status, priority, subject,
                                 origin, created_via, discord_tainted, client_request_id)
    VALUES (v_t.id, v_number, p_category_id, p_requester_identity_id, 'open', v_priority, v_subject,
            p_origin, p_created_via, p_origin = 'discord', p_client_request_id)
    RETURNING id INTO v_id;

    FOR v_ref IN SELECT e FROM jsonb_array_elements(COALESCE(p_refs, '[]'::jsonb)) e LOOP
        BEGIN
            INSERT INTO support_ticket_refs (tenant_id, ticket_id, ref_kind, ref_id, added_by_identity_id, validated_at)
            VALUES (v_t.id, v_id, v_ref ->> 'kind', v_ref ->> 'id', v_actor, NOW())
            ON CONFLICT ON CONSTRAINT support_ticket_refs_unique DO NOTHING;
        EXCEPTION WHEN check_violation OR not_null_violation THEN
            PERFORM support_refuse(422, 'ref_invalid');
        END;
    END LOOP;

    PERFORM support_add_event(v_t.id, v_id, 'created', v_actor, p_via_caller, NULL, 'open', NULL);
    PERFORM support_notify(v_t.id, v_number, 'ticket_created', 'requester', 'open');

    RETURN QUERY SELECT v_id, v_number, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_create_ticket(UUID, UUID, TEXT, TEXT, TEXT, UUID, UUID, TEXT, JSONB, TEXT) IS
    'Opens a ticket (next tenant number, refs, created event); the same client_request_id returns the same ticket.';

-- Adds a message, with its files, and applies 's automatic transitions.
--   p_author_role: requester (must be the ticket's requester), staff, participant, system (no author).
--   p_attachments: [{"uploadId": uuid, "objectKey": "t/{tenant}/k/{ticket}/{random}", "sizeBytes": n, "sha256": hex}],
--     each a sealed copy of one of the author's open upload records (same tenant; the ticket's, or ticketless); the
--     record is consumed, and file name and content type are the record's.
--   Idempotent by p_client_message_id (or p_discord_message_id): a repeat returns the stored message with
--     duplicate = TRUE and does nothing else; the caller then deletes the sealed copies it made for the repeat.
CREATE OR REPLACE FUNCTION support.fn_support_add_message(
    p_tenant_id             UUID,
    p_number                BIGINT,
    p_author_identity_id    UUID,
    p_author_role           TEXT,
    p_visibility            TEXT,
    p_content               TEXT,
    p_origin                TEXT,
    p_client_message_id     TEXT    DEFAULT NULL,
    p_staff_masked          BOOLEAN DEFAULT FALSE,
    p_is_assistant          BOOLEAN DEFAULT FALSE,
    p_set_waiting           BOOLEAN DEFAULT FALSE,
    p_discord_message_id    BIGINT  DEFAULT NULL,
    p_attachments           JSONB   DEFAULT '[]'::jsonb,
    p_via_caller            TEXT    DEFAULT NULL
)
RETURNS TABLE (message_id UUID, seq BIGINT, duplicate BOOLEAN, ticket_status TEXT, status_changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t         support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k         support_tickets;
    v_existing  support_messages;
    v_msg_id    UUID;
    v_seq       BIGINT;
    v_new       TEXT;
    v_att       JSONB;
    v_rec       support_upload_records;
    v_att_id    UUID;
    v_upload_id UUID;
    v_size      BIGINT;
    v_count     INTEGER := 0;
BEGIN
    IF p_author_role IS NULL OR p_author_role NOT IN ('requester', 'staff', 'participant', 'system') THEN
        PERFORM support_refuse(422, 'author_role_invalid');
    END IF;
    IF p_visibility IS NULL OR p_visibility NOT IN ('public', 'internal') THEN
        PERFORM support_refuse(422, 'visibility_invalid');
    END IF;
    IF p_visibility = 'internal' AND p_author_role NOT IN ('staff', 'system') THEN
        PERFORM support_refuse(422, 'visibility_invalid');
    END IF;
    IF p_origin IS NULL OR p_origin NOT IN ('web', 'discord') THEN
        PERFORM support_refuse(422, 'origin_invalid');
    END IF;
    IF COALESCE(p_staff_masked, FALSE) AND p_author_role <> 'staff' THEN
        PERFORM support_refuse(422, 'staff_masked_invalid');
    END IF;
    IF p_attachments IS NOT NULL AND jsonb_typeof(p_attachments) <> 'array' THEN
        PERFORM support_refuse(422, 'attachments_invalid');
    END IF;
    IF p_author_role = 'system' THEN
        IF p_author_identity_id IS NOT NULL THEN
            PERFORM support_require_identity(v_t, p_author_identity_id);
        END IF;
        IF jsonb_array_length(COALESCE(p_attachments, '[]'::jsonb)) > 0 THEN
            PERFORM support_refuse(422, 'attachments_invalid', 'A system message carries no uploads.');
        END IF;
    ELSE
        IF p_author_identity_id IS NULL THEN
            PERFORM support_refuse(422, 'author_required');
        END IF;
        PERFORM support_require_identity(v_t, p_author_identity_id);
    END IF;
    IF p_client_message_id IS NOT NULL AND char_length(p_client_message_id) NOT BETWEEN 1 AND 128 THEN
        PERFORM support_refuse(422, 'client_message_id_invalid');
    END IF;

    v_k := support_ticket_for_update(v_t.id, p_number);

    -- A requester writes only on their own ticket; anyone else's is the uniform not-found.
    IF p_author_role = 'requester' AND p_author_identity_id <> v_k.requester_identity_id THEN
        PERFORM support_refuse(404, 'ticket_not_found');
    END IF;
    IF p_author_role = 'participant' AND p_author_identity_id = v_k.requester_identity_id THEN
        PERFORM support_refuse(422, 'author_role_invalid', 'The requester writes as requester.');
    END IF;

    -- Repeat of a send already stored.
    IF p_client_message_id IS NOT NULL THEN
        SELECT * INTO v_existing FROM support_messages m
        WHERE m.tenant_id = v_t.id AND m.ticket_id = v_k.id AND m.client_message_id = p_client_message_id;
    END IF;
    IF v_existing.id IS NULL AND p_discord_message_id IS NOT NULL THEN
        SELECT * INTO v_existing FROM support_messages m
        WHERE m.tenant_id = v_t.id AND m.discord_message_id = p_discord_message_id;
    END IF;
    IF v_existing.id IS NOT NULL THEN
        -- The stored author as the person they are now: a send stored under an identity merged since is the same
        -- person's repeat (fn_support_merge_identities).
        IF v_existing.ticket_id <> v_k.id
           OR (SELECT COALESCE(i.merged_into, i.id) FROM support_identities i WHERE i.id = v_existing.author_identity_id)
              IS DISTINCT FROM p_author_identity_id THEN
            PERFORM support_refuse(409, 'client_message_id_conflict');
        END IF;
        RETURN QUERY SELECT v_existing.id, v_existing.seq, TRUE, v_k.status, FALSE;
        RETURN;
    END IF;

    -- Closed: replies are disabled; staff may still add an internal note, and the system may record a closing line.
    IF v_k.status = 'closed' AND NOT (p_visibility = 'internal' OR p_author_role = 'system') THEN
        PERFORM support_refuse(409, 'ticket_closed');
    END IF;

    IF COALESCE(btrim(p_content), '') = '' AND jsonb_array_length(COALESCE(p_attachments, '[]'::jsonb)) = 0 THEN
        PERFORM support_refuse(422, 'content_required');
    END IF;

    INSERT INTO support_messages (tenant_id, ticket_id, author_identity_id, author_role, visibility, staff_masked,
                                  is_assistant, content, origin, client_message_id, discord_message_id)
    VALUES (v_t.id, v_k.id, p_author_identity_id, p_author_role, p_visibility, COALESCE(p_staff_masked, FALSE),
            COALESCE(p_is_assistant, FALSE), COALESCE(p_content, ''), p_origin, p_client_message_id, p_discord_message_id)
    RETURNING id, support_messages.seq INTO v_msg_id, v_seq;

    -- Seal at send: every file binds to this message here, in this transaction, or nothing is stored.
    FOR v_att IN SELECT e FROM jsonb_array_elements(COALESCE(p_attachments, '[]'::jsonb)) e LOOP
        v_count := v_count + 1;
        IF v_count > 10 THEN
            PERFORM support_refuse(422, 'attachments_invalid', 'At most 10 files per message.');
        END IF;
        -- A malformed element is the caller's 422, never a raw cast error (22P02).
        IF jsonb_typeof(v_att) <> 'object' OR jsonb_typeof(v_att -> 'uploadId') IS DISTINCT FROM 'string'
           OR jsonb_typeof(v_att -> 'objectKey') IS DISTINCT FROM 'string'
           OR jsonb_typeof(v_att -> 'sizeBytes') IS DISTINCT FROM 'number'
           OR jsonb_typeof(v_att -> 'sha256') IS DISTINCT FROM 'string' THEN
            PERFORM support_refuse(422, 'attachments_invalid');
        END IF;
        BEGIN
            v_upload_id := (v_att ->> 'uploadId')::uuid;
            v_size := (v_att ->> 'sizeBytes')::bigint;
        EXCEPTION WHEN invalid_text_representation OR numeric_value_out_of_range THEN
            PERFORM support_refuse(422, 'attachments_invalid');
        END;
        SELECT * INTO v_rec FROM support_upload_records u
        WHERE u.id = v_upload_id
          AND u.tenant_id = v_t.id
          -- Minted by this person, under this identity or one merged into it since.
          AND (u.uploader_identity_id = p_author_identity_id
               OR u.uploader_identity_id IN (SELECT i.id FROM support_identities i WHERE i.merged_into = p_author_identity_id))
          AND u.consumed_at IS NULL
          AND u.expires_at > NOW()
          AND (u.ticket_id IS NULL OR u.ticket_id = v_k.id)
        FOR UPDATE;
        IF NOT FOUND THEN
            PERFORM support_refuse(404, 'upload_not_found');
        END IF;
        IF v_size IS NULL OR v_size < 0 THEN
            PERFORM support_refuse(422, 'attachments_invalid');
        END IF;
        IF v_size > v_rec.ceiling_bytes OR v_size > v_t.attachment_ceiling_bytes THEN
            PERFORM support_refuse(413, 'file_too_large');
        END IF;
        BEGIN
            INSERT INTO support_attachments (tenant_id, ticket_id, message_id, uploader_identity_id, object_key, file_name,
                                             size_bytes, content_type, source, sha256)
            VALUES (v_t.id, v_k.id, v_msg_id, p_author_identity_id, v_att ->> 'objectKey', v_rec.file_name,
                    v_size, v_rec.content_type, p_origin, lower(v_att ->> 'sha256'))
            RETURNING id INTO v_att_id;
        EXCEPTION
            WHEN check_violation OR not_null_violation OR unique_violation THEN
                PERFORM support_refuse(422, 'attachments_invalid');
        END;
        UPDATE support_upload_records u
        SET consumed_at = NOW(), attachment_id = v_att_id, ticket_id = v_k.id
        WHERE u.id = v_rec.id;
    END LOOP;

    --  automatic transitions (today's fn_add_ticket_message). Internal notes, system lines and assistant
    -- bookkeeping never move status.
    IF p_visibility = 'public' AND NOT COALESCE(p_is_assistant, FALSE) THEN
        IF p_author_role IN ('requester', 'participant') AND v_k.status IN ('waiting', 'resolved') THEN
            v_new := CASE WHEN v_k.assignee_identity_id IS NOT NULL THEN 'in_progress' ELSE 'open' END;
        ELSIF p_author_role = 'staff' AND COALESCE(p_set_waiting, FALSE) AND v_k.status IN ('open', 'in_progress') THEN
            v_new := 'waiting';
        ELSIF p_author_role = 'staff' AND NOT COALESCE(p_set_waiting, FALSE) AND v_k.status = 'open' THEN
            v_new := 'in_progress';
        END IF;
    END IF;

    UPDATE support_tickets k
    SET status = COALESCE(v_new, k.status),
        discord_tainted = k.discord_tainted OR p_origin = 'discord',
        updated_at = NOW()
    WHERE k.id = v_k.id;

    IF v_new IS NOT NULL THEN
        PERFORM support_add_event(v_t.id, v_k.id, 'status', p_author_identity_id, p_via_caller, v_k.status, v_new, NULL);
    END IF;

    PERFORM support_notify(v_t.id, v_k.number, 'message_created',
                           CASE WHEN p_visibility = 'internal' THEN 'staff' ELSE 'requester' END, COALESCE(v_new, v_k.status));

    RETURN QUERY SELECT v_msg_id, v_seq, FALSE, COALESCE(v_new, v_k.status), v_new IS NOT NULL;
END;
$$;

COMMENT ON FUNCTION support.fn_support_add_message(UUID, BIGINT, UUID, TEXT, TEXT, TEXT, TEXT, TEXT, BOOLEAN, BOOLEAN, BOOLEAN, BIGINT, JSONB, TEXT) IS
    'Adds a message with its sealed files (consuming upload records) and applies the automatic status transitions; idempotent per client_message_id.';

-- A status change by hand. staff: the staff column (closed is left only by fn_support_reopen); requester: close
-- their own ticket; system: close (a Discord channel deleted outside the bot). The same status is a no-op.
CREATE OR REPLACE FUNCTION support.fn_support_set_status(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_actor_identity_id UUID,
    p_actor_role        TEXT,
    p_status            TEXT,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (ticket_status TEXT, changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t  support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k  support_tickets;
BEGIN
    IF p_status IS NULL OR p_status NOT IN ('open', 'in_progress', 'waiting', 'resolved', 'closed') THEN
        PERFORM support_refuse(422, 'status_invalid');
    END IF;
    IF p_actor_role IS NULL OR p_actor_role NOT IN ('staff', 'requester', 'system') THEN
        PERFORM support_refuse(422, 'actor_role_invalid');
    END IF;
    IF p_actor_role = 'system' THEN
        IF p_actor_identity_id IS NOT NULL THEN
            PERFORM support_require_identity(v_t, p_actor_identity_id);
        END IF;
    ELSE
        IF p_actor_identity_id IS NULL THEN
            PERFORM support_refuse(422, 'actor_required');
        END IF;
        PERFORM support_require_identity(v_t, p_actor_identity_id);
    END IF;

    v_k := support_ticket_for_update(v_t.id, p_number);

    IF p_actor_role = 'requester' AND p_actor_identity_id <> v_k.requester_identity_id THEN
        PERFORM support_refuse(404, 'ticket_not_found');
    END IF;

    IF v_k.status = p_status THEN
        RETURN QUERY SELECT v_k.status, FALSE;
        RETURN;
    END IF;
    IF v_k.status = 'closed' THEN
        PERFORM support_refuse(409, 'ticket_closed');
    END IF;
    IF p_actor_role IN ('requester', 'system') AND p_status <> 'closed' THEN
        PERFORM support_refuse(409, 'transition_not_allowed');
    END IF;
    IF p_actor_role = 'staff' AND NOT support_staff_transition_allowed(v_k.status, p_status) THEN
        PERFORM support_refuse(409, 'transition_not_allowed');
    END IF;

    UPDATE support_tickets k
    SET status = p_status,
        closed_at = CASE WHEN p_status = 'closed' THEN NOW() ELSE k.closed_at END,
        closed_by_identity_id = CASE WHEN p_status = 'closed' THEN p_actor_identity_id ELSE k.closed_by_identity_id END,
        updated_at = NOW()
    WHERE k.id = v_k.id;

    PERFORM support_add_event(v_t.id, v_k.id, 'status', p_actor_identity_id, p_via_caller, v_k.status, p_status, NULL);
    PERFORM support_notify(v_t.id, v_k.number, 'status', 'requester', p_status);

    RETURN QUERY SELECT p_status, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_set_status(UUID, BIGINT, UUID, TEXT, TEXT, TEXT) IS
    'Status by hand (staff column; requester/system close only); same status is a no-op; closed only via reopen.';

CREATE OR REPLACE FUNCTION support.fn_support_set_priority(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_actor_identity_id UUID,
    p_priority          TEXT,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (priority TEXT, changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t  support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k  support_tickets;
BEGIN
    IF p_priority IS NULL OR p_priority NOT IN ('low', 'normal', 'high', 'urgent') THEN
        PERFORM support_refuse(422, 'priority_invalid');
    END IF;
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    v_k := support_ticket_for_update(v_t.id, p_number);
    IF v_k.priority = p_priority THEN
        RETURN QUERY SELECT v_k.priority, FALSE;
        RETURN;
    END IF;
    UPDATE support_tickets k SET priority = p_priority, updated_at = NOW() WHERE k.id = v_k.id;
    PERFORM support_add_event(v_t.id, v_k.id, 'priority', p_actor_identity_id, p_via_caller, v_k.priority, p_priority, NULL);
    PERFORM support_notify(v_t.id, v_k.number, 'priority', 'staff', v_k.status);
    RETURN QUERY SELECT p_priority, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_set_priority(UUID, BIGINT, UUID, TEXT, TEXT) IS 'Sets priority (staff); evented for staff only.';

-- NULL clears the category. A move to another category is a "transfer" and evented.
CREATE OR REPLACE FUNCTION support.fn_support_set_category(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_actor_identity_id UUID,
    p_category_id       UUID,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (category_id UUID, changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t       support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k       support_tickets;
    v_active  BOOLEAN;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    IF p_category_id IS NOT NULL THEN
        SELECT c.is_active INTO v_active FROM support_categories c WHERE c.tenant_id = v_t.id AND c.id = p_category_id;
        IF NOT FOUND THEN
            PERFORM support_refuse(404, 'category_not_found');
        END IF;
        IF NOT v_active THEN
            PERFORM support_refuse(409, 'category_inactive');
        END IF;
    END IF;
    v_k := support_ticket_for_update(v_t.id, p_number);
    IF v_k.category_id IS NOT DISTINCT FROM p_category_id THEN
        RETURN QUERY SELECT v_k.category_id, FALSE;
        RETURN;
    END IF;
    UPDATE support_tickets k SET category_id = p_category_id, updated_at = NOW() WHERE k.id = v_k.id;
    PERFORM support_add_event(v_t.id, v_k.id, 'category', p_actor_identity_id, p_via_caller,
                              v_k.category_id::text, p_category_id::text, NULL);
    PERFORM support_notify(v_t.id, v_k.number, 'category', 'staff', v_k.status);
    RETURN QUERY SELECT p_category_id, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_set_category(UUID, BIGINT, UUID, UUID, TEXT) IS 'Moves a ticket to a category (NULL clears); evented for staff.';

-- Assign (NULL unassigns). Assigning an open ticket moves it to in_progress. A closed ticket can't be assigned.
-- Whether the assignee holds ticket.act is the adapter's answer, checked by the service before this call.
CREATE OR REPLACE FUNCTION support.fn_support_assign(
    p_tenant_id             UUID,
    p_number                BIGINT,
    p_actor_identity_id     UUID,
    p_assignee_identity_id  UUID,
    p_via_caller            TEXT DEFAULT NULL
)
RETURNS TABLE (assignee_identity_id UUID, ticket_status TEXT, changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t    support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k    support_tickets;
    v_new  TEXT;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    IF p_assignee_identity_id IS NOT NULL THEN
        PERFORM support_require_identity(v_t, p_assignee_identity_id);
    END IF;
    v_k := support_ticket_for_update(v_t.id, p_number);
    IF v_k.status = 'closed' THEN
        PERFORM support_refuse(409, 'ticket_closed');
    END IF;
    IF v_k.assignee_identity_id IS NOT DISTINCT FROM p_assignee_identity_id THEN
        RETURN QUERY SELECT v_k.assignee_identity_id, v_k.status, FALSE;
        RETURN;
    END IF;

    v_new := CASE WHEN p_assignee_identity_id IS NOT NULL AND v_k.status = 'open' THEN 'in_progress' END;

    UPDATE support_tickets k
    SET assignee_identity_id = p_assignee_identity_id, status = COALESCE(v_new, k.status), updated_at = NOW()
    WHERE k.id = v_k.id;

    PERFORM support_add_event(v_t.id, v_k.id, 'assigned', p_actor_identity_id, p_via_caller,
                              v_k.assignee_identity_id::text, p_assignee_identity_id::text, NULL);
    IF v_new IS NOT NULL THEN
        PERFORM support_add_event(v_t.id, v_k.id, 'status', p_actor_identity_id, p_via_caller, v_k.status, v_new, NULL);
    END IF;
    PERFORM support_notify(v_t.id, v_k.number, 'assigned', 'staff', COALESCE(v_new, v_k.status));

    RETURN QUERY SELECT p_assignee_identity_id, COALESCE(v_new, v_k.status), TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_assign(UUID, BIGINT, UUID, UUID, TEXT) IS
    'Assigns (NULL unassigns); open -> in_progress on assign; refused on a closed ticket.';

-- Staff reopen: closed -> open, assignee kept, a required note, recorded `reopened`. Refused for a ticket whose
-- requester was erased (SU409 ticket_redacted). A pending reopen request is answered by it.
CREATE OR REPLACE FUNCTION support.fn_support_reopen(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_actor_identity_id UUID,
    p_note              TEXT,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (ticket_status TEXT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t  support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k  support_tickets;
BEGIN
    IF p_note IS NULL OR btrim(p_note) = '' THEN
        PERFORM support_refuse(422, 'note_required');
    END IF;
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    v_k := support_ticket_for_update(v_t.id, p_number);
    IF v_k.status <> 'closed' THEN
        PERFORM support_refuse(409, 'ticket_not_closed');
    END IF;
    IF v_k.redacted_at IS NOT NULL THEN
        PERFORM support_refuse(409, 'ticket_redacted');
    END IF;

    UPDATE support_tickets k
    SET status = 'open', closed_at = NULL, closed_by_identity_id = NULL, reopen_requested_at = NULL, updated_at = NOW()
    WHERE k.id = v_k.id;

    PERFORM support_add_event(v_t.id, v_k.id, 'reopened', p_actor_identity_id, p_via_caller, 'closed', 'open', btrim(p_note));
    PERFORM support_notify(v_t.id, v_k.number, 'status', 'requester', 'open');
    RETURN QUERY SELECT 'open'::text;
END;
$$;

COMMENT ON FUNCTION support.fn_support_reopen(UUID, BIGINT, UUID, TEXT, TEXT) IS
    'Staff reopen: closed -> open with a required note (SU409 ticket_not_closed / ticket_redacted, SU422 note_required).';

-- Requester's "request reopen" on their closed ticket: one pending at a time.
CREATE OR REPLACE FUNCTION support.fn_support_request_reopen(
    p_tenant_id             UUID,
    p_number                BIGINT,
    p_requester_identity_id UUID,
    p_note                  TEXT DEFAULT NULL,
    p_via_caller            TEXT DEFAULT NULL
)
RETURNS TIMESTAMPTZ
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t  support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k  support_tickets;
    v_at TIMESTAMPTZ := NOW();
BEGIN
    PERFORM support_require_identity(v_t, p_requester_identity_id);
    v_k := support_ticket_for_update(v_t.id, p_number);
    IF v_k.requester_identity_id <> p_requester_identity_id THEN
        PERFORM support_refuse(404, 'ticket_not_found');
    END IF;
    IF v_k.status <> 'closed' THEN
        PERFORM support_refuse(409, 'ticket_not_closed');
    END IF;
    IF v_k.redacted_at IS NOT NULL THEN
        PERFORM support_refuse(409, 'ticket_redacted');
    END IF;
    IF v_k.reopen_requested_at IS NOT NULL THEN
        PERFORM support_refuse(409, 'reopen_already_requested');
    END IF;

    UPDATE support_tickets k SET reopen_requested_at = v_at, updated_at = NOW() WHERE k.id = v_k.id;
    PERFORM support_add_event(v_t.id, v_k.id, 'reopen_requested', p_requester_identity_id, p_via_caller, NULL, NULL,
                              NULLIF(btrim(p_note), ''));
    PERFORM support_notify(v_t.id, v_k.number, 'reopen_requested', 'requester', 'closed');
    RETURN v_at;
END;
$$;

COMMENT ON FUNCTION support.fn_support_request_reopen(UUID, BIGINT, UUID, TEXT, TEXT) IS
    'Requester asks to reopen their closed ticket (SU409 ticket_not_closed / reopen_already_requested).';

CREATE OR REPLACE FUNCTION support.fn_support_decline_reopen(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_actor_identity_id UUID,
    p_note              TEXT,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS BOOLEAN
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t  support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k  support_tickets;
BEGIN
    IF p_note IS NULL OR btrim(p_note) = '' THEN
        PERFORM support_refuse(422, 'note_required');
    END IF;
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    v_k := support_ticket_for_update(v_t.id, p_number);
    IF v_k.reopen_requested_at IS NULL THEN
        PERFORM support_refuse(409, 'reopen_not_requested');
    END IF;
    UPDATE support_tickets k SET reopen_requested_at = NULL, updated_at = NOW() WHERE k.id = v_k.id;
    PERFORM support_add_event(v_t.id, v_k.id, 'reopen_declined', p_actor_identity_id, p_via_caller, NULL, NULL, btrim(p_note));
    PERFORM support_notify(v_t.id, v_k.number, 'reopen_declined', 'requester', 'closed');
    RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_decline_reopen(UUID, BIGINT, UUID, TEXT, TEXT) IS
    'Staff decline a pending reopen request, with a note (SU409 reopen_not_requested).';

-- ----------------------------------------------------------------------------
-- Uploads and attachments
-- ----------------------------------------------------------------------------

-- Mints an upload record (24 h). p_actor_role 'requester' may name only their own ticket; 'staff' any in the tenant;
-- no ticket for a new ticket's first message. Refuses over the tenant's ceiling (SU413 file_too_large) and an 11th open
-- record for the identity (SU429 upload_limit_reached: open = unconsumed and unexpired, across tenants, counted under a
-- per-identity lock so two mints can't both see 9).
CREATE OR REPLACE FUNCTION support.fn_support_mint_upload(
    p_tenant_id             UUID,
    p_uploader_identity_id  UUID,
    p_actor_role            TEXT,
    p_file_name             TEXT,
    p_content_type          TEXT,
    p_size_bytes            BIGINT,
    p_ticket_number         BIGINT DEFAULT NULL
)
RETURNS TABLE (upload_id UUID, staging_key TEXT, ceiling_bytes BIGINT, expires_at TIMESTAMPTZ)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t          support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_ticket_id  UUID;
    v_requester  UUID;
    v_status     TEXT;
    v_open       INTEGER;
    v_id         UUID := gen_random_uuid();
    v_expires    TIMESTAMPTZ := NOW() + INTERVAL '24 hours';
BEGIN
    IF p_actor_role IS NULL OR p_actor_role NOT IN ('requester', 'staff') THEN
        PERFORM support_refuse(422, 'actor_role_invalid');
    END IF;
    PERFORM support_require_identity(v_t, p_uploader_identity_id);
    IF p_file_name IS NULL OR char_length(btrim(p_file_name)) NOT BETWEEN 1 AND 255 THEN
        PERFORM support_refuse(422, 'file_name_invalid');
    END IF;
    IF p_content_type IS NULL OR char_length(btrim(p_content_type)) NOT BETWEEN 1 AND 100 THEN
        PERFORM support_refuse(422, 'content_type_invalid');
    END IF;
    IF p_size_bytes IS NULL OR p_size_bytes <= 0 THEN
        PERFORM support_refuse(422, 'size_invalid');
    END IF;
    IF p_size_bytes > v_t.attachment_ceiling_bytes THEN
        PERFORM support_refuse(413, 'file_too_large');
    END IF;

    IF p_ticket_number IS NOT NULL THEN
        SELECT k.id, k.requester_identity_id, k.status INTO v_ticket_id, v_requester, v_status
        FROM support_tickets k WHERE k.tenant_id = v_t.id AND k.number = p_ticket_number;
        IF NOT FOUND OR (p_actor_role = 'requester' AND v_requester <> p_uploader_identity_id) THEN
            PERFORM support_refuse(404, 'ticket_not_found');
        END IF;
        IF v_status = 'closed' AND p_actor_role = 'requester' THEN
            PERFORM support_refuse(409, 'ticket_closed');
        END IF;
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext('support_upload_mint'), hashtext(p_uploader_identity_id::text));

    SELECT count(*) INTO v_open FROM support_upload_records u
    WHERE u.uploader_identity_id = p_uploader_identity_id AND u.consumed_at IS NULL AND u.expires_at > NOW();
    IF v_open >= 10 THEN
        PERFORM support_refuse(429, 'upload_limit_reached');
    END IF;

    INSERT INTO support_upload_records (id, tenant_id, ticket_id, uploader_identity_id, staging_key, file_name,
                                        content_type, ceiling_bytes, expires_at)
    VALUES (v_id, v_t.id, v_ticket_id, p_uploader_identity_id, 'stg/' || v_id::text, btrim(p_file_name),
            btrim(p_content_type), v_t.attachment_ceiling_bytes, v_expires);

    RETURN QUERY SELECT v_id, 'stg/' || v_id::text, v_t.attachment_ceiling_bytes, v_expires;
END;
$$;

COMMENT ON FUNCTION support.fn_support_mint_upload(UUID, UUID, TEXT, TEXT, TEXT, BIGINT, BIGINT) IS
    'Mints a 24 h single-use upload record (SU413 file_too_large; SU429 upload_limit_reached at 10 open per identity).';

-- Deletes expired, unconsumed upload records and returns their staging keys for the object sweep. Any state.
CREATE OR REPLACE FUNCTION support.fn_support_sweep_upload_records(p_tenant_id UUID, p_limit INTEGER DEFAULT 500)
RETURNS TABLE (staging_key TEXT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t support_tenants := support_tenant_row(p_tenant_id, 'any');
BEGIN
    RETURN QUERY
    WITH doomed AS (
        SELECT u.id FROM support_upload_records u
        WHERE u.tenant_id = v_t.id AND u.consumed_at IS NULL AND u.expires_at <= NOW()
        ORDER BY u.expires_at
        LIMIT GREATEST(COALESCE(p_limit, 500), 1)
        FOR UPDATE SKIP LOCKED
    )
    DELETE FROM support_upload_records u USING doomed WHERE u.id = doomed.id
    RETURNING u.staging_key;
END;
$$;

COMMENT ON FUNCTION support.fn_support_sweep_upload_records(UUID, INTEGER) IS
    'Deletes expired unconsumed upload records; returns their staging keys.';

-- A file the bot streamed from a captured Discord message, written straight to its final key. Exactly once per
-- Discord attachment id.
CREATE OR REPLACE FUNCTION support.fn_support_add_discord_attachment(
    p_tenant_id             UUID,
    p_discord_message_id    BIGINT,
    p_object_key            TEXT,
    p_file_name             TEXT,
    p_size_bytes            BIGINT,
    p_content_type          TEXT,
    p_discord_attachment_id BIGINT,
    p_sha256                TEXT
)
RETURNS TABLE (attachment_id UUID, duplicate BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t    support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_m    support_messages;
    v_id   UUID;
BEGIN
    IF p_discord_attachment_id IS NULL THEN
        PERFORM support_refuse(422, 'attachments_invalid');
    END IF;
    SELECT a.id INTO v_id FROM support_attachments a
    WHERE a.tenant_id = v_t.id AND a.discord_attachment_id = p_discord_attachment_id;
    IF FOUND THEN
        RETURN QUERY SELECT v_id, TRUE;
        RETURN;
    END IF;

    SELECT * INTO v_m FROM support_messages m WHERE m.tenant_id = v_t.id AND m.discord_message_id = p_discord_message_id;
    IF NOT FOUND OR v_m.author_identity_id IS NULL THEN
        PERFORM support_refuse(404, 'message_not_found');
    END IF;
    IF p_size_bytes IS NULL OR p_size_bytes < 0 THEN
        PERFORM support_refuse(422, 'attachments_invalid');
    END IF;
    IF p_size_bytes > v_t.attachment_ceiling_bytes THEN
        PERFORM support_refuse(413, 'file_too_large');
    END IF;

    BEGIN
        INSERT INTO support_attachments (tenant_id, ticket_id, message_id, uploader_identity_id, object_key, file_name,
                                         size_bytes, content_type, source, discord_attachment_id, sha256)
        VALUES (v_t.id, v_m.ticket_id, v_m.id, v_m.author_identity_id, p_object_key, p_file_name, p_size_bytes,
                p_content_type, 'discord', p_discord_attachment_id, lower(p_sha256))
        RETURNING id INTO v_id;
    EXCEPTION WHEN check_violation OR not_null_violation OR unique_violation THEN
        PERFORM support_refuse(422, 'attachments_invalid');
    END;
    RETURN QUERY SELECT v_id, FALSE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_add_discord_attachment(UUID, BIGINT, TEXT, TEXT, BIGINT, TEXT, BIGINT, TEXT) IS
    'Records a captured Discord file on its message (once per Discord attachment id).';

-- ----------------------------------------------------------------------------
-- Transport bindings and the delivery owner
-- ----------------------------------------------------------------------------

CREATE OR REPLACE FUNCTION support.fn_support_bind_transport(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_application_id    BIGINT,
    p_guild_id          BIGINT,
    p_channel_id        BIGINT,
    p_actor_identity_id UUID DEFAULT NULL,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t   support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k   support_tickets;
    v_id  UUID;
BEGIN
    IF p_actor_identity_id IS NOT NULL THEN
        PERFORM support_require_identity(v_t, p_actor_identity_id);
    END IF;
    v_k := support_ticket_for_update(v_t.id, p_number);
    IF EXISTS (SELECT 1 FROM support_transport_bindings b WHERE b.ticket_id = v_k.id AND b.unbound_at IS NULL) THEN
        PERFORM support_refuse(409, 'ticket_already_bound');
    END IF;
    BEGIN
        INSERT INTO support_transport_bindings (tenant_id, ticket_id, application_id, guild_id, channel_id)
        VALUES (v_t.id, v_k.id, p_application_id, p_guild_id, p_channel_id)
        RETURNING id INTO v_id;
    EXCEPTION
        WHEN unique_violation THEN PERFORM support_refuse(409, 'channel_already_bound');
        WHEN check_violation OR not_null_violation THEN PERFORM support_refuse(422, 'binding_invalid');
    END;
    UPDATE support_tickets k SET discord_tainted = TRUE, updated_at = NOW() WHERE k.id = v_k.id;
    -- The event names the binding, never the channel: erasure clears a binding's Discord ids, and the append-only guard
    -- would keep a channel id written into an event forever.
    PERFORM support_add_event(v_t.id, v_k.id, 'transport_bound', p_actor_identity_id, p_via_caller, NULL,
                              v_id::text, NULL);
    RETURN v_id;
END;
$$;

COMMENT ON FUNCTION support.fn_support_bind_transport(UUID, BIGINT, BIGINT, BIGINT, BIGINT, UUID, TEXT) IS
    'Binds a ticket to a Discord channel (one live per ticket, one live per channel); taints the ticket.';

-- FALSE when the ticket has no live binding.
CREATE OR REPLACE FUNCTION support.fn_support_unbind_transport(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_reason            TEXT,
    p_actor_identity_id UUID DEFAULT NULL,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS BOOLEAN
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t        support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k        support_tickets;
    v_binding  UUID;
BEGIN
    IF p_actor_identity_id IS NOT NULL THEN
        PERFORM support_require_identity(v_t, p_actor_identity_id);
    END IF;
    v_k := support_ticket_for_update(v_t.id, p_number);
    UPDATE support_transport_bindings b
    SET unbound_at = NOW(), unbound_reason = left(NULLIF(btrim(p_reason), ''), 200)
    WHERE b.ticket_id = v_k.id AND b.unbound_at IS NULL
    RETURNING b.id INTO v_binding;
    IF NOT FOUND THEN
        RETURN FALSE;
    END IF;
    PERFORM support_add_event(v_t.id, v_k.id, 'transport_unbound', p_actor_identity_id, p_via_caller,
                              v_binding::text, NULL, NULLIF(btrim(p_reason), ''));
    RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_unbind_transport(UUID, BIGINT, TEXT, UUID, TEXT) IS 'Ends a ticket''s live channel binding.';

-- Sets the tenant's one delivery owner for a transport. Set once: the same application again is a no-op, another is
-- refused (SU409 delivery_owner_fixed) — there is no transfer here, so the integrated tenant's owner can't move.
CREATE OR REPLACE FUNCTION support.fn_support_set_delivery_owner(p_tenant_id UUID, p_transport TEXT, p_application_id BIGINT)
RETURNS BOOLEAN
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t        support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_current  BIGINT;
BEGIN
    IF p_transport IS NULL OR p_transport NOT IN ('discord') THEN
        PERFORM support_refuse(422, 'transport_invalid');
    END IF;
    IF p_application_id IS NULL OR p_application_id <= 0 THEN
        PERFORM support_refuse(422, 'application_invalid');
    END IF;
    PERFORM 1 FROM support_tenants t WHERE t.id = v_t.id FOR UPDATE;
    SELECT o.application_id INTO v_current FROM support_delivery_owners o
    WHERE o.tenant_id = v_t.id AND o.transport = p_transport;
    IF FOUND THEN
        IF v_current = p_application_id THEN
            RETURN FALSE;
        END IF;
        PERFORM support_refuse(409, 'delivery_owner_fixed');
    END IF;
    INSERT INTO support_delivery_owners (tenant_id, transport, application_id) VALUES (v_t.id, p_transport, p_application_id);
    RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_set_delivery_owner(UUID, TEXT, BIGINT) IS
    'Sets a tenant''s delivery owner once (same id: no-op; another: SU409 delivery_owner_fixed).';

-- ----------------------------------------------------------------------------
-- The outbox (support_deliveries, delivery semantics)
-- ----------------------------------------------------------------------------

-- Enqueues one delivery, idempotent by (tenant, p_idempotency_key). The payload is already projected for its audience.
-- An internal message is never relayed to Discord nor sent to the requester: SU422 message_internal.
-- channel_message names its message (so that check always runs); user_event / notification name their recipient, the
-- identity erasure scrubs them by (p_recipient_identity_id), and nothing else carries one.
-- The 7-argument version, before p_recipient_identity_id: a new parameter is a new signature.
DROP FUNCTION IF EXISTS support.fn_support_enqueue_delivery(UUID, BIGINT, TEXT, TEXT, JSONB, TEXT, UUID);

CREATE OR REPLACE FUNCTION support.fn_support_enqueue_delivery(
    p_tenant_id             UUID,
    p_number                BIGINT,
    p_owner_kind            TEXT,
    p_kind                  TEXT,
    p_payload               JSONB,
    p_idempotency_key       TEXT,
    p_message_id            UUID DEFAULT NULL,
    p_recipient_identity_id UUID DEFAULT NULL
)
RETURNS TABLE (delivery_id UUID, created BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t           support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_ticket_id   UUID;
    v_visibility  TEXT;
    v_app         BIGINT;
    v_id          UUID;
    v_recipient   support_identities;
BEGIN
    IF p_owner_kind IS NULL OR p_owner_kind NOT IN ('discord_app', 'eod_adapter') THEN
        PERFORM support_refuse(422, 'delivery_invalid');
    END IF;
    IF p_kind = 'channel_message' AND p_message_id IS NULL THEN
        PERFORM support_refuse(422, 'delivery_invalid', 'A channel message names the message it relays.');
    END IF;
    IF (p_kind IN ('user_event', 'notification')) <> (p_recipient_identity_id IS NOT NULL) THEN
        PERFORM support_refuse(422, 'delivery_invalid', 'A user event or notification names its recipient, and only those do.');
    END IF;
    -- The recipient is not who acts, so not support_require_identity: its FOR SHARE, taken here after a caller's ticket
    -- lock (a reply and its notification in one transaction), would wait on a merge that holds the identity and waits on
    -- that ticket. A plain read, then the insert's foreign-key KEY SHARE, which a merge's NO KEY UPDATE lets through. A
    -- merged recipient is addressed as whom they became.
    IF p_recipient_identity_id IS NOT NULL THEN
        SELECT * INTO v_recipient FROM support_identities i WHERE i.id = p_recipient_identity_id;
        IF FOUND AND v_recipient.merged_into IS NOT NULL THEN
            SELECT * INTO v_recipient FROM support_identities i WHERE i.id = v_recipient.merged_into;
        END IF;
        IF v_recipient.id IS NULL OR v_recipient.erased_at IS NOT NULL THEN
            PERFORM support_refuse(404, 'identity_not_found');
        END IF;
        IF v_t.identity_issuer IS NULL OR v_recipient.issuer <> v_t.identity_issuer THEN
            PERFORM support_refuse(404, 'tenant_mismatch');
        END IF;
    END IF;
    SELECT k.id INTO v_ticket_id FROM support_tickets k WHERE k.tenant_id = v_t.id AND k.number = p_number;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'ticket_not_found');
    END IF;
    IF p_message_id IS NOT NULL THEN
        SELECT m.visibility INTO v_visibility FROM support_messages m
        WHERE m.tenant_id = v_t.id AND m.ticket_id = v_ticket_id AND m.id = p_message_id;
        IF NOT FOUND THEN
            PERFORM support_refuse(404, 'message_not_found');
        END IF;
        IF v_visibility = 'internal' AND (p_owner_kind = 'discord_app' OR p_kind IN ('user_event', 'notification')) THEN
            PERFORM support_refuse(422, 'message_internal');
        END IF;
    END IF;
    IF p_owner_kind = 'discord_app' THEN
        SELECT o.application_id INTO v_app FROM support_delivery_owners o
        WHERE o.tenant_id = v_t.id AND o.transport = 'discord';
        IF NOT FOUND THEN
            PERFORM support_refuse(409, 'delivery_owner_not_set');
        END IF;
    END IF;

    BEGIN
        INSERT INTO support_deliveries (tenant_id, ticket_id, message_id, owner_kind, owner_application_id, kind, payload,
                                        idempotency_key, recipient_identity_id)
        VALUES (v_t.id, v_ticket_id, p_message_id, p_owner_kind, v_app, p_kind, p_payload, p_idempotency_key,
                v_recipient.id)
        ON CONFLICT ON CONSTRAINT support_deliveries_idempotency_unique DO NOTHING
        RETURNING id INTO v_id;
    EXCEPTION WHEN check_violation OR not_null_violation THEN
        PERFORM support_refuse(422, 'delivery_invalid');
    END;

    IF v_id IS NULL THEN
        SELECT d.id INTO v_id FROM support_deliveries d WHERE d.tenant_id = v_t.id AND d.idempotency_key = p_idempotency_key;
        RETURN QUERY SELECT v_id, FALSE;
        RETURN;
    END IF;
    RETURN QUERY SELECT v_id, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_enqueue_delivery(UUID, BIGINT, TEXT, TEXT, JSONB, TEXT, UUID, UUID) IS
    'Enqueues an outbox delivery (idempotent by key); refuses an internal message to Discord or the requester (SU422 message_internal).';

-- The relay's two waits (today's sync, the previous relay,).
-- support_relay_spacing(n): after a channel message's n-th counted attempt failed (Discord refused the message), the next
-- try waits 1, 5, 10, then 15 minutes; NULL from the fifth on, which is the cap.
CREATE OR REPLACE FUNCTION support.support_relay_spacing(p_attempts INTEGER)
RETURNS INTERVAL
LANGUAGE sql
IMMUTABLE
SET search_path = support, pg_temp
AS $$
    SELECT CASE WHEN p_attempts >= 5 THEN NULL
                WHEN p_attempts <= 1 THEN INTERVAL '1 minute'
                WHEN p_attempts = 2 THEN INTERVAL '5 minutes'
                WHEN p_attempts = 3 THEN INTERVAL '10 minutes'
                ELSE INTERVAL '15 minutes' END;
$$;

-- support_relay_wait(n): after the n-th deferral in a row (no answer, or a failure before the send), 30 s doubling, at
-- most 5 minutes: a waiting row neither re-asks every poll nor waits long once Discord is back.
CREATE OR REPLACE FUNCTION support.support_relay_wait(p_deferrals INTEGER)
RETURNS INTERVAL
LANGUAGE sql
IMMUTABLE
SET search_path = support, pg_temp
AS $$
    SELECT make_interval(secs => LEAST(30 * power(2, LEAST(GREATEST(COALESCE(p_deferrals, 1) - 1, 0), 10)), 300));
$$;

-- A counted outcome of a claimed delivery: Discord (or the adapter) answered and refused it, or a relay's failure before
-- the send outlasted its 30-minute wait. Retryable goes back to pending after its wait, until its last attempt: a channel
-- message 1, 5, 10, 15 minutes and five attempts (today's sync); everything else 30 s doubling to an hour and ten
-- attempts. Otherwise failed. Ends a run of waits (deferrals = 0, send_wait off), so it never holds the ticket's later
-- relays back (today's sync: a message waiting out its spacing doesn't). p_clear_clock: an answer about the message
-- (Discord refused it) restarts the pre-send clock, as today's sync forgets the first failure then; a pre-send failure that
-- counted past its 30 minutes keeps it, so the next one counts too. The caller holds the row's lock. Returns the new state.
CREATE OR REPLACE FUNCTION support.support_delivery_counted(
    p_d support.support_deliveries, p_reason TEXT, p_retryable BOOLEAN, p_clear_clock BOOLEAN)
RETURNS TEXT
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_wait   INTERVAL;
    v_state  TEXT;
BEGIN
    v_wait := CASE WHEN NOT COALESCE(p_retryable, FALSE) THEN NULL
                   WHEN p_d.kind = 'channel_message' THEN support_relay_spacing(p_d.attempts)
                   WHEN p_d.attempts < 10 THEN make_interval(secs => LEAST(30 * power(2, GREATEST(p_d.attempts - 1, 0)), 3600))
              END;
    v_state := CASE WHEN v_wait IS NULL THEN 'failed' ELSE 'pending' END;
    UPDATE support_deliveries d
    SET state = v_state,
        claimed_until = NULL,
        available_at = CASE WHEN v_state = 'pending' THEN NOW() + v_wait ELSE d.available_at END,
        deferrals = 0,
        send_wait = FALSE,
        send_waiting_since = CASE WHEN p_clear_clock THEN NULL ELSE d.send_waiting_since END,
        -- The bot's reason may name the channel: a close carrying an erasure's ids records a fixed reason instead.
        last_error = CASE WHEN d.kind = 'channel_close' AND jsonb_typeof(d.payload -> 'channelId') = 'number' THEN 'close_failed'
                          ELSE left(p_reason, 500) END,
        -- A close that finally failed keeps no channel ids an erasure handed it (fn_support_run_erasure).
        payload = CASE WHEN v_state = 'failed' AND d.kind = 'channel_close' THEN d.payload - 'channelId' - 'guildId' ELSE d.payload END,
        updated_at = NOW()
    WHERE d.id = p_d.id;
    RETURN v_state;
END;
$$;

-- Claims up to p_limit deliveries for an owner, as a lease of p_lease_seconds (FOR UPDATE SKIP LOCKED). A discord_app
-- claim returns only rows whose application is both p_application_id and the tenant's delivery owner: any other
-- application gets nothing. claimed_until is the lease as this database holds it: the relay is told exactly that,
-- never a time computed beside it, so a re-claim never hands out a delivery still being sent.
-- A claim counts an attempt; a deferral (fn_support_defer_delivery) gives it back. An expired lease is claimable again.
-- A channel message's expired lease is no answer from the relay (it stopped, or its report was lost): the lease was its
-- wait, and it goes out again at no attempt as a wait in a row, never failing on it ("Don't drop, resync", Relay:
-- the send's nonce makes a repeat safe). A channel message waits while an earlier one of its ticket is out with the relay
-- or waiting on a send that got no answer (send_wait), so a channel's messages arrive in order, as today's sync holds a
-- channel waiting on Discord. A failure before the send or a refused message holds nothing back, as today.
-- The 5-column result, before claimed_until: a changed result can't be replaced, so that version is dropped first, and
-- only while the catalog still has it (a replay over this version keeps it and its grant).
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
               WHERE n.nspname = 'support' AND p.proname = 'fn_support_claim_deliveries'
                 AND NOT ('claimed_until' = ANY (COALESCE(p.proargnames, '{}'::text[])))) THEN
        DROP FUNCTION support.fn_support_claim_deliveries(UUID, TEXT, BIGINT, INTEGER, INTEGER);
    END IF;
END $$;

CREATE OR REPLACE FUNCTION support.fn_support_claim_deliveries(
    p_tenant_id         UUID,
    p_owner_kind        TEXT,
    p_application_id    BIGINT,
    p_limit             INTEGER,
    p_lease_seconds     INTEGER DEFAULT 60
)
RETURNS TABLE (delivery_id UUID, ticket_id UUID, number BIGINT, message_id UUID, kind TEXT, payload JSONB, attempts INTEGER,
               claimed_until TIMESTAMPTZ)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_owner  BIGINT;
BEGIN
    -- The outbox keeps draining while a tenant is suspended (its reads and jobs run on). Not while it is still
    -- provisioning: rows a migration copied in are the old relay's until cutover, and draining them would send twice.
    IF v_t.state = 'provisioning' THEN
        PERFORM support_refuse(409, 'tenant_not_active');
    END IF;
    IF p_owner_kind IS NULL OR p_owner_kind NOT IN ('discord_app', 'eod_adapter') THEN
        PERFORM support_refuse(422, 'delivery_invalid');
    END IF;
    IF p_owner_kind = 'discord_app' THEN
        SELECT o.application_id INTO v_owner FROM support_delivery_owners o
        WHERE o.tenant_id = v_t.id AND o.transport = 'discord';
        IF v_owner IS NULL OR p_application_id IS NULL OR v_owner <> p_application_id THEN
            RETURN;
        END IF;
    END IF;

    -- "Earlier" is seq, the order the rows were written: created_at is the writing transaction's time, so relays written
    -- in one transaction tie on it. The claim answers its rows in that order too, so a batch holding several of a
    -- ticket's relays hands them to the bot first to last (UPDATE ... RETURNING alone promises no order).
    RETURN QUERY
    WITH claimable AS (
        SELECT d.id FROM support_deliveries d
        WHERE d.tenant_id = v_t.id
          AND d.owner_kind = p_owner_kind
          AND (p_owner_kind <> 'discord_app' OR d.owner_application_id = v_owner)
          AND ((d.state = 'pending' AND d.available_at <= NOW())
               OR (d.state = 'claimed' AND d.claimed_until < NOW()))
          AND (d.kind <> 'channel_message' OR NOT EXISTS (
                SELECT 1 FROM support_deliveries e
                WHERE e.ticket_id = d.ticket_id AND e.kind = 'channel_message'
                  AND e.seq < d.seq
                  AND (e.state = 'claimed' OR (e.state = 'pending' AND e.send_wait))))
        ORDER BY d.available_at, d.seq
        LIMIT LEAST(GREATEST(COALESCE(p_limit, 1), 1), 100)
        FOR UPDATE SKIP LOCKED
    ),
    claimed AS (
        UPDATE support_deliveries d
        SET state = 'claimed',
            claimed_until = NOW() + make_interval(secs => LEAST(GREATEST(COALESCE(p_lease_seconds, 60), 5), 900)),
            -- A channel message re-claimed after its lease ran out: the lost claim's attempt carries over (none is added),
            -- and it counts as a wait; the pre-send clock starts again (today's sync forgets it on a restart).
            attempts = CASE WHEN d.kind = 'channel_message' AND d.state = 'claimed' THEN d.attempts ELSE d.attempts + 1 END,
            deferrals = CASE WHEN d.kind = 'channel_message' AND d.state = 'claimed' THEN d.deferrals + 1 ELSE d.deferrals END,
            send_waiting_since = CASE WHEN d.kind = 'channel_message' AND d.state = 'claimed'
                                      THEN NULL ELSE d.send_waiting_since END,
            updated_at = NOW()
        FROM claimable
        WHERE d.id = claimable.id
        RETURNING d.id AS c_id, d.ticket_id AS c_ticket_id, d.message_id AS c_message_id, d.kind AS c_kind,
                  d.payload AS c_payload, d.attempts AS c_attempts, d.claimed_until AS c_claimed_until, d.seq AS c_seq
    )
    SELECT c.c_id, c.c_ticket_id, (SELECT k.number FROM support_tickets k WHERE k.id = c.c_ticket_id),
           c.c_message_id, c.c_kind, c.c_payload, c.c_attempts, c.c_claimed_until
    FROM claimed c
    ORDER BY c.c_seq;
END;
$$;

COMMENT ON FUNCTION support.fn_support_claim_deliveries(UUID, TEXT, BIGINT, INTEGER, INTEGER) IS
    'Leases claimable deliveries to their owner (Discord: only the tenant''s delivery owner application); claimed_until is the lease the row holds. A channel message''s expired lease waits and goes again at no attempt, and a ticket''s channel messages go in the order they were written (seq), the rows answered in that order.';

-- The owner reports the delivery done. TRUE when this call delivered it, FALSE when it already was (a repeat);
-- SU404 delivery_not_found for another owner's row or one that isn't claimed.
CREATE OR REPLACE FUNCTION support.fn_support_complete_delivery(
    p_tenant_id         UUID,
    p_delivery_id       UUID,
    p_owner_kind        TEXT,
    p_application_id    BIGINT,
    p_delivered_ref     TEXT
)
RETURNS BOOLEAN
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_state  TEXT;
BEGIN
    SELECT d.state INTO v_state FROM support_deliveries d
    WHERE d.id = p_delivery_id AND d.tenant_id = v_t.id AND d.owner_kind = p_owner_kind
      AND d.owner_application_id IS NOT DISTINCT FROM CASE WHEN p_owner_kind = 'discord_app' THEN p_application_id END
    FOR UPDATE;
    IF NOT FOUND OR v_state IN ('pending', 'failed') THEN
        PERFORM support_refuse(404, 'delivery_not_found');
    END IF;
    IF v_state = 'delivered' THEN
        RETURN FALSE;
    END IF;
    -- A close's ref is of no use (the bot reports the channel's own id), so every close records the fixed 'closed' and no
    -- channel id stays; one an erasure handed its channel to (fn_support_run_erasure) drops those ids too. A relay an
    -- erasure redacted while the bot held it records no ref: its Discord message id is the erased person's.
    UPDATE support_deliveries d
    SET state = 'delivered',
        delivered_ref = CASE WHEN d.kind = 'channel_close' THEN 'closed'
                             WHEN d.payload = '{"redacted": true}'::jsonb THEN NULL
                             ELSE left(p_delivered_ref, 200) END,
        claimed_until = NULL, last_error = NULL,
        payload = CASE WHEN d.kind = 'channel_close' THEN d.payload - 'channelId' - 'guildId' ELSE d.payload END,
        updated_at = NOW()
    WHERE d.id = p_delivery_id;
    RETURN TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_complete_delivery(UUID, UUID, TEXT, BIGINT, TEXT) IS
    'Marks a claimed delivery delivered (repeat: FALSE). Every channel close records delivered_ref ''closed'' (one carrying an erasure''s channel ids drops them from its payload), so no copy of the channel id stays; a relay an erasure redacted in flight records none.';

-- The owner reports an answer that failed the delivery. Retryable: one counted attempt, back to pending after its wait
-- (support_delivery_counted: a channel message 1, 5, 10, 15 minutes and five attempts; everything else 30 s doubling to
-- an hour and ten). Otherwise failed. Returns the resulting state.
-- 'channel_gone' from the Discord relay is the channel verdict (today's sync: Discord said the channel doesn't
-- exist, heard twice a poll apart, which the relay counts): the ticket's live binding ends 'channel_deleted' (only one
-- bound before this delivery was claimed, so a channel bound since is never ended for an old one) and, only when that
-- ended a binding, every relay the ticket still had waiting fails 'channel_deleted' (a relay queued for a channel bound
-- since is never touched); this one fails 'channel_gone'. The ticket stays open and its messages stay on the web; only
-- discord/channels/{id}/destroyed closes it. The ticket is locked before its deliveries. The erasure does not always
-- lock in that order (it updates some deliveries before an assignee's tickets), so the two can deadlock; PostgreSQL then
-- aborts one (40P01) and nothing is written by it. The service answers that report 500 (logged at Error); the row stays
-- claimed, and its lease running out hands it back at no attempt. The relay treats a 500 as no answer.
CREATE OR REPLACE FUNCTION support.fn_support_fail_delivery(
    p_tenant_id         UUID,
    p_delivery_id       UUID,
    p_owner_kind        TEXT,
    p_application_id    BIGINT,
    p_reason            TEXT,
    p_retryable         BOOLEAN
)
RETURNS TEXT
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t        support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_d        support_deliveries;
    v_ticket   UUID;
    v_gone     BOOLEAN := p_owner_kind = 'discord_app' AND p_reason = 'channel_gone';
    v_binding  UUID;
BEGIN
    IF v_gone THEN
        SELECT d.ticket_id INTO v_ticket FROM support_deliveries d
        WHERE d.id = p_delivery_id AND d.tenant_id = v_t.id AND d.owner_kind = 'discord_app'
          AND d.owner_application_id IS NOT DISTINCT FROM p_application_id;
        IF FOUND THEN
            PERFORM 1 FROM support_tickets k WHERE k.id = v_ticket FOR UPDATE;
        END IF;
    END IF;
    SELECT * INTO v_d FROM support_deliveries d
    WHERE d.id = p_delivery_id AND d.tenant_id = v_t.id AND d.owner_kind = p_owner_kind
      AND d.owner_application_id IS NOT DISTINCT FROM CASE WHEN p_owner_kind = 'discord_app' THEN p_application_id END
    FOR UPDATE;
    IF NOT FOUND OR v_d.state <> 'claimed' THEN
        PERFORM support_refuse(404, 'delivery_not_found');
    END IF;
    IF NOT v_gone THEN
        RETURN support_delivery_counted(v_d, p_reason, p_retryable, TRUE);
    END IF;

    UPDATE support_transport_bindings b
    SET unbound_at = NOW(), unbound_reason = 'channel_deleted'
    WHERE b.ticket_id = v_d.ticket_id AND b.unbound_at IS NULL AND b.bound_at <= v_d.updated_at
    RETURNING b.id INTO v_binding;
    IF FOUND THEN
        PERFORM support_add_event(v_t.id, v_d.ticket_id, 'transport_unbound', NULL, NULL, v_binding::text, NULL, 'channel_deleted');
        UPDATE support_deliveries o
        SET state = 'failed', claimed_until = NULL, last_error = 'channel_deleted', deferrals = 0, send_wait = FALSE,
            payload = CASE WHEN o.kind = 'channel_close' THEN o.payload - 'channelId' - 'guildId' ELSE o.payload END,
            updated_at = NOW()
        WHERE o.tenant_id = v_t.id AND o.ticket_id = v_d.ticket_id AND o.owner_kind = 'discord_app' AND o.state = 'pending'
          AND o.id <> v_d.id;
    END IF;
    RETURN support_delivery_counted(v_d, 'channel_gone', FALSE, TRUE);
END;
$$;

COMMENT ON FUNCTION support.fn_support_fail_delivery(UUID, UUID, TEXT, BIGINT, TEXT, BOOLEAN) IS
    'Records a delivery failure: retryable -> pending after its wait (a channel message: 1/5/10/15 min, max 5 attempts; else 30 s doubling, max 10), else failed. channel_gone ends the ticket''s binding (one bound before the claim) and, if it did, its waiting relays (channel_deleted); the ticket stays open. A channel close carrying an erasure''s channel ids records last_error ''close_failed'' whatever the bot said, and a final failure drops the ids.';

-- The Discord relay reports no answer about a claimed delivery, or a failure before its send (today's sync,
-- "Don't drop, resync". The claim's attempt is given back and the delivery
-- goes back to pending after support_relay_wait. p_wait is the service's reading of the relay's code:
--   'send' the send or the channel got no answer (5xx, timeout, edge page, a rate limit, the bot refused the
--                   channel): waits with no cap, restarts the pre-send clock, and holds the ticket's later relays (send_wait)
--                   until it goes, as today's sync holds a channel waiting on Discord;
--   'pre_send_wait' a step before the send got no answer (the bot's client not ready, a lookup unanswered, Support or its
--                   file store not answering a file read): waits with no cap and never counts; it starts the clock when
--                   none runs (today's sync starts its window at the first failure of any kind), so a later 'pre_send'
--                   failure past 30 minutes counts at once;
--   'pre_send' any other failure before the send (a cache miss, a file read): starts the clock at its first, waits 30
--                   minutes from it, then counts as a retryable failure each time (support_delivery_counted, clock kept).
-- Neither pre-send kind holds a later relay back (today's sync doesn't). Returns the resulting state.
-- SU404 delivery_not_found for another owner's row or one that isn't claimed; SU422 delivery_invalid for a reason that
-- isn't a code ([a-z_], 1-64), so no text ever lands in last_error, or an unknown p_wait.
CREATE OR REPLACE FUNCTION support.fn_support_defer_delivery(
    p_tenant_id         UUID,
    p_delivery_id       UUID,
    p_application_id    BIGINT,
    p_reason            TEXT,
    p_wait              TEXT
)
RETURNS TEXT
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_d      support_deliveries;
    v_since  TIMESTAMPTZ;
BEGIN
    IF p_reason IS NULL OR p_reason !~ '^[a-z_]{1,64}$' THEN
        PERFORM support_refuse(422, 'delivery_invalid', 'A deferral''s reason is a code: a-z and _, 1 to 64 characters.');
    END IF;
    IF p_wait IS NULL OR p_wait NOT IN ('send', 'pre_send_wait', 'pre_send') THEN
        PERFORM support_refuse(422, 'delivery_invalid', 'A deferral is a send wait, a pre-send wait or a pre-send failure.');
    END IF;
    SELECT * INTO v_d FROM support_deliveries d
    WHERE d.id = p_delivery_id AND d.tenant_id = v_t.id AND d.owner_kind = 'discord_app'
      AND d.owner_application_id IS NOT DISTINCT FROM p_application_id
    FOR UPDATE;
    IF NOT FOUND OR v_d.state <> 'claimed' THEN
        PERFORM support_refuse(404, 'delivery_not_found');
    END IF;
    v_since := CASE WHEN p_wait = 'send' THEN NULL ELSE COALESCE(v_d.send_waiting_since, NOW()) END;
    IF p_wait = 'pre_send' AND NOW() - v_since >= INTERVAL '30 minutes' THEN
        RETURN support_delivery_counted(v_d, p_reason, TRUE, FALSE);
    END IF;
    UPDATE support_deliveries d
    SET state = 'pending',
        claimed_until = NULL,
        attempts = GREATEST(d.attempts - 1, 0),
        deferrals = d.deferrals + 1,
        send_wait = p_wait = 'send',
        send_waiting_since = v_since,
        available_at = NOW() + support_relay_wait(d.deferrals + 1),
        last_error = p_reason,
        updated_at = NOW()
    WHERE d.id = p_delivery_id;
    RETURN 'pending';
END;
$$;

COMMENT ON FUNCTION support.fn_support_defer_delivery(UUID, UUID, BIGINT, TEXT, TEXT) IS
    'The Discord relay defers a claimed delivery at no attempt (30 s doubling to 5 min). A send wait or pre-send wait waits with no cap (a send wait holds the ticket''s later relays and restarts the clock); a pre-send failure waits 30 min from send_waiting_since, then counts as a retryable failure.';

-- ----------------------------------------------------------------------------
-- Discord settings (today's fn_upsert_ticket_discord_settings, tenant-scoped)
-- ----------------------------------------------------------------------------

-- NULL keeps a stored value (today's COALESCE); 0 clears an id and '' clears the welcome message.
CREATE OR REPLACE FUNCTION support.fn_support_upsert_discord_settings(
    p_tenant_id                     UUID,
    p_application_id                BIGINT,
    p_guild_id                      BIGINT,
    p_ticket_channel_category_id    BIGINT  DEFAULT NULL,
    p_log_channel_id                BIGINT  DEFAULT NULL,
    p_admin_role_id                 BIGINT  DEFAULT NULL,
    p_support_role_id               BIGINT  DEFAULT NULL,
    p_max_open_per_requester        INTEGER DEFAULT NULL,
    p_welcome_message               TEXT    DEFAULT NULL
)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t support_tenants := support_tenant_row(p_tenant_id, 'write');
BEGIN
    BEGIN
        INSERT INTO support_discord_settings (tenant_id, application_id, guild_id, ticket_channel_category_id,
                                              log_channel_id, admin_role_id, support_role_id, max_open_per_requester,
                                              welcome_message)
        VALUES (v_t.id, p_application_id, p_guild_id, NULLIF(p_ticket_channel_category_id, 0), NULLIF(p_log_channel_id, 0),
                NULLIF(p_admin_role_id, 0), NULLIF(p_support_role_id, 0), COALESCE(p_max_open_per_requester, 3),
                NULLIF(p_welcome_message, ''))
        ON CONFLICT (tenant_id, application_id, guild_id) DO UPDATE SET
            ticket_channel_category_id = CASE WHEN p_ticket_channel_category_id IS NULL
                THEN support_discord_settings.ticket_channel_category_id ELSE NULLIF(p_ticket_channel_category_id, 0) END,
            log_channel_id = CASE WHEN p_log_channel_id IS NULL
                THEN support_discord_settings.log_channel_id ELSE NULLIF(p_log_channel_id, 0) END,
            admin_role_id = CASE WHEN p_admin_role_id IS NULL
                THEN support_discord_settings.admin_role_id ELSE NULLIF(p_admin_role_id, 0) END,
            support_role_id = CASE WHEN p_support_role_id IS NULL
                THEN support_discord_settings.support_role_id ELSE NULLIF(p_support_role_id, 0) END,
            max_open_per_requester = COALESCE(p_max_open_per_requester, support_discord_settings.max_open_per_requester),
            welcome_message = CASE WHEN p_welcome_message IS NULL
                THEN support_discord_settings.welcome_message ELSE NULLIF(p_welcome_message, '') END,
            updated_at = NOW();
    EXCEPTION WHEN check_violation OR not_null_violation THEN
        PERFORM support_refuse(422, 'settings_invalid');
    END;
END;
$$;

COMMENT ON FUNCTION support.fn_support_upsert_discord_settings(UUID, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, BIGINT, INTEGER, TEXT) IS
    'Upserts a server''s Discord ticket settings (NULL keeps; 0 clears an id; '''' clears the welcome).';

-- ----------------------------------------------------------------------------
-- Erasure
-- ----------------------------------------------------------------------------

-- Opens (or returns the open) erasure job for a person, by their subject under the tenant's issuer. Runs in any tenant
-- state. A subject never seen gets an identity here so the job has one; erasing it changes nothing else. A subject merged
-- into another is SU409 identity_already_merged: erase the person it became, which takes it along.
CREATE OR REPLACE FUNCTION support.fn_support_request_erasure(
    p_tenant_id             UUID,
    p_subject               TEXT,
    p_requested_by_caller   TEXT DEFAULT NULL
)
RETURNS TABLE (job_id UUID, created BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t       support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_iid     UUID;
    v_merged  UUID;
    v_jid     UUID;
BEGIN
    IF v_t.identity_issuer IS NULL THEN
        PERFORM support_refuse(409, 'tenant_issuer_unset');
    END IF;
    IF p_subject IS NULL OR btrim(p_subject) = '' OR p_subject LIKE 'erased:%' THEN
        PERFORM support_refuse(422, 'subject_invalid');
    END IF;

    -- The upsert's row lock waits out a merge of this person in flight, and the merge's own identity lock waits out
    -- this, so the merge then sees the job (SU409 identity_erasure_pending).
    INSERT INTO support_identities (issuer, subject) VALUES (v_t.identity_issuer, p_subject)
    ON CONFLICT (issuer, subject) DO UPDATE SET subject = EXCLUDED.subject
    RETURNING id, merged_into INTO v_iid, v_merged;

    -- A merged subject is an account the issuer folded into another and deleted (the platform's orphan merge): its tickets and
    -- history are the target's now, and an erasure of the target reaches them. Erasing it alone would redact the target's
    -- view of its own tickets while leaving them in place, so it is a protocol error, not a smaller erasure.
    IF v_merged IS NOT NULL THEN
        PERFORM support_refuse(409, 'identity_already_merged');
    END IF;

    SELECT j.id INTO v_jid FROM support_jobs j
    WHERE j.tenant_id = v_t.id AND j.kind = 'identity_erasure' AND j.subject_identity_id = v_iid AND j.state = 'pending';
    IF FOUND THEN
        RETURN QUERY SELECT v_jid, FALSE;
        RETURN;
    END IF;

    BEGIN
        INSERT INTO support_jobs (tenant_id, kind, subject_identity_id, requested_by_caller)
        VALUES (v_t.id, 'identity_erasure', v_iid, p_requested_by_caller)
        RETURNING id INTO v_jid;
    EXCEPTION WHEN unique_violation THEN
        SELECT j.id INTO v_jid FROM support_jobs j
        WHERE j.tenant_id = v_t.id AND j.kind = 'identity_erasure' AND j.subject_identity_id = v_iid AND j.state = 'pending';
        RETURN QUERY SELECT v_jid, FALSE;
        RETURN;
    END;
    RETURN QUERY SELECT v_jid, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_request_erasure(UUID, TEXT, TEXT) IS
    'Opens or returns the pending erasure job for a subject under the tenant''s issuer.';

-- Runs an erasure job's database part, re-runnably. Tickets under a legal hold that involve the person are
-- skipped whole and listed as held targets; on the rest:
--   tickets they opened: subject [Redacted Ticket #n] when Discord-tainted (bindings unbound, their ids cleared), else
--     [Deleted User Ticket #n]; redacted_at set (no reopen);
--   every message they authored, any role: [message deleted - account removed], Discord id cleared;
--   they stop being assignee or closer; their event notes become the erasure text;
--   every attachment they uploaded and every staged upload of theirs: row deleted, object key listed as a pending
--     object target for the service to delete (fn_support_complete_erasure_target);
--   every outbox row of one of their messages or addressed to them (recipient_identity_id), in any state, loses its
--     payload ({"redacted": true}); a pending one fails with 'erased' (never posted after the fact).
--   every Discord relay still pending on a ticket this run redacts, whoever's message it relays (another person's reply),
--     fails the same way: its channel is let go of and its subject is gone. A channel close it owes is the exception: it
--     takes the channel's ids into its payload before the binding loses them, so the bot still deletes the channel. A
--     delivered row of another person's message keeps its payload: their words are kept on the ticket too ("other
--     people's messages are kept"), and a delivered payload is that message's copy, not the person's.
-- With no held ticket left the identity itself is erased (erased:<id>, no name). The job completes when no target is
-- pending (objects deleted, no hold).
-- "They" is the person and every identity merged into them (fn_support_merge_identities): an orphan account merged into
-- someone who later deletes theirs goes with them. The set is read under the merge lock, so no merge into the person
-- lands between that read and the writes.
CREATE OR REPLACE FUNCTION support.fn_support_run_erasure(p_tenant_id UUID, p_job_id UUID)
RETURNS TABLE (job_state TEXT, pending_object_keys TEXT[], held_ticket_numbers BIGINT[])
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t           support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_job         support_jobs;
    v_iid         UUID;
    v_iids        UUID[];
    v_held_ids    UUID[];
    v_held        JSONB;
    v_redacted    RECORD;
    v_redacted_ids UUID[] := '{}';
    v_msg_ids     UUID[];
    v_new_keys    TEXT[];
    v_targets     JSONB;
    v_pending     TEXT[];
    v_numbers     BIGINT[];
    v_state       TEXT;
BEGIN
    SELECT * INTO v_job FROM support_jobs j WHERE j.id = p_job_id AND j.tenant_id = v_t.id FOR UPDATE;
    IF NOT FOUND OR v_job.kind <> 'identity_erasure' THEN
        PERFORM support_refuse(404, 'job_not_found');
    END IF;
    v_iid := v_job.subject_identity_id;

    IF v_job.state <> 'pending' THEN
        SELECT COALESCE(array_agg(e ->> 'key') FILTER (WHERE e ->> 'kind' = 'object' AND e ->> 'state' = 'pending'), '{}'),
               COALESCE(array_agg((e ->> 'number')::bigint) FILTER (WHERE e ->> 'kind' = 'held'), '{}')
        INTO v_pending, v_numbers
        FROM jsonb_array_elements(v_job.targets) e;
        RETURN QUERY SELECT v_job.state, v_pending, v_numbers;
        RETURN;
    END IF;

    -- The person and the identities merged into them, under the merge lock (fn_support_merge_identities takes it first).
    PERFORM pg_advisory_xact_lock(hashtext('support_identity_merge'), hashtext(i.issuer))
    FROM support_identities i WHERE i.id = v_iid;
    v_iids := ARRAY[v_iid] || COALESCE((SELECT array_agg(i.id ORDER BY i.id) FROM support_identities i
                                        WHERE i.merged_into = v_iid), '{}');
    -- Their rows, before any ticket: a write acting as one of them (support_require_identity's FOR SHARE, taken before
    -- its ticket lock) either commits before this and is redacted with the rest, or starts after and finds the person
    -- erased. Identity before tickets, the order every write takes them in. NO KEY UPDATE, like the merge: a reply that
    -- holds a ticket and then queues a notification to them (the insert's foreign-key KEY SHARE) is let through, then
    -- caught by the outbox step below, which runs after the tickets. The subject change at the end upgrades the lock.
    PERFORM 1 FROM support_identities i WHERE i.id = ANY (v_iids) ORDER BY i.id FOR NO KEY UPDATE;

    -- Held: any ticket of the tenant under a live hold that the person appears on.
    SELECT COALESCE(array_agg(k.id), '{}'),
           COALESCE(jsonb_agg(jsonb_build_object('kind', 'held', 'number', k.number, 'until', k.legal_hold_until,
                                                 'reason', k.legal_hold_reason, 'state', 'pending') ORDER BY k.number), '[]'::jsonb)
    INTO v_held_ids, v_held
    FROM support_tickets k
    WHERE k.tenant_id = v_t.id
      AND k.legal_hold_until > NOW()
      AND (k.requester_identity_id = ANY (v_iids) OR k.assignee_identity_id = ANY (v_iids) OR k.closed_by_identity_id = ANY (v_iids)
           OR EXISTS (SELECT 1 FROM support_messages m WHERE m.ticket_id = k.id AND m.author_identity_id = ANY (v_iids))
           OR EXISTS (SELECT 1 FROM support_attachments a WHERE a.ticket_id = k.id AND a.uploader_identity_id = ANY (v_iids))
           OR EXISTS (SELECT 1 FROM support_ticket_events e WHERE e.ticket_id = k.id AND e.actor_identity_id = ANY (v_iids)));

    -- Tickets they opened.
    FOR v_redacted IN
        UPDATE support_tickets k
        SET subject = CASE WHEN k.discord_tainted THEN '[Redacted Ticket #' || k.number || ']'
                           ELSE '[Deleted User Ticket #' || k.number || ']' END,
            client_request_id = NULL,
            redacted_at = NOW(),
            updated_at = NOW()
        WHERE k.tenant_id = v_t.id AND k.requester_identity_id = ANY (v_iids) AND k.redacted_at IS NULL
          AND NOT (k.id = ANY (v_held_ids))
        RETURNING k.id, k.number, k.discord_tainted
    LOOP
        PERFORM support_add_event(v_t.id, v_redacted.id, 'redacted', NULL, v_job.requested_by_caller, NULL, NULL, NULL);
        v_redacted_ids := v_redacted_ids || v_redacted.id;
        IF v_redacted.discord_tainted THEN
            -- A channel close the relay still owes (closed on the web, say) keeps the channel it deletes: the ids go into its
            -- payload before the binding loses them, so the bot can still delete the channel and the erased person's words
            -- in it (the binding's ids cleared, today's fn_anonymize_user_tickets; the close was owed already). The
            -- ids leave the payload once the close is delivered or finally fails (fn_support_complete_delivery,
            -- fn_support_fail_delivery).
            UPDATE support_deliveries d
            SET payload = d.payload || jsonb_build_object('channelId', b.channel_id, 'guildId', b.guild_id), updated_at = NOW()
            FROM (SELECT b2.channel_id, b2.guild_id FROM support_transport_bindings b2
                  WHERE b2.ticket_id = v_redacted.id AND b2.channel_id IS NOT NULL
                  ORDER BY (b2.unbound_at IS NULL) DESC, b2.bound_at DESC LIMIT 1) b
            WHERE d.tenant_id = v_t.id AND d.ticket_id = v_redacted.id AND d.kind = 'channel_close'
              AND d.state IN ('pending', 'claimed') AND jsonb_typeof(d.payload -> 'channelId') IS DISTINCT FROM 'number';
            UPDATE support_transport_bindings b
            SET unbound_at = COALESCE(b.unbound_at, NOW()),
                unbound_reason = COALESCE(b.unbound_reason, 'erased'),
                guild_id = NULL,
                channel_id = NULL
            WHERE b.ticket_id = v_redacted.id;
        END IF;
    END LOOP;

    -- Their messages, on every ticket and in every role.
    WITH r AS (
        UPDATE support_messages m
        SET content = '[message deleted - account removed]', discord_message_id = NULL, redacted_at = NOW()
        WHERE m.tenant_id = v_t.id AND m.author_identity_id = ANY (v_iids) AND m.redacted_at IS NULL
          AND NOT (m.ticket_id = ANY (v_held_ids))
        RETURNING m.id
    )
    SELECT COALESCE(array_agg(r.id), '{}') INTO v_msg_ids FROM r;

    -- The outbox: a payload is a projected copy, so a delivery of one of their messages (any state, delivered ones too)
    -- or addressed to them carries their words or their subject. Its payload goes; a pending one never sends.
    UPDATE support_deliveries d
    SET payload = '{"redacted": true}'::jsonb,
        state = CASE WHEN d.state = 'pending' THEN 'failed' ELSE d.state END,
        claimed_until = CASE WHEN d.state = 'pending' THEN NULL ELSE d.claimed_until END,
        last_error = CASE WHEN d.state = 'pending' THEN 'erased' ELSE d.last_error END,
        updated_at = NOW()
    WHERE d.tenant_id = v_t.id
      AND NOT (d.ticket_id = ANY (v_held_ids))
      AND (d.recipient_identity_id = ANY (v_iids)
           OR d.message_id IN (SELECT m.id FROM support_messages m
                               WHERE m.tenant_id = v_t.id AND m.author_identity_id = ANY (v_iids)))
      AND d.payload IS DISTINCT FROM '{"redacted": true}'::jsonb;

    -- A ticket this run redacted: what its Discord relay still had waiting goes too, whoever's message it relays (but a
    -- channel close, which carries its channel now and still runs). Held
    -- tickets are never among them (skipped whole above); a claimed row is the bot's in flight and settles on its own (its
    -- next claim after the lease finds the channel unbound and fails it). Staff events (the adapter's) carry no words
    -- and stay.
    UPDATE support_deliveries d
    SET payload = '{"redacted": true}'::jsonb, state = 'failed', claimed_until = NULL, last_error = 'erased', updated_at = NOW()
    WHERE d.tenant_id = v_t.id AND d.ticket_id = ANY (v_redacted_ids) AND d.state = 'pending'
      AND d.owner_kind = 'discord_app' AND d.kind <> 'channel_close';

    -- The Discord ids the relay recorded go too (Discord ids are cleared; the messages' own discord_message_id went
    -- above): NULL on the delivered relays of their own messages (the rows the outbox scrub above targets) and on every
    -- delivered close of a ticket of theirs that is redacted (the bot reported the channel's id, which builds before
    -- this one stored). Judged on the rows, not on this run's lists, so a re-run also clears what an earlier
    -- build's run left. Held tickets are skipped, as everywhere.
    UPDATE support_deliveries d
    SET delivered_ref = NULL, updated_at = NOW()
    WHERE d.tenant_id = v_t.id AND d.owner_kind = 'discord_app' AND d.state = 'delivered' AND d.delivered_ref IS NOT NULL
      AND NOT (d.ticket_id = ANY (v_held_ids))
      AND ((d.kind = 'channel_message'
            AND d.message_id IN (SELECT m.id FROM support_messages m
                                 WHERE m.tenant_id = v_t.id AND m.author_identity_id = ANY (v_iids)))
        OR (d.kind = 'channel_close'
            AND d.ticket_id IN (SELECT k.id FROM support_tickets k
                                WHERE k.tenant_id = v_t.id AND k.requester_identity_id = ANY (v_iids) AND k.redacted_at IS NOT NULL)));

    UPDATE support_tickets k SET assignee_identity_id = NULL, updated_at = NOW()
    WHERE k.tenant_id = v_t.id AND k.assignee_identity_id = ANY (v_iids) AND NOT (k.id = ANY (v_held_ids));
    UPDATE support_tickets k SET closed_by_identity_id = NULL
    WHERE k.tenant_id = v_t.id AND k.closed_by_identity_id = ANY (v_iids) AND NOT (k.id = ANY (v_held_ids));

    -- The append-only guard lets exactly this change through: the note, to the erasure text.
    UPDATE support_ticket_events e
    SET note = '[note deleted - account removed]'
    WHERE e.tenant_id = v_t.id AND e.actor_identity_id = ANY (v_iids) AND e.note IS NOT NULL
      AND e.note <> '[note deleted - account removed]' AND NOT (e.ticket_id = ANY (v_held_ids));

    -- Their files: rows go now, objects are targets.
    WITH d AS (
        DELETE FROM support_attachments a
        WHERE a.tenant_id = v_t.id AND a.uploader_identity_id = ANY (v_iids) AND NOT (a.ticket_id = ANY (v_held_ids))
        RETURNING a.object_key
    )
    SELECT COALESCE(array_agg(d.object_key), '{}') INTO v_new_keys FROM d;

    WITH d AS (
        DELETE FROM support_upload_records u
        WHERE u.tenant_id = v_t.id AND u.uploader_identity_id = ANY (v_iids) AND u.consumed_at IS NULL
          AND (u.ticket_id IS NULL OR NOT (u.ticket_id = ANY (v_held_ids)))
        RETURNING u.staging_key
    )
    SELECT v_new_keys || COALESCE(array_agg(d.staging_key), '{}') INTO v_new_keys FROM d;

    IF cardinality(v_held_ids) = 0 THEN
        UPDATE support_identities i
        SET subject = 'erased:' || i.id::text, display_name = NULL, display_refreshed_at = NULL, erased_at = NOW()
        WHERE i.id = ANY (v_iids) AND i.erased_at IS NULL;
    END IF;

    -- Targets: the row work done, every object (kept from earlier runs, new ones appended), the current holds.
    SELECT jsonb_build_array(jsonb_build_object('kind', 'rows', 'state', 'done', 'at', NOW()))
           || COALESCE((SELECT jsonb_agg(e) FROM jsonb_array_elements(v_job.targets) e WHERE e ->> 'kind' = 'object'), '[]'::jsonb)
           || COALESCE((SELECT jsonb_agg(jsonb_build_object('kind', 'object', 'key', k, 'state', 'pending', 'attempts', 0))
                        FROM unnest(v_new_keys) k
                        WHERE NOT EXISTS (SELECT 1 FROM jsonb_array_elements(v_job.targets) e
                                          WHERE e ->> 'kind' = 'object' AND e ->> 'key' = k)), '[]'::jsonb)
           || v_held
    INTO v_targets;

    SELECT COALESCE(array_agg(e ->> 'key') FILTER (WHERE e ->> 'kind' = 'object' AND e ->> 'state' = 'pending'), '{}'),
           COALESCE(array_agg((e ->> 'number')::bigint) FILTER (WHERE e ->> 'kind' = 'held'), '{}')
    INTO v_pending, v_numbers
    FROM jsonb_array_elements(v_targets) e;

    v_state := CASE WHEN cardinality(v_pending) = 0 AND cardinality(v_numbers) = 0 THEN 'completed' ELSE 'pending' END;

    UPDATE support_jobs j
    SET targets = v_targets, attempts = j.attempts + 1, state = v_state,
        completed_at = CASE WHEN v_state = 'completed' THEN NOW() END, updated_at = NOW()
    WHERE j.id = v_job.id;

    RETURN QUERY SELECT v_state, v_pending, v_numbers;
END;
$$;

COMMENT ON FUNCTION support.fn_support_run_erasure(UUID, UUID) IS
    'Runs an erasure job''s DB part (re-runnable); held tickets skipped whole; returns pending object keys and held numbers.';

-- The service reports one object target: deleted (done) or failed (stays pending, attempts counted, error kept).
-- Returns the job state; completed once no target is pending.
CREATE OR REPLACE FUNCTION support.fn_support_complete_erasure_target(
    p_tenant_id     UUID,
    p_job_id        UUID,
    p_object_key    TEXT,
    p_succeeded     BOOLEAN,
    p_error         TEXT DEFAULT NULL
)
RETURNS TEXT
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t        support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_job      support_jobs;
    v_targets  JSONB;
    v_state    TEXT;
BEGIN
    SELECT * INTO v_job FROM support_jobs j WHERE j.id = p_job_id AND j.tenant_id = v_t.id FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'job_not_found');
    END IF;
    IF NOT EXISTS (SELECT 1 FROM jsonb_array_elements(v_job.targets) e
                   WHERE e ->> 'kind' = 'object' AND e ->> 'key' = p_object_key) THEN
        PERFORM support_refuse(404, 'target_not_found');
    END IF;

    SELECT jsonb_agg(
               CASE WHEN x.e ->> 'kind' = 'object' AND x.e ->> 'key' = p_object_key AND x.e ->> 'state' = 'pending'
                    THEN x.e || jsonb_build_object(
                             'state', CASE WHEN p_succeeded THEN 'done' ELSE 'pending' END,
                             'attempts', COALESCE((x.e ->> 'attempts')::int, 0) + 1,
                             'error', CASE WHEN p_succeeded THEN NULL ELSE left(p_error, 300) END)
                    ELSE x.e END
               ORDER BY x.ord)
    INTO v_targets
    FROM jsonb_array_elements(v_job.targets) WITH ORDINALITY AS x(e, ord);

    v_state := CASE WHEN v_job.state = 'pending'
                         AND NOT EXISTS (SELECT 1 FROM jsonb_array_elements(v_targets) e WHERE e ->> 'state' = 'pending')
                    THEN 'completed' ELSE v_job.state END;

    UPDATE support_jobs j
    SET targets = v_targets, state = v_state,
        completed_at = CASE WHEN v_state = 'completed' THEN COALESCE(j.completed_at, NOW()) END,
        last_error = CASE WHEN p_succeeded THEN j.last_error ELSE left(p_error, 500) END,
        updated_at = NOW()
    WHERE j.id = v_job.id;
    RETURN v_state;
END;
$$;

COMMENT ON FUNCTION support.fn_support_complete_erasure_target(UUID, UUID, TEXT, BOOLEAN, TEXT) IS
    'Records one erasure object target done or failed; completes the job when nothing is pending.';

-- ----------------------------------------------------------------------------
-- Legacy ingest (importer): the platform v1's ticket store into a provisioning tenant
-- ----------------------------------------------------------------------------
-- The migrator reads the platform's tables and sends batches through the service's POST ingest/batches. One batch is ONE
-- transaction: fn_support_ingest_batch (every kind but the pending deliveries), then, when the batch carries any,
-- fn_support_ingest_deliveries, whose relay payloads Support.Core projects in between from the rows the first call wrote
-- (the audience rules run only in Support.Core). A refusal anywhere writes nothing, so a killed run resumes from
-- its checkpoint without duplicates. Every ticket, message and category is keyed on support_legacy_map (source
-- import): absent, it is inserted; present, it is updated only where the content differs, so "changed" counts a real
-- change and a re-run of a batch answers zeros. Bindings are keyed on their ticket, Discord settings on (application,
-- guild), a pending delivery on its legacy message (idempotency key legacy:dc:<id>). Nothing here is read by a person, a
-- bot or the relay until activation: every requester, staff and bot read answers 409 tenant_provisioning, and the outbox
-- claim refuses a provisioning tenant.
--
-- Erasure always wins. Account deletion reaches Support by two roads while the tenant is provisioning: the platform's
-- erasure job (fn_support_run_erasure, which runs in any state) and the migrator's delta, which carries the platform's own
-- redaction (sentinel user 0, redacted text). A batch only ever moves a row TOWARD redaction: a redacted ticket or
-- message keeps its stored text, people and Discord ids; a row whose person is erased or has an erasure pending keeps
-- that person (moving it to the sentinel would take it out of the job, and out of its legal hold).

-- The tenant an ingest call writes, locked: provisioning (SU409 tenant_active), its issuer set (people are filed under
-- it; the service writes it at startup), and p_checkpoint not older than the highest stamp in support_legacy_map
-- (SU409 checkpoint_behind; an equal one is a retry of the batch the migrator last sent). The row lock makes one batch
-- at a time per tenant and none beside an activation (fn_support_activate_tenant locks the same row); the state is read
-- again under it.
CREATE OR REPLACE FUNCTION support.support_legacy_begin(p_tenant_id UUID, p_checkpoint BIGINT)
RETURNS support.support_tenants
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t       support_tenants := support_tenant_row(p_tenant_id, 'ingest');
    v_stored  BIGINT;
BEGIN
    IF p_checkpoint IS NULL OR p_checkpoint < 0 THEN
        PERFORM support_refuse(422, 'checkpoint_invalid');
    END IF;
    SELECT * INTO v_t FROM support_tenants t WHERE t.id = v_t.id FOR UPDATE;
    IF v_t.state <> 'provisioning' THEN
        PERFORM support_refuse(409, 'tenant_active');
    END IF;
    IF v_t.identity_issuer IS NULL THEN
        PERFORM support_refuse(409, 'tenant_issuer_unset');
    END IF;
    SELECT max(m.checkpoint_batch) INTO v_stored FROM support_legacy_map m WHERE m.tenant_id = v_t.id;
    IF p_checkpoint < v_stored THEN
        PERFORM support_refuse(409, 'checkpoint_behind', 'The stored checkpoint is ' || v_stored::text || '.');
    END IF;
    RETURN v_t;
END;
$$;

-- The Support id a legacy row became, or NULL.
CREATE OR REPLACE FUNCTION support.support_legacy_id(p_tenant_id UUID, p_kind TEXT, p_legacy_id BIGINT)
RETURNS UUID
LANGUAGE sql
SET search_path = support, pg_temp
AS $$
    SELECT m.support_id FROM support.support_legacy_map m
    WHERE m.tenant_id = p_tenant_id AND m.source = 'eod_v1' AND m.legacy_kind = p_kind AND m.legacy_id = p_legacy_id;
$$;

-- Records a legacy row's map entry, or stamps an existing one with the batch that named it (the checkpoint GET ingest/
-- checkpoint reads is the highest stamp). updated_at moves only when the Support row changed or the stamp moved, so a
-- re-run of the same batch writes nothing at all.
CREATE OR REPLACE FUNCTION support.support_legacy_stamp(
    p_tenant_id UUID, p_kind TEXT, p_legacy_id BIGINT, p_support_id UUID, p_checkpoint BIGINT, p_changed BOOLEAN)
RETURNS VOID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    INSERT INTO support_legacy_map AS m (tenant_id, source, legacy_kind, legacy_id, support_id, checkpoint_batch)
    VALUES (p_tenant_id, 'eod_v1', p_kind, p_legacy_id, p_support_id, p_checkpoint)
    ON CONFLICT ON CONSTRAINT support_legacy_map_unique DO UPDATE
        SET checkpoint_batch = GREATEST(m.checkpoint_batch, EXCLUDED.checkpoint_batch),
            updated_at = NOW()
        WHERE p_changed OR m.checkpoint_batch IS DISTINCT FROM GREATEST(m.checkpoint_batch, EXCLUDED.checkpoint_batch);
END;
$$;

-- A batch member: absent or null is an empty list, anything but a list of objects is the caller's 422.
CREATE OR REPLACE FUNCTION support.support_legacy_list(p_batch JSONB, p_key TEXT)
RETURNS JSONB
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF p_batch -> p_key IS NULL OR jsonb_typeof(p_batch -> p_key) = 'null' THEN
        RETURN '[]'::jsonb;
    END IF;
    IF jsonb_typeof(p_batch -> p_key) <> 'array'
       OR EXISTS (SELECT 1 FROM jsonb_array_elements(p_batch -> p_key) e WHERE jsonb_typeof(e) <> 'object') THEN
        PERFORM support_refuse(422, 'batch_invalid', '''' || p_key || ''' is a list of objects.');
    END IF;
    RETURN p_batch -> p_key;
END;
$$;

-- The one erased identity of a tenant's migrated history ("deleted-sentinel requesters mapped to an erased
-- identity"). The platform's account deletion hands a person's tickets and messages to its sentinel user 0
-- (UserDeletionConstants.SentinelUserId, 53_user_deletion_functions.sql step 4) and keeps no trace of who they were, so
-- every sentinel reference becomes this identity: already erased (erased:<id>, no name), never able to act. Its id is
-- derived from the tenant's, so every batch and every re-run finds the same row (DO NOTHING: no lock on it).
CREATE OR REPLACE FUNCTION support.support_legacy_erased_identity(p_tenant support.support_tenants)
RETURNS UUID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_id UUID := md5(p_tenant.id::text || ':eod_v1:erased')::uuid;
BEGIN
    INSERT INTO support_identities (id, issuer, subject, erased_at)
    VALUES (v_id, p_tenant.identity_issuer, 'erased:' || v_id::text, NOW())
    ON CONFLICT (id) DO NOTHING;
    RETURN v_id;
END;
$$;

-- A legacy person: NULL for none; the platform's deleted-account sentinel '0' (Support.Client LegacySubjects.DeletedAccount) is
-- the tenant's erased identity; anyone else is their the platform user id under the tenant's issuer. An identity that exists is
-- read, not upserted, so this takes no lock on it (the batch locks every person it touches afterwards, in id order); a
-- new one is created by fn_support_ensure_identity, never named here (the batch carries no display names).
CREATE OR REPLACE FUNCTION support.support_legacy_identity(p_tenant support.support_tenants, p_sub TEXT)
RETURNS UUID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_id UUID;
BEGIN
    IF p_sub IS NULL THEN
        RETURN NULL;
    END IF;
    IF p_sub = '0' THEN
        RETURN support_legacy_erased_identity(p_tenant);
    END IF;
    IF p_sub LIKE 'erased:%' THEN
        PERFORM support_refuse(422, 'subject_invalid');
    END IF;
    SELECT COALESCE(i.merged_into, i.id) INTO v_id FROM support_identities i
    WHERE i.issuer = p_tenant.identity_issuer AND i.subject = p_sub;
    IF FOUND THEN
        RETURN v_id;
    END IF;
    RETURN fn_support_ensure_identity(p_tenant.id, p_tenant.identity_issuer, p_sub, NULL);
END;
$$;

-- Whether a stored row's person must stay on it: erased already, or with an erasure job pending in the tenant.
-- Moving the row to anyone else, the sentinel included, would take it out of that job (fn_support_merge_identities
-- refuses the same move, identity_erasure_pending).
CREATE OR REPLACE FUNCTION support.support_legacy_pinned(p_tenant_id UUID, p_identity_id UUID)
RETURNS BOOLEAN
LANGUAGE sql
SET search_path = support, pg_temp
AS $$
    SELECT p_identity_id IS NOT NULL AND (
        EXISTS (SELECT 1 FROM support.support_identities i WHERE i.id = p_identity_id AND i.erased_at IS NOT NULL)
        OR EXISTS (SELECT 1 FROM support.support_jobs j
                   WHERE j.tenant_id = p_tenant_id AND j.kind = 'identity_erasure' AND j.subject_identity_id = p_identity_id
                     AND j.state = 'pending'));
$$;

-- One migrator batch (POST ingest/batches; p_batch is the wire's IngestBatchRequest, camelCase), but its
-- pending deliveries: fn_support_ingest_deliveries takes those in the same transaction. Provisioning only (SU409
-- tenant_active once active). Order inside a batch: people, categories, tickets, messages, bindings, channel
-- states, failed relays, settings, so a batch may carry a ticket and its messages together.
--   People first: the sentinel's pending erasure job is locked (job, then people, as fn_support_run_erasure takes
--     them); every person the batch names is resolved, then they and every person stored on a row the batch will update
--     are locked FOR SHARE in id order, before any ticket: identity, then tickets, the order every write, the merge and
--     fn_support_run_erasure take them in, so a batch and an erasure wait on each other, never deadlock. A person erased
--     between the resolve and the lock is SU409 identity_erased_retry: the migrator sends the same batch again.
--   Checkpoint (support_legacy_begin): monotonic, an equal one accepted. Every map row a batch names (a binding names
--     its ticket) is stamped with it.
--   Categories: by legacy id; name, description, emoji, active, order, default priority, intake as sent.
--   Tickets: number = legacy id, migrated, origin and created_via as sent (the migrator derives created_via) and
--     never changed after (SU409 legacy_ticket_immutable); requester, assignee and closer by the platform user id, the deleted-
--     account sentinel as the tenant's erased identity; legal hold carried; created_at / updated_at as sent (never
--     NOW, so a re-run compares equal); the Discord taint never undone. A requester that is the sentinel, with no
--     live hold, makes the ticket redacted as an erasure would: redacted_at = sent, else updated_at, the placeholder
--     subject, its bindings cleared; it can't be reopened.
--     Refs '<kind>:<id>' are added, never removed. A new ticket records one 'migrated' event and nothing else: the platform has
--     no event history to carry (a reopen is the internal note it rode, §), and Support's transitions start at
--     activation.
--   Messages: inserted in (createdAt, legacy id) order, so seq (the cursor) follows time within a batch; the migrator
--     sends them chronologically across batches. A system or assistant internal note stays system (author optional).
--     Ticket, role, visibility, origin and time never change (SU409 legacy_message_immutable); content, author, Discord
--     id and redaction do (deletion's step 4b redacts a person's messages in place). The pending legacy relay of a
--     message is closed when the message turns redacted or its text changes (failed, legacy_redacted, payload scrubbed),
--     when the platform gave up on it (syncFailedAt: failed, legacy_sync_failed), and when the old bot has delivered it (it now
--     carries its Discord id): never sent twice, never sent stale.
--     The platform keeps no redacted_at on a message: the placeholder text, or the sentinel author on a ticket with no live hold,
--     makes it redacted (redacted_at = the ticket's updated_at or its own time, whichever is later; the placeholder;
--     no Discord id).
--   Redacted rows (above): a stored redaction keeps the stored subject / text, requester / author and Discord id; a
--     stored requester or author that is erased or has an erasure pending stays. Assignee and closer carry no words and
--     follow the batch (on a redacted ticket too, unless the stored one is erased).
--   Bindings: the ticket's live binding (an equal one keeps; another channel unbinds the old one first); taints it. A
--     redacted ticket is never bound again, nor a channel the platform already let go of. channelState 'unbound' or 'deleted'
--     (the platform's discord_channel_deleted_at) ends the live binding (legacy_unbound); a redacted ticket's bindings lose their
--     Discord ids, as fn_support_run_erasure clears them.
--   Failed relays: a web reply the platform gave up on (syncFailedAt) on a bound ticket with no legacy relay yet gets one in state
--     failed (legacy_sync_failed), so no later batch can enqueue it.
--   Settings: per (application, guild), every field as sent (0 or '' clears).
--   Removed files (removedAttachments, legacy attachment ids: the delta's anti-join): row and map row deleted, the object
--     keys returned (removedObjectKeys) for the service to delete after commit; a file on a held ticket stays (skipped).
--   A file's uploader follows its message's author, unless the stored uploader is erased or has an erasure pending.
--   A touched ticket that involves the sentinel and is not fully redacted (a live hold, say) opens or refreshes the
--     sentinel identity's pending identity_erasure job (rows target pending, a held target per held ticket), so the
--     erasure worker's next run redacts what is left once nothing holds it.
-- A message or binding naming a legacy row no batch has sent is SU422 legacy_*_unknown (the batch aborts: skipping
-- would make the counts lie). Returns the rows written per kind: {"categories", "tickets", "messages", "bindings",
-- "settings", "deliveries", "attachments"} (deliveries: the legacy relays this batch closed or recorded as failed;
-- attachments: files removed), "skippedAttachments" (removals a hold refused) and "removedObjectKeys".
CREATE OR REPLACE FUNCTION support.fn_support_ingest_batch(p_tenant_id UUID, p_checkpoint BIGINT, p_batch JSONB)
RETURNS JSONB
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t             support_tenants := support_legacy_begin(p_tenant_id, p_checkpoint);
    v_sentinel      UUID := md5(p_tenant_id::text || ':eod_v1:erased')::uuid;
    v_e             JSONB;
    v_r             JSONB;
    v_settings      JSONB;
    v_held          JSONB;
    v_ref           TEXT;
    v_sub           TEXT;
    v_key           TEXT;
    v_kind          TEXT := 'batch';
    v_at            TEXT := '?';
    v_legacy        BIGINT;
    v_app           BIGINT;
    v_id            UUID;
    v_ticket        UUID;
    v_lock          UUID[];
    v_touched       UUID[] := '{}';
    v_ids           JSONB := '{}'::jsonb;
    v_changed       BOOLEAN;
    v_restale       BOOLEAN;
    v_open          BOOLEAN;
    v_hold          TIMESTAMPTZ;
    v_touched_at    TIMESTAMPTZ;
    v_rows          INTEGER;
    v_k             support_tickets;
    v_nk            support_tickets;
    v_m             support_messages;
    v_nm            support_messages;
    v_nc            support_categories;
    v_b             support_transport_bindings;
    v_nb            support_transport_bindings;
    v_n_categories  INTEGER := 0;
    v_n_tickets     INTEGER := 0;
    v_n_messages    INTEGER := 0;
    v_n_bindings    INTEGER := 0;
    v_n_settings    INTEGER := 0;
    v_n_deliveries  INTEGER := 0;
    v_n_attachments INTEGER := 0;
    v_n_held_files  INTEGER := 0;
    v_removed_keys  TEXT[] := '{}';
BEGIN
    IF p_batch IS NULL OR jsonb_typeof(p_batch) <> 'object' THEN
        PERFORM support_refuse(422, 'batch_invalid');
    END IF;

    BEGIN
        -- ---- People: resolved, then locked with the people stored on the rows this batch updates ----
        -- The sentinel's pending erasure job first: fn_support_run_erasure takes a job, then its people, and this batch may
        -- refresh that job at the end, so it takes them in the same order (job, identities, tickets).
        PERFORM 1 FROM support_jobs j
        WHERE j.tenant_id = v_t.id AND j.kind = 'identity_erasure' AND j.subject_identity_id = v_sentinel AND j.state = 'pending'
        FOR UPDATE;

        FOR v_sub IN
            SELECT DISTINCT x.sub FROM (
                SELECT e ->> 'requesterSub' AS sub FROM jsonb_array_elements(support_legacy_list(p_batch, 'tickets')) e
                UNION ALL SELECT e ->> 'assigneeSub' FROM jsonb_array_elements(support_legacy_list(p_batch, 'tickets')) e
                UNION ALL SELECT e ->> 'closedBySub' FROM jsonb_array_elements(support_legacy_list(p_batch, 'tickets')) e
                UNION ALL SELECT e ->> 'authorSub' FROM jsonb_array_elements(support_legacy_list(p_batch, 'messages')) e
            ) x
            WHERE x.sub IS NOT NULL
            ORDER BY x.sub
        LOOP
            v_ids := v_ids || jsonb_build_object(v_sub, support_legacy_identity(v_t, v_sub));
        END LOOP;

        SELECT array_agg(DISTINCT x.id) INTO v_lock
        FROM (
            SELECT j.value::uuid AS id FROM jsonb_each_text(v_ids) j
            UNION ALL
            SELECT unnest(ARRAY[k.requester_identity_id, k.assignee_identity_id, k.closed_by_identity_id])
            FROM support_legacy_map m JOIN support_tickets k ON k.id = m.support_id
            WHERE m.tenant_id = v_t.id AND m.source = 'eod_v1' AND m.legacy_kind = 'ticket'
              AND m.legacy_id IN (SELECT (e ->> 'legacyId')::bigint
                                  FROM jsonb_array_elements(support_legacy_list(p_batch, 'tickets')) e)
            UNION ALL
            SELECT s.author_identity_id
            FROM support_legacy_map m JOIN support_messages s ON s.id = m.support_id
            WHERE m.tenant_id = v_t.id AND m.source = 'eod_v1' AND m.legacy_kind = 'message'
              AND m.legacy_id IN (SELECT (e ->> 'legacyId')::bigint
                                  FROM jsonb_array_elements(support_legacy_list(p_batch, 'messages')) e)
            UNION ALL
            -- The uploaders of those messages' files: a file follows its message's author (below).
            SELECT a.uploader_identity_id
            FROM support_legacy_map m JOIN support_attachments a ON a.message_id = m.support_id
            WHERE m.tenant_id = v_t.id AND m.source = 'eod_v1' AND m.legacy_kind = 'message'
              AND m.legacy_id IN (SELECT (e ->> 'legacyId')::bigint
                                  FROM jsonb_array_elements(support_legacy_list(p_batch, 'messages')) e)
        ) x
        WHERE x.id IS NOT NULL;
        PERFORM 1 FROM support_identities i WHERE i.id = ANY (COALESCE(v_lock, '{}')) ORDER BY i.id FOR SHARE;
        -- Someone it named was erased between the resolve and the lock: the batch would write to an erased person. The
        -- migrator sends the same batch again (an equal checkpoint is a retry); its next resolve gets a fresh identity.
        IF EXISTS (SELECT 1 FROM jsonb_each_text(v_ids) j JOIN support_identities i ON i.id = j.value::uuid
                   WHERE j.key <> '0' AND i.erased_at IS NOT NULL) THEN
            PERFORM support_refuse(409, 'identity_erased_retry', 'A person this batch names was erased while it ran; send the batch again.');
        END IF;

        -- ---- Categories ----
        v_kind := 'category';
        v_at := '?';
        FOR v_e IN SELECT e FROM jsonb_array_elements(support_legacy_list(p_batch, 'categories')) e LOOP
            v_at := COALESCE(v_e ->> 'legacyId', '?');
            v_legacy := (v_e ->> 'legacyId')::bigint;
            v_nc.name := btrim(v_e ->> 'name');
            v_nc.description := NULLIF(btrim(v_e ->> 'description'), '');
            v_nc.emoji := NULLIF(btrim(v_e ->> 'emoji'), '');
            v_nc.is_active := (v_e ->> 'isActive')::boolean;
            v_nc.sort_order := (v_e ->> 'sortOrder')::integer;
            v_nc.default_priority := v_e ->> 'defaultPriority';
            v_nc.accepts_intake := (v_e ->> 'acceptsIntake')::boolean;

            v_id := support_legacy_id(v_t.id, 'category', v_legacy);
            IF v_id IS NULL THEN
                INSERT INTO support_categories (tenant_id, name, description, emoji, is_active, sort_order, default_priority,
                                                accepts_intake)
                VALUES (v_t.id, v_nc.name, v_nc.description, v_nc.emoji, v_nc.is_active, v_nc.sort_order,
                        v_nc.default_priority, v_nc.accepts_intake)
                RETURNING id INTO v_id;
                v_changed := TRUE;
            ELSE
                UPDATE support_categories c
                SET name = v_nc.name, description = v_nc.description, emoji = v_nc.emoji, is_active = v_nc.is_active,
                    sort_order = v_nc.sort_order, default_priority = v_nc.default_priority,
                    accepts_intake = v_nc.accepts_intake, updated_at = NOW()
                WHERE c.tenant_id = v_t.id AND c.id = v_id
                  AND (c.name, c.description, c.emoji, c.is_active, c.sort_order, c.default_priority, c.accepts_intake)
                      IS DISTINCT FROM
                      (v_nc.name, v_nc.description, v_nc.emoji, v_nc.is_active, v_nc.sort_order, v_nc.default_priority,
                       v_nc.accepts_intake);
                v_changed := FOUND;
            END IF;
            PERFORM support_legacy_stamp(v_t.id, 'category', v_legacy, v_id, p_checkpoint, v_changed);
            v_n_categories := v_n_categories + v_changed::integer;
        END LOOP;

        -- ---- Tickets ----
        v_kind := 'ticket';
        v_at := '?';
        FOR v_e IN SELECT e FROM jsonb_array_elements(support_legacy_list(p_batch, 'tickets')) e LOOP
            v_at := COALESCE(v_e ->> 'legacyId', '?');
            v_legacy := (v_e ->> 'legacyId')::bigint;
            v_nk.category_id := NULL;
            IF v_e ->> 'categoryLegacyId' IS NOT NULL THEN
                v_nk.category_id := support_legacy_id(v_t.id, 'category', (v_e ->> 'categoryLegacyId')::bigint);
                IF v_nk.category_id IS NULL THEN
                    PERFORM support_refuse(422, 'legacy_category_unknown',
                        'Legacy ticket ' || v_at || ' names category ' || (v_e ->> 'categoryLegacyId') || ', which no batch has sent.');
                END IF;
            END IF;
            v_nk.requester_identity_id := (v_ids ->> (v_e ->> 'requesterSub'))::uuid;
            v_nk.assignee_identity_id := (v_ids ->> (v_e ->> 'assigneeSub'))::uuid;
            v_nk.closed_by_identity_id := (v_ids ->> (v_e ->> 'closedBySub'))::uuid;
            v_nk.status := v_e ->> 'status';
            v_nk.priority := v_e ->> 'priority';
            v_nk.subject := v_e ->> 'subject';
            v_nk.origin := v_e ->> 'origin';
            v_nk.created_via := v_e ->> 'createdVia';
            v_nk.discord_tainted := (v_e ->> 'discordTainted')::boolean OR (v_e ->> 'origin') = 'discord';
            v_nk.legal_hold_until := (v_e ->> 'legalHoldUntil')::timestamptz;
            v_nk.legal_hold_reason := NULLIF(btrim(v_e ->> 'legalHoldReason'), '');
            v_nk.closed_at := (v_e ->> 'closedAt')::timestamptz;
            v_nk.created_at := (v_e ->> 'createdAt')::timestamptz;
            v_nk.updated_at := (v_e ->> 'updatedAt')::timestamptz;
            v_nk.redacted_at := (v_e ->> 'redactedAt')::timestamptz;

            v_id := support_legacy_id(v_t.id, 'ticket', v_legacy);
            IF v_id IS NULL THEN
                -- A deleted requester with no live hold: the ticket is redacted as fn_support_run_erasure redacts it
                -- (placeholder subject, no reopen); its bindings are cleared below (channel states).
                IF (v_e ->> 'requesterSub') = '0' AND NOT COALESCE(v_nk.legal_hold_until > NOW(), FALSE) THEN
                    v_nk.redacted_at := COALESCE(v_nk.redacted_at, v_nk.updated_at);
                    v_nk.subject := CASE WHEN v_nk.discord_tainted THEN '[Redacted Ticket #' || v_legacy || ']'
                                         ELSE '[Deleted User Ticket #' || v_legacy || ']' END;
                END IF;
                INSERT INTO support_tickets (tenant_id, number, category_id, requester_identity_id, assignee_identity_id,
                                             status, priority, subject, origin, created_via, migrated, discord_tainted,
                                             legal_hold_until, legal_hold_reason, closed_at, closed_by_identity_id,
                                             created_at, updated_at, redacted_at)
                VALUES (v_t.id, v_legacy, v_nk.category_id, v_nk.requester_identity_id, v_nk.assignee_identity_id,
                        v_nk.status, v_nk.priority, v_nk.subject, v_nk.origin, v_nk.created_via, TRUE, v_nk.discord_tainted,
                        v_nk.legal_hold_until, v_nk.legal_hold_reason, v_nk.closed_at, v_nk.closed_by_identity_id,
                        v_nk.created_at, v_nk.updated_at, v_nk.redacted_at)
                RETURNING id INTO v_id;
                PERFORM support_add_event(v_t.id, v_id, 'migrated', NULL, 'eod-migrator', NULL, v_legacy::text, 'eod_v1');
                v_changed := TRUE;
            ELSE
                SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_id FOR UPDATE;
                IF (v_k.origin, v_k.created_via) IS DISTINCT FROM (v_nk.origin, v_nk.created_via) THEN
                    PERFORM support_refuse(409, 'legacy_ticket_immutable',
                        'Legacy ticket ' || v_at || ': origin and created_via never change.');
                END IF;
                -- The taint is never undone.
                v_nk.discord_tainted := v_k.discord_tainted OR v_nk.discord_tainted;
                IF v_k.redacted_at IS NOT NULL THEN
                    -- Redacted (by the erasure or an earlier batch): only toward redaction, so its subject and requester
                    -- stay. Assignee and closer carry no words: they follow the batch, unless the stored one is erased.
                    v_nk.subject := v_k.subject;
                    v_nk.requester_identity_id := v_k.requester_identity_id;
                    IF EXISTS (SELECT 1 FROM support_identities i WHERE i.id = v_k.assignee_identity_id AND i.erased_at IS NOT NULL) THEN
                        v_nk.assignee_identity_id := v_k.assignee_identity_id;
                    END IF;
                    IF EXISTS (SELECT 1 FROM support_identities i WHERE i.id = v_k.closed_by_identity_id AND i.erased_at IS NOT NULL) THEN
                        v_nk.closed_by_identity_id := v_k.closed_by_identity_id;
                    END IF;
                    v_nk.redacted_at := v_k.redacted_at;
                ELSE
                    -- A requester erased or with an erasure pending stays on the row (the job owns it, its hold too).
                    -- Only the requester: assignee and closer carry no words and follow the batch.
                    IF support_legacy_pinned(v_t.id, v_k.requester_identity_id) THEN
                        v_nk.requester_identity_id := v_k.requester_identity_id;
                    END IF;
                    IF (v_e ->> 'requesterSub') = '0' AND NOT COALESCE(v_nk.legal_hold_until > NOW(), FALSE) THEN
                        v_nk.redacted_at := COALESCE(v_nk.redacted_at, v_nk.updated_at);
                        v_nk.subject := CASE WHEN v_nk.discord_tainted THEN '[Redacted Ticket #' || v_legacy || ']'
                                             ELSE '[Deleted User Ticket #' || v_legacy || ']' END;
                    END IF;
                END IF;
                UPDATE support_tickets k
                SET category_id = v_nk.category_id, requester_identity_id = v_nk.requester_identity_id,
                    assignee_identity_id = v_nk.assignee_identity_id, status = v_nk.status, priority = v_nk.priority,
                    subject = v_nk.subject, discord_tainted = v_nk.discord_tainted,
                    legal_hold_until = v_nk.legal_hold_until, legal_hold_reason = v_nk.legal_hold_reason,
                    closed_at = v_nk.closed_at, closed_by_identity_id = v_nk.closed_by_identity_id,
                    created_at = v_nk.created_at, updated_at = v_nk.updated_at, redacted_at = v_nk.redacted_at
                WHERE k.id = v_id
                  AND (k.category_id, k.requester_identity_id, k.assignee_identity_id, k.status, k.priority, k.subject,
                       k.discord_tainted, k.legal_hold_until, k.legal_hold_reason, k.closed_at, k.closed_by_identity_id,
                       k.created_at, k.updated_at, k.redacted_at)
                      IS DISTINCT FROM
                      (v_nk.category_id, v_nk.requester_identity_id, v_nk.assignee_identity_id, v_nk.status, v_nk.priority,
                       v_nk.subject, v_nk.discord_tainted, v_nk.legal_hold_until, v_nk.legal_hold_reason, v_nk.closed_at,
                       v_nk.closed_by_identity_id, v_nk.created_at, v_nk.updated_at, v_nk.redacted_at);
                v_changed := FOUND;
            END IF;

            -- Typed references (filed_report:<id> for the three bug categories): added, never removed.
            IF v_e -> 'refs' IS NOT NULL AND jsonb_typeof(v_e -> 'refs') <> 'null' THEN
                IF jsonb_typeof(v_e -> 'refs') <> 'array' THEN
                    PERFORM support_refuse(422, 'ref_invalid', 'Legacy ticket ' || v_at || ': refs is a list.');
                END IF;
                FOR v_r IN SELECT r FROM jsonb_array_elements(v_e -> 'refs') r LOOP
                    v_ref := CASE WHEN jsonb_typeof(v_r) = 'string' THEN v_r #>> '{}' END;
                    IF v_ref IS NULL OR position(':' IN v_ref) < 2 THEN
                        PERFORM support_refuse(422, 'ref_invalid', 'Legacy ticket ' || v_at || ': a ref is <kind>:<id>.');
                    END IF;
                    INSERT INTO support_ticket_refs (tenant_id, ticket_id, ref_kind, ref_id)
                    VALUES (v_t.id, v_id, split_part(v_ref, ':', 1), substr(v_ref, position(':' IN v_ref) + 1))
                    ON CONFLICT ON CONSTRAINT support_ticket_refs_unique DO NOTHING;
                    GET DIAGNOSTICS v_rows = ROW_COUNT;
                    v_changed := v_changed OR v_rows > 0;
                END LOOP;
            END IF;

            v_touched := v_touched || v_id;
            PERFORM support_legacy_stamp(v_t.id, 'ticket', v_legacy, v_id, p_checkpoint, v_changed);
            v_n_tickets := v_n_tickets + v_changed::integer;
        END LOOP;

        -- ---- Messages ----
        v_kind := 'message';
        v_at := '?';
        FOR v_e IN SELECT e FROM jsonb_array_elements(support_legacy_list(p_batch, 'messages')) e
                   ORDER BY (e ->> 'createdAt')::timestamptz, (e ->> 'legacyId')::bigint LOOP
            v_at := COALESCE(v_e ->> 'legacyId', '?');
            v_legacy := (v_e ->> 'legacyId')::bigint;
            v_ticket := support_legacy_id(v_t.id, 'ticket', (v_e ->> 'ticketLegacyId')::bigint);
            IF v_ticket IS NULL THEN
                PERFORM support_refuse(422, 'legacy_ticket_unknown',
                    'Legacy message ' || v_at || ' names ticket ' || COALESCE(v_e ->> 'ticketLegacyId', '?') || ', which no batch has sent.');
            END IF;
            v_nm.author_identity_id := (v_ids ->> (v_e ->> 'authorSub'))::uuid;
            v_nm.author_role := v_e ->> 'authorRole';
            v_nm.visibility := v_e ->> 'visibility';
            v_nm.staff_masked := (v_e ->> 'staffMasked')::boolean;
            v_nm.is_assistant := (v_e ->> 'isAssistant')::boolean;
            v_nm.content := v_e ->> 'content';
            v_nm.origin := v_e ->> 'origin';
            v_nm.created_at := (v_e ->> 'createdAt')::timestamptz;
            v_nm.discord_message_id := (v_e ->> 'discordMessageId')::bigint;
            v_nm.redacted_at := (v_e ->> 'redactedAt')::timestamptz;
            -- The platform keeps no redacted_at on a message: its deletion (step 4b) writes the placeholder text and hands the
            -- message to user 0. A message by the sentinel author is redacted here when it carries the placeholder text or
            -- its ticket has no live hold (a live person quoting the placeholder is left alone), written as fn_support_run_erasure writes one (placeholder, no Discord id),
            -- so no relay of it ever goes out and no later batch brings its words back.
            SELECT k.legal_hold_until, k.updated_at INTO v_hold, v_touched_at FROM support_tickets k WHERE k.id = v_ticket;
            IF v_nm.redacted_at IS NULL
               AND (v_e ->> 'authorSub') = '0'
               AND (v_nm.content = '[message deleted - account removed]' OR NOT COALESCE(v_hold > NOW(), FALSE)) THEN
                v_nm.redacted_at := GREATEST(v_touched_at, v_nm.created_at);
            END IF;
            IF v_nm.redacted_at IS NOT NULL THEN
                v_nm.content := '[message deleted - account removed]';
                v_nm.discord_message_id := NULL;
            END IF;
            v_restale := FALSE;

            v_id := support_legacy_id(v_t.id, 'message', v_legacy);
            IF v_id IS NULL THEN
                INSERT INTO support_messages (tenant_id, ticket_id, author_identity_id, author_role, visibility, staff_masked,
                                              is_assistant, content, origin, discord_message_id, created_at, redacted_at)
                VALUES (v_t.id, v_ticket, v_nm.author_identity_id, v_nm.author_role, v_nm.visibility, v_nm.staff_masked,
                        v_nm.is_assistant, v_nm.content, v_nm.origin, v_nm.discord_message_id, v_nm.created_at,
                        v_nm.redacted_at)
                RETURNING id INTO v_id;
                v_changed := TRUE;
            ELSE
                SELECT * INTO v_m FROM support_messages m WHERE m.id = v_id FOR UPDATE;
                IF (v_m.ticket_id, v_m.author_role, v_m.visibility, v_m.origin, v_m.created_at)
                   IS DISTINCT FROM (v_ticket, v_nm.author_role, v_nm.visibility, v_nm.origin, v_nm.created_at) THEN
                    PERFORM support_refuse(409, 'legacy_message_immutable',
                        'Legacy message ' || v_at || ': its ticket, role, visibility, origin and time never change.');
                END IF;
                IF v_m.redacted_at IS NOT NULL THEN
                    -- Redacted: its text, author and Discord id stay.
                    v_nm.content := v_m.content;
                    v_nm.author_identity_id := v_m.author_identity_id;
                    v_nm.discord_message_id := v_m.discord_message_id;
                    v_nm.redacted_at := v_m.redacted_at;
                ELSE
                    IF support_legacy_pinned(v_t.id, v_m.author_identity_id) THEN
                        v_nm.author_identity_id := v_m.author_identity_id;
                    END IF;
                    -- Its words went or changed: a relay queued with the old words must not go out.
                    v_restale := v_nm.redacted_at IS NOT NULL OR v_nm.content IS DISTINCT FROM v_m.content;
                END IF;
                UPDATE support_messages m
                SET author_identity_id = v_nm.author_identity_id, staff_masked = v_nm.staff_masked,
                    is_assistant = v_nm.is_assistant, content = v_nm.content,
                    discord_message_id = v_nm.discord_message_id, redacted_at = v_nm.redacted_at
                WHERE m.id = v_id
                  AND (m.author_identity_id, m.staff_masked, m.is_assistant, m.content, m.discord_message_id, m.redacted_at)
                      IS DISTINCT FROM
                      (v_nm.author_identity_id, v_nm.staff_masked, v_nm.is_assistant, v_nm.content,
                       v_nm.discord_message_id, v_nm.redacted_at);
                v_changed := FOUND;
            END IF;

            -- A file's uploader is its message's author (the platform files a capture under the message's author, and its deletion
            -- moves both together), so a file follows an author that moved (to the sentinel, say). A stored uploader that
            -- is erased or has an erasure pending stays: the job owns that file.
            UPDATE support_attachments a SET uploader_identity_id = v_nm.author_identity_id
            WHERE a.message_id = v_id AND v_nm.author_identity_id IS NOT NULL
              AND a.uploader_identity_id IS DISTINCT FROM v_nm.author_identity_id
              AND NOT support_legacy_pinned(v_t.id, a.uploader_identity_id);

            IF v_nm.origin = 'discord' THEN
                UPDATE support_tickets k SET discord_tainted = TRUE WHERE k.id = v_ticket AND NOT k.discord_tainted;
            END IF;

            -- Its pending legacy relay: scrubbed when its words went or changed (run_erasure's shape), failed when
            -- The platform gave up on it, done when the old bot delivered it. The first that applies closes it.
            v_key := 'legacy:dc:' || v_legacy::text;
            IF v_restale THEN
                UPDATE support_deliveries d
                SET payload = '{"redacted": true}'::jsonb, state = 'failed', claimed_until = NULL,
                    last_error = 'legacy_redacted', updated_at = NOW()
                WHERE d.tenant_id = v_t.id AND d.idempotency_key = v_key AND d.state IN ('pending', 'claimed');
                GET DIAGNOSTICS v_rows = ROW_COUNT;
                v_n_deliveries := v_n_deliveries + v_rows;
            END IF;
            IF v_e ->> 'syncFailedAt' IS NOT NULL THEN
                UPDATE support_deliveries d
                SET state = 'failed', claimed_until = NULL, last_error = 'legacy_sync_failed', updated_at = NOW()
                WHERE d.tenant_id = v_t.id AND d.idempotency_key = v_key AND d.state IN ('pending', 'claimed');
                GET DIAGNOSTICS v_rows = ROW_COUNT;
                v_n_deliveries := v_n_deliveries + v_rows;
            END IF;
            IF v_nm.discord_message_id IS NOT NULL THEN
                UPDATE support_deliveries d
                SET state = 'delivered', delivered_ref = v_nm.discord_message_id::text, claimed_until = NULL,
                    updated_at = NOW()
                WHERE d.tenant_id = v_t.id AND d.idempotency_key = v_key AND d.state IN ('pending', 'claimed');
                GET DIAGNOSTICS v_rows = ROW_COUNT;
                v_n_deliveries := v_n_deliveries + v_rows;
            END IF;

            v_touched := v_touched || v_ticket;
            PERFORM support_legacy_stamp(v_t.id, 'message', v_legacy, v_id, p_checkpoint, v_changed);
            v_n_messages := v_n_messages + v_changed::integer;
        END LOOP;

        -- ---- Bindings ----
        v_kind := 'binding';
        v_at := '?';
        FOR v_e IN SELECT e FROM jsonb_array_elements(support_legacy_list(p_batch, 'bindings')) e LOOP
            v_at := COALESCE(v_e ->> 'ticketLegacyId', '?');
            v_legacy := (v_e ->> 'ticketLegacyId')::bigint;
            v_ticket := support_legacy_id(v_t.id, 'ticket', v_legacy);
            IF v_ticket IS NULL THEN
                PERFORM support_refuse(422, 'legacy_ticket_unknown',
                    'A binding names legacy ticket ' || v_at || ', which no batch has sent.');
            END IF;
            v_nb.application_id := (v_e ->> 'applicationId')::bigint;
            v_nb.guild_id := (v_e ->> 'guildId')::bigint;
            v_nb.channel_id := (v_e ->> 'channelId')::bigint;
            v_nb.bound_at := (v_e ->> 'boundAt')::timestamptz;
            v_changed := FALSE;

            SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_ticket;
            SELECT * INTO v_b FROM support_transport_bindings b WHERE b.ticket_id = v_ticket AND b.unbound_at IS NULL FOR UPDATE;
            IF FOUND AND (v_b.application_id, v_b.guild_id, v_b.channel_id)
                         IS NOT DISTINCT FROM (v_nb.application_id, v_nb.guild_id, v_nb.channel_id) THEN
                UPDATE support_transport_bindings b SET bound_at = v_nb.bound_at
                WHERE b.id = v_b.id AND b.bound_at IS DISTINCT FROM v_nb.bound_at;
                v_changed := FOUND;
            ELSIF v_k.redacted_at IS NULL
                  AND NOT EXISTS (SELECT 1 FROM support_transport_bindings b
                                  WHERE b.ticket_id = v_ticket AND b.unbound_at IS NOT NULL
                                    AND b.application_id = v_nb.application_id AND b.channel_id = v_nb.channel_id) THEN
                -- A redacted ticket is never bound again, nor a channel this ticket already let go of.
                IF v_b.id IS NOT NULL THEN
                    UPDATE support_transport_bindings b SET unbound_at = NOW(), unbound_reason = 'legacy_rebound'
                    WHERE b.id = v_b.id;
                END IF;
                INSERT INTO support_transport_bindings (tenant_id, ticket_id, application_id, guild_id, channel_id, bound_at)
                VALUES (v_t.id, v_ticket, v_nb.application_id, v_nb.guild_id, v_nb.channel_id, v_nb.bound_at);
                UPDATE support_tickets k SET discord_tainted = TRUE WHERE k.id = v_ticket AND NOT k.discord_tainted;
                v_changed := TRUE;
            END IF;

            PERFORM support_legacy_stamp(v_t.id, 'ticket', v_legacy, v_ticket, p_checkpoint, FALSE);
            v_n_bindings := v_n_bindings + v_changed::integer;
        END LOOP;

        -- ---- Channel states: the platform let the channel go, or the ticket is redacted ----
        FOR v_e IN SELECT e FROM jsonb_array_elements(support_legacy_list(p_batch, 'tickets')) e LOOP
            v_at := COALESCE(v_e ->> 'legacyId', '?');
            v_ticket := support_legacy_id(v_t.id, 'ticket', (v_e ->> 'legacyId')::bigint);
            SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_ticket;
            IF (v_e ->> 'channelState') IN ('unbound', 'deleted') THEN
                UPDATE support_transport_bindings b
                SET unbound_at = COALESCE((v_e ->> 'channelDeletedAt')::timestamptz, v_k.updated_at),
                    unbound_reason = 'legacy_unbound'
                WHERE b.ticket_id = v_ticket AND b.unbound_at IS NULL;
                GET DIAGNOSTICS v_rows = ROW_COUNT;
                v_n_bindings := v_n_bindings + v_rows;
            END IF;
            -- As fn_support_run_erasure: a redacted ticket's channel bindings end and lose their Discord ids.
            IF v_k.redacted_at IS NOT NULL THEN
                UPDATE support_transport_bindings b
                SET unbound_at = COALESCE(b.unbound_at, v_k.updated_at),
                    unbound_reason = COALESCE(b.unbound_reason, 'legacy_unbound'),
                    guild_id = NULL,
                    channel_id = NULL
                WHERE b.ticket_id = v_ticket
                  AND (b.unbound_at IS NULL OR b.guild_id IS NOT NULL OR b.channel_id IS NOT NULL);
                GET DIAGNOSTICS v_rows = ROW_COUNT;
                v_n_bindings := v_n_bindings + v_rows;
            END IF;
        END LOOP;

        -- ---- Relays the platform gave up on: recorded failed, so nothing enqueues them later ----
        v_kind := 'delivery';
        FOR v_e IN SELECT e FROM jsonb_array_elements(support_legacy_list(p_batch, 'messages')) e
                   WHERE e ->> 'syncFailedAt' IS NOT NULL LOOP
            v_at := COALESCE(v_e ->> 'legacyId', '?');
            v_legacy := (v_e ->> 'legacyId')::bigint;
            v_key := 'legacy:dc:' || v_legacy::text;
            SELECT * INTO v_m FROM support_messages m WHERE m.id = support_legacy_id(v_t.id, 'message', v_legacy);
            SELECT b.application_id INTO v_app FROM support_transport_bindings b
            WHERE b.ticket_id = v_m.ticket_id AND b.unbound_at IS NULL;
            IF FOUND AND v_m.visibility = 'public' AND v_m.origin = 'web'
               AND NOT EXISTS (SELECT 1 FROM support_deliveries d WHERE d.tenant_id = v_t.id AND d.idempotency_key = v_key) THEN
                INSERT INTO support_deliveries (tenant_id, ticket_id, message_id, owner_kind, owner_application_id, kind,
                                                payload, state, attempts, last_error, idempotency_key)
                VALUES (v_t.id, v_m.ticket_id, v_m.id, 'discord_app', v_app, 'channel_message',
                        '{"legacy": "sync_failed"}'::jsonb, 'failed', 0, 'legacy_sync_failed', v_key);
                v_n_deliveries := v_n_deliveries + 1;
            END IF;
        END LOOP;

        -- ---- Files the platform no longer has (the delta's anti-join, : an attachment deleted -> its Support row and
        -- object removed) ----
        -- The row and its map row go now; the object keys are returned for the service to delete after this commits. A
        -- file on a ticket under a live legal hold stays (counted as skipped): the hold keeps it. An id never stored, or
        -- already removed, changes nothing.
        v_kind := 'attachment';
        v_at := '?';
        IF p_batch -> 'removedAttachments' IS NOT NULL AND jsonb_typeof(p_batch -> 'removedAttachments') <> 'null' THEN
            IF jsonb_typeof(p_batch -> 'removedAttachments') <> 'array' THEN
                PERFORM support_refuse(422, 'batch_invalid', '''removedAttachments'' is a list of legacy ids.');
            END IF;
            FOR v_e IN SELECT e FROM jsonb_array_elements(p_batch -> 'removedAttachments') e LOOP
                v_at := COALESCE(v_e #>> '{}', '?');
                v_legacy := (v_e #>> '{}')::bigint;
                v_id := support_legacy_id(v_t.id, 'attachment', v_legacy);
                CONTINUE WHEN v_id IS NULL;
                IF EXISTS (SELECT 1 FROM support_attachments a JOIN support_tickets k ON k.id = a.ticket_id
                           WHERE a.id = v_id AND k.legal_hold_until > NOW()) THEN
                    v_n_held_files := v_n_held_files + 1;
                    CONTINUE;
                END IF;
                DELETE FROM support_attachments a WHERE a.id = v_id RETURNING a.object_key INTO v_ref;
                IF FOUND THEN
                    v_removed_keys := v_removed_keys || v_ref;
                    v_n_attachments := v_n_attachments + 1;
                END IF;
                DELETE FROM support_legacy_map m
                WHERE m.tenant_id = v_t.id AND m.source = 'eod_v1' AND m.legacy_kind = 'attachment' AND m.legacy_id = v_legacy;
            END LOOP;
        END IF;

        -- ---- Discord settings ----
        v_kind := 'settings';
        v_at := '?';
        FOR v_e IN SELECT e FROM jsonb_array_elements(support_legacy_list(p_batch, 'settings')) e LOOP
            v_settings := v_e -> 'settings';
            v_at := COALESCE(v_e ->> 'applicationId', '?') || '/' || COALESCE(v_settings ->> 'guildId', '?');
            IF v_settings IS NULL OR jsonb_typeof(v_settings) <> 'object' THEN
                PERFORM support_refuse(422, 'settings_invalid', 'Legacy settings ' || v_at || ' carry no settings.');
            END IF;
            INSERT INTO support_discord_settings AS s (tenant_id, application_id, guild_id, ticket_channel_category_id,
                                                       log_channel_id, admin_role_id, support_role_id,
                                                       max_open_per_requester, welcome_message)
            VALUES (v_t.id, (v_e ->> 'applicationId')::bigint, (v_settings ->> 'guildId')::bigint,
                    NULLIF((v_settings ->> 'ticketChannelCategoryId')::bigint, 0), NULLIF((v_settings ->> 'logChannelId')::bigint, 0),
                    NULLIF((v_settings ->> 'adminRoleId')::bigint, 0), NULLIF((v_settings ->> 'supportRoleId')::bigint, 0),
                    (v_settings ->> 'maxOpenPerRequester')::integer, NULLIF(v_settings ->> 'welcomeMessage', ''))
            ON CONFLICT (tenant_id, application_id, guild_id) DO UPDATE
                SET ticket_channel_category_id = EXCLUDED.ticket_channel_category_id,
                    log_channel_id = EXCLUDED.log_channel_id,
                    admin_role_id = EXCLUDED.admin_role_id,
                    support_role_id = EXCLUDED.support_role_id,
                    max_open_per_requester = EXCLUDED.max_open_per_requester,
                    welcome_message = EXCLUDED.welcome_message,
                    updated_at = NOW()
                WHERE (s.ticket_channel_category_id, s.log_channel_id, s.admin_role_id, s.support_role_id,
                       s.max_open_per_requester, s.welcome_message)
                      IS DISTINCT FROM
                      (EXCLUDED.ticket_channel_category_id, EXCLUDED.log_channel_id, EXCLUDED.admin_role_id,
                       EXCLUDED.support_role_id, EXCLUDED.max_open_per_requester, EXCLUDED.welcome_message);
            GET DIAGNOSTICS v_rows = ROW_COUNT;
            v_n_settings := v_n_settings + v_rows;
        END LOOP;

        -- ---- A deleted account's rows not yet redacted: the sentinel's erasure job owns them ----
        -- The platform's deletion left the person as user 0 and Support never saw who they were, so no erasure of theirs can name
        -- these rows. The sentinel's own job does. Any touched ticket that involves the sentinel and is not fully
        -- redacted (the ticket, or a message the sentinel wrote there) opens or refreshes that job: its rows target goes
        -- back to pending, so the erasure worker runs it again, and each held ticket is a held target.
        -- fn_support_run_erasure skips a held ticket until its hold ends, then redacts what the sentinel wrote there;
        -- re-erasing the erased identity changes nothing. The job row was locked at the start of the batch.
        v_kind := 'batch';
        v_at := '?';
        SELECT count(*) > 0,
               COALESCE(jsonb_agg(jsonb_build_object('kind', 'held', 'number', k.number, 'until', k.legal_hold_until,
                                                     'reason', k.legal_hold_reason, 'state', 'pending') ORDER BY k.number)
                            FILTER (WHERE k.legal_hold_until > NOW()), '[]'::jsonb)
        INTO v_open, v_held
        FROM support_tickets k
        WHERE k.id = ANY (v_touched)
          -- What the sentinel's erasure would still change here: its ticket unredacted, it as assignee or closer, or a
          -- message it wrote unredacted.
          AND ((k.requester_identity_id = v_sentinel AND k.redacted_at IS NULL)
               OR k.assignee_identity_id = v_sentinel OR k.closed_by_identity_id = v_sentinel
               OR EXISTS (SELECT 1 FROM support_messages m
                          WHERE m.ticket_id = k.id AND m.author_identity_id = v_sentinel AND m.redacted_at IS NULL));
        IF v_open THEN
            INSERT INTO support_jobs AS j (tenant_id, kind, subject_identity_id, targets, requested_by_caller)
            VALUES (v_t.id, 'identity_erasure', v_sentinel,
                    jsonb_build_array(jsonb_build_object('kind', 'rows', 'state', 'pending')) || v_held, 'eod-migrator')
            ON CONFLICT (tenant_id, kind, subject_identity_id) WHERE state = 'pending' DO UPDATE
                SET targets = COALESCE((SELECT jsonb_agg(o) FROM jsonb_array_elements(j.targets) o WHERE o ->> 'kind' <> 'rows'),
                                       '[]'::jsonb)
                              || jsonb_build_array(jsonb_build_object('kind', 'rows', 'state', 'pending'))
                              || COALESCE((SELECT jsonb_agg(n) FROM jsonb_array_elements(v_held) n
                                           WHERE NOT EXISTS (SELECT 1 FROM jsonb_array_elements(j.targets) o
                                                             WHERE o ->> 'kind' = 'held' AND o ->> 'number' = n ->> 'number')),
                                          '[]'::jsonb),
                    updated_at = NOW()
                WHERE NOT EXISTS (SELECT 1 FROM jsonb_array_elements(j.targets) o
                                  WHERE o ->> 'kind' = 'rows' AND o ->> 'state' = 'pending')
                   OR EXISTS (SELECT 1 FROM jsonb_array_elements(v_held) n
                              WHERE NOT EXISTS (SELECT 1 FROM jsonb_array_elements(j.targets) o
                                                WHERE o ->> 'kind' = 'held' AND o ->> 'number' = n ->> 'number'));
        END IF;
    EXCEPTION
        -- A row the schema refuses names its kind and legacy id (the DETAIL), so the migrator can find it.
        WHEN unique_violation THEN
            PERFORM support_refuse(409,
                CASE v_kind WHEN 'category' THEN 'category_name_taken'
                            WHEN 'ticket' THEN 'ticket_number_taken'
                            WHEN 'message' THEN 'discord_message_taken'
                            WHEN 'binding' THEN 'channel_already_bound'
                            ELSE v_kind || '_conflict' END,
                'Legacy ' || v_kind || ' ' || v_at || ': ' || SQLERRM);
        WHEN check_violation OR not_null_violation OR foreign_key_violation OR data_exception THEN
            PERFORM support_refuse(422, v_kind || '_invalid', 'Legacy ' || v_kind || ' ' || v_at || ': ' || SQLERRM);
    END;

    RETURN jsonb_build_object('categories', v_n_categories, 'tickets', v_n_tickets, 'messages', v_n_messages,
                              'bindings', v_n_bindings, 'settings', v_n_settings, 'deliveries', v_n_deliveries,
                              'attachments', v_n_attachments, 'skippedAttachments', v_n_held_files,
                              'removedObjectKeys', to_jsonb(v_removed_keys));
END;
$$;

COMMENT ON FUNCTION support.fn_support_ingest_batch(UUID, BIGINT, JSONB) IS
    'One eod-migrator batch into a provisioning tenant (upserts keyed on support_legacy_map; a re-run answers zeros; only ever toward redaction). Returns rows written per kind.';

-- A batch's pending deliveries, in the transaction of its fn_support_ingest_batch call: p_deliveries =
-- [{"messageLegacyId": n, "attempts": n, "payload": "<RelayChannelMessage JSON>"}], each payload Support.Core's relay
-- projection of the message as it now stands (Audience.RelayPayload; files by id, so the migrator sends a delivery after
-- its message's attachments). A channel_message for a legacy web reply still undelivered: public (else SU422
-- message_internal), origin web and no Discord id (else SU422 delivery_invalid), on a ticket with a live binding (else
-- SU422 legacy_ticket_unbound), owned by that binding's application (the bot, which activation makes the tenant's
-- delivery owner, so its claim finds them), the legacy attempts carried. Enqueued once per legacy message (key
-- legacy:dc:<id>): a re-run never adds a second, and never rewrites the first. Skipped, not refused (the counts say so):
-- a redacted message or one on a redacted ticket (erasure won; its words never go out), and one whose legacy relay was
-- already closed as failed (the platform gave up on it, or its words were scrubbed). Stamps each named message's map row with
-- p_checkpoint (support_legacy_begin's rules).
CREATE OR REPLACE FUNCTION support.fn_support_ingest_deliveries(p_tenant_id UUID, p_checkpoint BIGINT, p_deliveries JSONB)
RETURNS TABLE (enqueued INTEGER, skipped INTEGER)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t         support_tenants := support_legacy_begin(p_tenant_id, p_checkpoint);
    v_e         JSONB;
    v_at        TEXT := '?';
    v_legacy    BIGINT;
    v_id        UUID;
    v_m         support_messages;
    v_k         support_tickets;
    v_d         support_deliveries;
    v_app       BIGINT;
    v_key       TEXT;
    v_n         INTEGER := 0;
    v_skipped   INTEGER := 0;
BEGIN
    BEGIN
        FOR v_e IN SELECT e FROM jsonb_array_elements(support_legacy_list(jsonb_build_object('deliveries', p_deliveries), 'deliveries')) e LOOP
            v_at := COALESCE(v_e ->> 'messageLegacyId', '?');
            v_legacy := (v_e ->> 'messageLegacyId')::bigint;
            v_id := support_legacy_id(v_t.id, 'message', v_legacy);
            IF v_id IS NULL THEN
                PERFORM support_refuse(422, 'legacy_message_unknown',
                    'A delivery names legacy message ' || v_at || ', which no batch has sent.');
            END IF;
            SELECT * INTO v_m FROM support_messages m WHERE m.id = v_id;
            SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_m.ticket_id;
            v_key := 'legacy:dc:' || v_legacy::text;
            SELECT * INTO v_d FROM support_deliveries d WHERE d.tenant_id = v_t.id AND d.idempotency_key = v_key;

            IF v_m.redacted_at IS NOT NULL OR v_k.redacted_at IS NOT NULL
               OR (v_d.id IS NOT NULL AND v_d.state = 'failed' AND v_d.last_error LIKE 'legacy\_%') THEN
                v_skipped := v_skipped + 1;
            ELSE
                IF v_m.visibility <> 'public' THEN
                    PERFORM support_refuse(422, 'message_internal', 'Legacy message ' || v_at || ' is an internal note.');
                END IF;
                IF v_m.origin <> 'web' OR v_m.discord_message_id IS NOT NULL THEN
                    PERFORM support_refuse(422, 'delivery_invalid', 'Legacy message ' || v_at || ' is not an undelivered web reply.');
                END IF;
                SELECT b.application_id INTO v_app FROM support_transport_bindings b
                WHERE b.ticket_id = v_m.ticket_id AND b.unbound_at IS NULL;
                IF NOT FOUND THEN
                    PERFORM support_refuse(422, 'legacy_ticket_unbound', 'Legacy message ' || v_at || ' is on a ticket with no channel.');
                END IF;
                IF v_d.id IS NULL THEN
                    IF jsonb_typeof(v_e -> 'payload') IS DISTINCT FROM 'string' THEN
                        PERFORM support_refuse(422, 'delivery_invalid', 'Legacy message ' || v_at || ': no relay payload.');
                    END IF;
                    INSERT INTO support_deliveries (tenant_id, ticket_id, message_id, owner_kind, owner_application_id, kind,
                                                    payload, attempts, idempotency_key)
                    VALUES (v_t.id, v_m.ticket_id, v_m.id, 'discord_app', v_app, 'channel_message', (v_e ->> 'payload')::jsonb,
                            (v_e ->> 'attempts')::integer, v_key);
                    v_n := v_n + 1;
                END IF;
            END IF;

            PERFORM support_legacy_stamp(v_t.id, 'message', v_legacy, v_id, p_checkpoint, FALSE);
        END LOOP;
    EXCEPTION
        WHEN check_violation OR not_null_violation OR foreign_key_violation OR unique_violation OR data_exception THEN
            PERFORM support_refuse(422, 'delivery_invalid', 'Legacy delivery ' || v_at || ': ' || SQLERRM);
    END;
    RETURN QUERY SELECT v_n, v_skipped;
END;
$$;

COMMENT ON FUNCTION support.fn_support_ingest_deliveries(UUID, BIGINT, JSONB) IS
    'A migrator batch''s pending legacy deliveries (channel_message, owned by the binding''s application), once per legacy message; redacted or given-up ones skipped; payloads projected by Support.Core.';

-- One legacy attachment (PUT ingest/attachments/{legacyAttachmentId}), recorded AFTER the service
-- has streamed its bytes to p_object_key and read them back with the SHA-256 the migrator sent: this call is the
-- reference switch, so nothing points at bytes that weren't verified. Provisioning only (SU409 tenant_active).
-- Keyed on support_legacy_map (kind attachment): absent, the row is inserted (created); present, its object, name,
-- size, type and hash become the verified ones, and the old object key is returned when it changed, for the service to
-- delete. The message is found by its legacy id (SU422 legacy_message_unknown) and never changes for a mapped
-- attachment (SU409 legacy_attachment_immutable).
--   p_reuse: a re-send whose bytes are already stored, with p_object_key the stored key the service read (no new object).
--     Every refusal below still runs and the metadata is reconciled, but it only ever touches that row: when the file is
--     no longer recorded, or under another key (a removal or a replace committed since the service read it), it is SU409
--     legacy_attachment_retry and nothing is written; the service then stores the bytes in full. It never inserts a row
--     naming a key some other request may be deleting.
--   The uploader IS the message's author (the platform files a capture under the message's author, TicketCommandService, and its
--     deletion moves both together). p_uploader_sub is optional: when sent it must name that author, as resolved through
--     a merge (the platform's deleted-account sentinel '0' names the tenant's erased identity, or an author Support keeps pinned
--     by an erasure), else SU422 legacy_uploader_mismatch. No identity is ever created from it. A system line (no
--     author) takes no file (SU422 attachment_invalid).
--   Erasure wins (the batch's rules), and is judged before the uploader is: never on a redacted message or
--     ticket, and never for an author or stored uploader who is erased or has an erasure pending, unless the ticket is
--     under a live hold (a hold keeps the files the erasure would otherwise delete; its job deletes them by uploader when
--     the hold ends): SU409 legacy_attachment_erased. A stored uploader that is erased or has an erasure pending stays
--     on the row. A mapped attachment whose row an erasure deleted is not brought back (the same refusal).
--   Size up to the legacy ceiling, 512 MB (Support.Client LegacyAttachmentUpload.MaxBytes): Discord files the platform captured
--     had no cap, and nobody loses what they have. Live uploads keep the tenant's ceiling.
--   People (the author, the stored uploader) are locked before the message, the message before the attachment:
--     identity, then rows, as every write and fn_support_run_erasure take them.
-- Stamps the map row without a checkpoint (attachments travel outside batches; the checkpoint is the batches').
CREATE OR REPLACE FUNCTION support.fn_support_ingest_attachment(
    p_tenant_id             UUID,
    p_legacy_attachment_id  BIGINT,
    p_message_legacy_id     BIGINT,
    p_uploader_sub          TEXT,
    p_object_key            TEXT,
    p_file_name             TEXT,
    p_content_type          TEXT,
    p_size_bytes            BIGINT,
    p_sha256                TEXT,
    p_reuse                 BOOLEAN DEFAULT FALSE
)
RETURNS TABLE (attachment_id UUID, created BOOLEAN, replaced_object_key TEXT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    c_legacy_ceiling CONSTANT BIGINT := 512 * 1024 * 1024;
    v_t         support_tenants := support_tenant_row(p_tenant_id, 'ingest');
    v_msg       UUID;
    v_m         support_messages;
    v_k         support_tickets;
    v_a         support_attachments;
    v_existing  UUID;
    v_named     UUID;
    v_author    UUID;
    v_uploader  UUID;
    v_id        UUID;
BEGIN
    -- Beside batches and other files (FOR SHARE), never beside an activation (FOR UPDATE): the state is read again.
    SELECT * INTO v_t FROM support_tenants t WHERE t.id = v_t.id FOR SHARE;
    IF v_t.state <> 'provisioning' THEN
        PERFORM support_refuse(409, 'tenant_active');
    END IF;
    IF v_t.identity_issuer IS NULL THEN
        PERFORM support_refuse(409, 'tenant_issuer_unset');
    END IF;
    IF p_legacy_attachment_id IS NULL OR p_legacy_attachment_id <= 0 OR p_sha256 IS NULL OR p_sha256 !~ '^[0-9a-fA-F]{64}$'
       OR p_size_bytes IS NULL OR p_size_bytes < 0 THEN
        PERFORM support_refuse(422, 'attachment_invalid');
    END IF;
    IF p_size_bytes > c_legacy_ceiling THEN
        PERFORM support_refuse(413, 'file_too_large');
    END IF;

    v_msg := support_legacy_id(v_t.id, 'message', p_message_legacy_id);
    IF v_msg IS NULL THEN
        PERFORM support_refuse(422, 'legacy_message_unknown',
            'Legacy attachment ' || p_legacy_attachment_id || ' names message ' || COALESCE(p_message_legacy_id::text, '?') || ', which no batch has sent.');
    END IF;
    SELECT * INTO v_m FROM support_messages m WHERE m.id = v_msg;
    IF v_m.author_identity_id IS NULL THEN
        PERFORM support_refuse(422, 'attachment_invalid', 'Legacy attachment ' || p_legacy_attachment_id || ': a system line takes no file.');
    END IF;
    v_existing := support_legacy_id(v_t.id, 'attachment', p_legacy_attachment_id);
    IF v_existing IS NOT NULL THEN
        SELECT * INTO v_a FROM support_attachments a WHERE a.id = v_existing AND a.tenant_id = v_t.id;
    END IF;

    -- Identity, then rows: the author and the stored uploader.
    PERFORM 1 FROM support_identities i WHERE i.id IN (v_m.author_identity_id, v_a.uploader_identity_id) ORDER BY i.id FOR SHARE;
    SELECT * INTO v_m FROM support_messages m WHERE m.id = v_msg FOR UPDATE;
    SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_m.ticket_id;

    -- Erasure first: a file of an erased person is refused as that, whatever header came with it.
    IF v_m.redacted_at IS NOT NULL OR v_k.redacted_at IS NOT NULL
       OR (NOT COALESCE(v_k.legal_hold_until > NOW(), FALSE)
           AND (support_legacy_pinned(v_t.id, v_m.author_identity_id) OR support_legacy_pinned(v_t.id, v_a.uploader_identity_id))) THEN
        PERFORM support_refuse(409, 'legacy_attachment_erased',
            'Legacy attachment ' || p_legacy_attachment_id || ': its message or its person is erased.');
    END IF;

    -- The uploader named, if any, must be the author (both as a merge resolves them): resolved, never created.
    IF p_uploader_sub IS NOT NULL THEN
        SELECT COALESCE(i.merged_into, i.id) INTO v_author FROM support_identities i WHERE i.id = v_m.author_identity_id;
        IF p_uploader_sub = '0' THEN
            v_named := md5(v_t.id::text || ':eod_v1:erased')::uuid;
        ELSE
            SELECT COALESCE(i.merged_into, i.id) INTO v_named FROM support_identities i
            WHERE i.issuer = v_t.identity_issuer AND i.subject = p_uploader_sub;
        END IF;
        IF v_named IS DISTINCT FROM v_author
           AND NOT (p_uploader_sub = '0' AND support_legacy_pinned(v_t.id, v_m.author_identity_id)) THEN
            PERFORM support_refuse(422, 'legacy_uploader_mismatch',
                'Legacy attachment ' || p_legacy_attachment_id || ': its uploader is its message''s author.');
        END IF;
    END IF;

    BEGIN
        IF v_existing IS NULL THEN
            IF COALESCE(p_reuse, FALSE) THEN
                PERFORM support_refuse(409, 'legacy_attachment_retry',
                    'Legacy attachment ' || p_legacy_attachment_id || ' is no longer recorded: send its bytes.');
            END IF;
            INSERT INTO support_attachments (tenant_id, ticket_id, message_id, uploader_identity_id, object_key, file_name,
                                             size_bytes, content_type, source, sha256)
            VALUES (v_t.id, v_m.ticket_id, v_m.id, v_m.author_identity_id, p_object_key, btrim(p_file_name), p_size_bytes,
                    p_content_type, 'legacy', lower(p_sha256))
            RETURNING id INTO v_id;
            PERFORM support_legacy_stamp(v_t.id, 'attachment', p_legacy_attachment_id, v_id, NULL, TRUE);
            RETURN QUERY SELECT v_id, TRUE, NULL::text;
            RETURN;
        END IF;

        SELECT * INTO v_a FROM support_attachments a WHERE a.id = v_existing AND a.tenant_id = v_t.id FOR UPDATE;
        IF NOT FOUND OR v_a.deleted_at IS NOT NULL THEN
            -- An erasure deleted it (its rows go, its object is the job's target): it is not brought back.
            PERFORM support_refuse(409, 'legacy_attachment_erased',
                'Legacy attachment ' || p_legacy_attachment_id || ' was deleted by an erasure.');
        END IF;
        IF COALESCE(p_reuse, FALSE) AND v_a.object_key <> p_object_key THEN
            PERFORM support_refuse(409, 'legacy_attachment_retry',
                'Legacy attachment ' || p_legacy_attachment_id || ' was stored again since: send its bytes.');
        END IF;
        IF v_a.message_id <> v_m.id THEN
            PERFORM support_refuse(409, 'legacy_attachment_immutable',
                'Legacy attachment ' || p_legacy_attachment_id || ' belongs to another message.');
        END IF;
        -- A stored uploader whose erasure owns the file stays on it (held, or it would have been refused above).
        v_uploader := CASE WHEN support_legacy_pinned(v_t.id, v_a.uploader_identity_id) THEN v_a.uploader_identity_id
                           ELSE v_m.author_identity_id END;
        UPDATE support_attachments a
        SET object_key = p_object_key, file_name = btrim(p_file_name), size_bytes = p_size_bytes,
            content_type = p_content_type, sha256 = lower(p_sha256), uploader_identity_id = v_uploader
        WHERE a.id = v_a.id
          AND (a.object_key, a.file_name, a.size_bytes, a.content_type, a.sha256, a.uploader_identity_id)
              IS DISTINCT FROM (p_object_key, btrim(p_file_name), p_size_bytes, p_content_type, lower(p_sha256), v_uploader);
        PERFORM support_legacy_stamp(v_t.id, 'attachment', p_legacy_attachment_id, v_a.id, NULL, FOUND);
        RETURN QUERY SELECT v_a.id, FALSE, CASE WHEN v_a.object_key <> p_object_key THEN v_a.object_key END;
    EXCEPTION WHEN check_violation OR not_null_violation OR unique_violation OR data_exception THEN
        PERFORM support_refuse(422, 'attachment_invalid', 'Legacy attachment ' || p_legacy_attachment_id || ': ' || SQLERRM);
    END;
END;
$$;

COMMENT ON FUNCTION support.fn_support_ingest_attachment(UUID, BIGINT, BIGINT, TEXT, TEXT, TEXT, TEXT, BIGINT, TEXT, BOOLEAN) IS
    'Records a verified legacy attachment on its migrated message (the reference switch, after the SHA-256 check; a re-send reconciles, or asks for its bytes); uploader = the message author; erasure wins.';

RESET ROLE;

-- ============================================================================
-- views
-- ============================================================================
-- ============================================================================
-- Support: every read
-- ============================================================================
-- support.vw_* are the only way support_runtime reads anything. Each is owned by support_owner (SET ROLE below) and
-- runs with its owner's rights (security_invoker stays off, PostgreSQL's default: the definer half of), so the
-- runtime holds SELECT on these and nothing on the tables.
--
-- THE TENANT OF A READ. Every tenant-scoped view returns only the rows of the tenant named by the transaction setting
-- support.tenant_id, and NO rows when it is unset or empty: a read that forgot its tenant fails closed instead of
-- reading every tenant (a view can't take the parameter every fn_* takes first). The service's repositories open a
-- transaction per request and run
--     SELECT set_config('support.tenant_id', '<tenant uuid>', true); -- SET LOCAL: gone at COMMIT / ROLLBACK
-- before their first view read; 's hosts resolve the tenant from the token's issuer, never from the request.
-- It is a guard against a missing predicate, not a boundary against the runtime itself (which may set any value).
-- Unscoped by design: vw_support_tenants (resolving the tenant by key or issuer comes first), the discovery views, and
-- vw_support_identities (an identity is global).
--
-- The views carry facts, not audience: what a requester may see is Support.Core's projector. The one
-- audience rule the database owns is the integrated tenant's absence from discovery.
--
-- CREATE OR REPLACE VIEW takes an ACCESS EXCLUSIVE lock on the view, and the replay runs while the service is serving:
-- behind a long read it would stall the boot. A short lock_timeout turns that into 55P03, which the boot migration
-- retries from the top (classify_migration_failure), instead.
-- A view only gains columns at its end (CREATE OR REPLACE VIEW can't reorder or drop one).
--
-- MERGED IDENTITIES (fn_support_merge_identities). A merged identity's rows keep pointing at it (history is never
-- rewritten), so the reads resolve it: an author, actor, adder, uploader, assignee or closer column carries
-- COALESCE(merged_into, id), and its name and erased flag are the resolved identity's. A merged person's old message
-- then reads as the person's, and "is this mine" compares hold. requester_identity_id is the ticket's own column: the
-- merge moves it, and every requester write compares against it.
-- ============================================================================

SET lock_timeout = '10s';
SET ROLE support_owner;

CREATE OR REPLACE VIEW support.vw_support_tenants AS
SELECT
    t.id AS tenant_id,
    t.key,
    t.kind,
    t.guild_id,
    t.state,
    t.discoverable,
    t.identity_issuer,
    t.capability_source,
    t.attachment_ceiling_bytes,
    t.next_number,
    t.created_at,
    t.updated_at,
    t.activated_at
FROM support.support_tenants t;

-- Discovery (a server directory, install counts): only discoverable tenants. The integrated tenant can't be one
-- (support_tenants_reserved_shape), so it is in no discovery view and no count.
CREATE OR REPLACE VIEW support.vw_support_tenant_directory AS
SELECT
    t.id AS tenant_id,
    t.key,
    t.guild_id,
    t.state,
    t.created_at,
    t.activated_at
FROM support.support_tenants t
WHERE t.discoverable;

CREATE OR REPLACE VIEW support.vw_support_directory_counts AS
SELECT
    count(*) AS tenant_count,
    count(*) FILTER (WHERE t.state = 'active') AS active_tenant_count
FROM support.support_tenants t
WHERE t.discoverable;

CREATE OR REPLACE VIEW support.vw_support_identities AS
SELECT
    i.id AS identity_id,
    i.issuer,
    i.subject,
    i.display_name,
    i.display_refreshed_at,
    i.erased_at,
    (i.erased_at IS NOT NULL) AS is_erased,
    i.created_at,
    i.merged_into,
    i.merged_at,
    -- Who this identity is now: itself, or whom it was merged into (one hop: the merge flattens).
    COALESCE(i.merged_into, i.id) AS canonical_identity_id
FROM support.support_identities i;

CREATE OR REPLACE VIEW support.vw_support_categories AS
SELECT
    c.tenant_id,
    c.id AS category_id,
    c.name,
    c.description,
    c.emoji,
    c.is_active,
    c.sort_order,
    c.default_priority,
    c.accepts_intake,
    c.created_at,
    c.updated_at
FROM support.support_categories c
WHERE c.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- A ticket with its counts, its latest public message and its live channel binding. requester_has_unread is 's
-- derived unread: not closed, and the latest public message isn't the requester's (today's fn_has_unread_ticket_activity).
CREATE OR REPLACE VIEW support.vw_support_tickets AS
SELECT
    k.tenant_id,
    k.id AS ticket_id,
    k.number,
    k.category_id,
    c.name AS category_name,
    k.requester_identity_id,
    ri.display_name AS requester_display_name,
    (ri.erased_at IS NOT NULL) AS requester_erased,
    COALESCE(ai0.merged_into, k.assignee_identity_id) AS assignee_identity_id,
    ai.display_name AS assignee_display_name,
    k.status,
    k.priority,
    k.subject,
    k.origin,
    k.created_via,
    k.migrated,
    k.identity_mode,
    k.discord_tainted,
    k.legal_hold_until,
    k.legal_hold_reason,
    COALESCE(k.legal_hold_until > NOW(), FALSE) AS legal_hold_active,
    k.closed_at,
    COALESCE(ci.merged_into, k.closed_by_identity_id) AS closed_by_identity_id,
    k.client_request_id,
    k.reopen_requested_at,
    (k.reopen_requested_at IS NOT NULL) AS reopen_requested,
    k.created_at,
    k.updated_at,
    k.redacted_at,
    COALESCE(mc.public_message_count, 0) AS public_message_count,
    COALESCE(mc.internal_message_count, 0) AS internal_message_count,
    COALESCE(mc.attachment_count, 0) AS attachment_count,
    mc.last_message_seq,
    lp.created_at AS last_public_message_at,
    lp.author_identity_id AS last_public_author_identity_id,
    lp.author_role AS last_public_author_role,
    (k.status <> 'closed' AND lp.seq IS NOT NULL
        AND lp.author_identity_id IS DISTINCT FROM k.requester_identity_id) AS requester_has_unread,
    b.application_id AS live_application_id,
    b.guild_id AS live_guild_id,
    b.channel_id AS live_channel_id
FROM support.support_tickets k
JOIN support.support_identities ri ON ri.id = k.requester_identity_id
LEFT JOIN support.support_identities ai0 ON ai0.id = k.assignee_identity_id
LEFT JOIN support.support_identities ai ON ai.id = COALESCE(ai0.merged_into, ai0.id)
LEFT JOIN support.support_identities ci ON ci.id = k.closed_by_identity_id
LEFT JOIN support.support_categories c ON c.tenant_id = k.tenant_id AND c.id = k.category_id
LEFT JOIN LATERAL (
    SELECT
        count(*) FILTER (WHERE m.visibility = 'public') AS public_message_count,
        count(*) FILTER (WHERE m.visibility = 'internal') AS internal_message_count,
        (SELECT count(*) FROM support.support_attachments a WHERE a.ticket_id = k.id AND a.deleted_at IS NULL) AS attachment_count,
        max(m.seq) AS last_message_seq
    FROM support.support_messages m
    WHERE m.ticket_id = k.id
) mc ON TRUE
LEFT JOIN LATERAL (
    -- The author resolved, so a merged requester's own last word doesn't read as a reply waiting for them.
    SELECT m.seq, m.created_at, COALESCE(la.merged_into, m.author_identity_id) AS author_identity_id, m.author_role
    FROM support.support_messages m
    LEFT JOIN support.support_identities la ON la.id = m.author_identity_id
    WHERE m.ticket_id = k.id AND m.visibility = 'public'
    ORDER BY m.seq DESC
    LIMIT 1
) lp ON TRUE
LEFT JOIN support.support_transport_bindings b ON b.ticket_id = k.id AND b.unbound_at IS NULL
WHERE k.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- One row per requester with tickets in the tenant: "a reply is waiting for you". No row = FALSE. (Scoped through
-- vw_support_tickets.)
CREATE OR REPLACE VIEW support.vw_support_requester_unread AS
SELECT
    v.tenant_id,
    v.requester_identity_id,
    bool_or(v.requester_has_unread) AS has_unread
FROM support.vw_support_tickets v
GROUP BY v.tenant_id, v.requester_identity_id;

CREATE OR REPLACE VIEW support.vw_support_ticket_messages AS
SELECT
    m.tenant_id,
    m.ticket_id,
    k.number,
    m.id AS message_id,
    m.seq,
    COALESCE(ai0.merged_into, m.author_identity_id) AS author_identity_id,
    ai.display_name AS author_display_name,
    COALESCE(ai.erased_at IS NOT NULL, FALSE) AS author_erased,
    m.author_role,
    m.visibility,
    m.staff_masked,
    m.is_assistant,
    m.content,
    m.origin,
    m.client_message_id,
    m.discord_message_id,
    m.created_at,
    m.redacted_at,
    (SELECT count(*) FROM support.support_attachments a WHERE a.message_id = m.id AND a.deleted_at IS NULL) AS attachment_count
FROM support.support_messages m
JOIN support.support_tickets k ON k.id = m.ticket_id
LEFT JOIN support.support_identities ai0 ON ai0.id = m.author_identity_id
LEFT JOIN support.support_identities ai ON ai.id = COALESCE(ai0.merged_into, ai0.id)
WHERE m.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_ticket_events AS
SELECT
    e.tenant_id,
    e.ticket_id,
    k.number,
    e.id AS event_id,
    e.kind,
    COALESCE(ai0.merged_into, e.actor_identity_id) AS actor_identity_id,
    ai.display_name AS actor_display_name,
    e.via_caller,
    e.from_value,
    e.to_value,
    e.note,
    e.audience,
    e.created_at
FROM support.support_ticket_events e
JOIN support.support_tickets k ON k.id = e.ticket_id
LEFT JOIN support.support_identities ai0 ON ai0.id = e.actor_identity_id
LEFT JOIN support.support_identities ai ON ai.id = COALESCE(ai0.merged_into, ai0.id)
WHERE e.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_ticket_refs AS
SELECT
    r.tenant_id,
    r.ticket_id,
    k.number,
    r.id AS ref_row_id,
    r.ref_kind,
    r.ref_id,
    r.ref_kind || ':' || r.ref_id AS ref,
    COALESCE(ri.merged_into, r.added_by_identity_id) AS added_by_identity_id,
    r.validated_at,
    r.created_at
FROM support.support_ticket_refs r
JOIN support.support_tickets k ON k.id = r.ticket_id
LEFT JOIN support.support_identities ri ON ri.id = r.added_by_identity_id
WHERE r.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- A file always read WITH its message: message_visibility is the file's audience.
CREATE OR REPLACE VIEW support.vw_support_attachments AS
SELECT
    a.tenant_id,
    a.ticket_id,
    k.number,
    a.id AS attachment_id,
    a.message_id,
    m.visibility AS message_visibility,
    m.author_role AS message_author_role,
    k.requester_identity_id,
    COALESCE(ui.merged_into, a.uploader_identity_id) AS uploader_identity_id,
    a.object_key,
    a.file_name,
    a.size_bytes,
    a.content_type,
    a.source,
    a.discord_attachment_id,
    a.sha256,
    a.created_at,
    a.deleted_at
FROM support.support_attachments a
JOIN support.support_messages m ON m.id = a.message_id
JOIN support.support_tickets k ON k.id = a.ticket_id
JOIN support.support_identities ui ON ui.id = a.uploader_identity_id
WHERE a.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_upload_records AS
SELECT
    u.tenant_id,
    u.id AS upload_id,
    u.ticket_id,
    k.number,
    u.uploader_identity_id,
    u.staging_key,
    u.file_name,
    u.content_type,
    u.ceiling_bytes,
    u.created_at,
    u.expires_at,
    u.consumed_at,
    u.attachment_id,
    (u.consumed_at IS NULL AND u.expires_at > NOW()) AS is_open
FROM support.support_upload_records u
LEFT JOIN support.support_tickets k ON k.id = u.ticket_id
WHERE u.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_transport_bindings AS
SELECT
    b.tenant_id,
    b.ticket_id,
    k.number,
    b.id AS binding_id,
    b.application_id,
    b.guild_id,
    b.channel_id,
    b.bound_at,
    b.unbound_at,
    b.unbound_reason,
    (b.unbound_at IS NULL) AS is_live
FROM support.support_transport_bindings b
JOIN support.support_tickets k ON k.id = b.ticket_id
WHERE b.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_delivery_owners AS
SELECT o.tenant_id, o.transport, o.application_id, o.created_at, o.updated_at
FROM support.support_delivery_owners o
WHERE o.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_deliveries AS
SELECT
    d.tenant_id,
    d.id AS delivery_id,
    d.ticket_id,
    k.number,
    d.message_id,
    d.owner_kind,
    d.owner_application_id,
    d.kind,
    d.payload,
    d.state,
    d.attempts,
    d.claimed_until,
    d.available_at,
    d.delivered_ref,
    d.last_error,
    d.idempotency_key,
    d.created_at,
    d.updated_at,
    d.recipient_identity_id,
    d.send_waiting_since,
    d.deferrals,
    d.send_wait,
    -- The order the rows were written (created_at ties within a transaction): "latest" and "earlier" read this.
    d.seq
FROM support.support_deliveries d
JOIN support.support_tickets k ON k.id = d.ticket_id
WHERE d.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_discord_settings AS
SELECT
    s.tenant_id,
    s.application_id,
    s.guild_id,
    s.ticket_channel_category_id,
    s.log_channel_id,
    s.admin_role_id,
    s.support_role_id,
    s.max_open_per_requester,
    s.welcome_message,
    s.created_at,
    s.updated_at
FROM support.support_discord_settings s
WHERE s.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_jobs AS
SELECT
    j.tenant_id,
    j.id AS job_id,
    j.kind,
    j.subject_identity_id,
    j.state,
    j.targets,
    j.attempts,
    j.last_error,
    j.requested_by_caller,
    j.created_at,
    j.updated_at,
    j.completed_at
FROM support.support_jobs j
WHERE j.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_legacy_map AS
SELECT
    l.tenant_id,
    l.source,
    l.legacy_kind,
    l.legacy_id,
    l.support_id,
    l.checkpoint_batch,
    l.created_at,
    l.updated_at
FROM support.support_legacy_map l
WHERE l.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- Today's vw_support_ticket_summary columns, for the tenant (the console header, the staff webhook, Today), with its
-- evident meaning kept where today's view never delivered it: resolved_today_count is the tickets resolved or closed
-- today. Today's counts closed_at for both, but resolving never sets closed_at, so a resolved ticket was never counted;
-- here a ticket counts when it is resolved or closed now and its status event to that status is from today (the
-- events are the record of each transition). "Today" is the UTC day.
CREATE OR REPLACE VIEW support.vw_support_ticket_summary AS
SELECT
    t.id AS tenant_id,
    t.key AS tenant_key,
    count(k.id) FILTER (WHERE k.status = 'open') AS open_count,
    count(k.id) FILTER (WHERE k.status = 'open' AND k.assignee_identity_id IS NULL) AS unassigned_count,
    count(k.id) FILTER (WHERE k.status = 'in_progress') AS in_progress_count,
    count(k.id) FILTER (WHERE k.status = 'waiting') AS waiting_count,
    count(k.id) FILTER (WHERE k.status IN ('open', 'in_progress') AND k.priority IN ('high', 'urgent')) AS high_priority_count,
    count(k.id) FILTER (WHERE k.status IN ('open', 'in_progress') AND k.updated_at < NOW() - INTERVAL '24 hours') AS stale_count,
    min(k.created_at) FILTER (WHERE k.status = 'open' AND k.assignee_identity_id IS NULL) AS oldest_unassigned_at,
    count(k.id) FILTER (WHERE k.status IN ('resolved', 'closed')
        AND EXISTS (SELECT 1 FROM support.support_ticket_events e
                    WHERE e.ticket_id = k.id AND e.kind = 'status' AND e.to_value = k.status
                      AND e.created_at >= (date_trunc('day', NOW() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC'))) AS resolved_today_count
FROM support.support_tenants t
LEFT JOIN support.support_tickets k
    ON k.tenant_id = t.id
   AND (k.status NOT IN ('resolved', 'closed')
        -- A status change bumps updated_at, so a ticket resolved or closed today was updated today.
        OR k.updated_at >= (date_trunc('day', NOW() AT TIME ZONE 'UTC') AT TIME ZONE 'UTC'))
WHERE t.id = NULLIF(current_setting('support.tenant_id', true), '')::uuid
GROUP BY t.id, t.key;

RESET ROLE;
RESET lock_timeout;

-- ============================================================================
-- grants
-- ============================================================================
-- ============================================================================
-- Support: what support_runtime may reach. The last part of the schema.
-- ============================================================================
-- support_runtime: USAGE on schema support (the tables above), EXECUTE on every support.fn_*, SELECT on every
-- support.vw_*, and nothing else: no table, no helper function, no sequence, nothing on `public`. Ownership of every
-- object is support_owner's, so the fn_* (SECURITY DEFINER) and the vw_* (definer-rights views) are its only way in.
--
-- Additive and change-only, never revoke-then-grant: the replay runs while the service is serving, and a revoke followed
-- by a grant would refuse its calls in between. A privilege already right costs a catalog read.
--
-- A login that is a superuser is beyond any REVOKE here; the service's own login should be a plain role granted support_runtime.
-- ============================================================================

-- GRANT / REVOKE on a relation waits behind a long read like the views do.
SET lock_timeout = '10s';

DO $$
DECLARE
    r RECORD;
BEGIN
    -- Tables and sequences: nobody but the owner.
    FOR r IN
        SELECT c.oid, c.relkind, c.relacl, format('%I.%I', n.nspname, c.relname) AS name
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'support' AND c.relkind IN ('r', 'p', 'S')
    LOOP
        IF r.relacl IS NOT NULL AND EXISTS (SELECT 1 FROM aclexplode(r.relacl) a
                   WHERE a.grantee = 0 OR a.grantee = 'support_runtime'::regrole::oid) THEN
            IF r.relkind = 'S' THEN
                EXECUTE format('REVOKE ALL ON SEQUENCE %s FROM PUBLIC, support_runtime', r.name);
            ELSE
                EXECUTE format('REVOKE ALL ON TABLE %s FROM PUBLIC, support_runtime', r.name);
            END IF;
        END IF;
    END LOOP;

    -- Views: SELECT for the runtime, only that, and only on vw_*. Several vw_* are single-table views PostgreSQL makes
    -- auto-updatable, run with support_owner's rights: a write privilege on one (granted by hand, or left by an older
    -- tree) would be a write path past every fn_*, so any privilege but SELECT is taken back. This DO block is one
    -- statement, so the REVOKE ALL + GRANT SELECT below is never visible half-done to a serving session.
    FOR r IN
        SELECT c.oid, c.relname, c.relacl, format('%I.%I', n.nspname, c.relname) AS name
        FROM pg_class c
        JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = 'support' AND c.relkind IN ('v', 'm')
    LOOP
        IF r.relacl IS NOT NULL AND EXISTS (SELECT 1 FROM aclexplode(r.relacl) a
                   WHERE a.grantee = 'support_runtime'::regrole::oid
                     AND (a.privilege_type <> 'SELECT' OR r.relname NOT LIKE 'vw\_%' OR a.is_grantable)) THEN
            EXECUTE format('REVOKE ALL ON %s FROM support_runtime', r.name);
        END IF;
        IF r.relname LIKE 'vw\_%' AND NOT has_table_privilege('support_runtime', r.oid, 'SELECT') THEN
            EXECUTE format('GRANT SELECT ON %s TO support_runtime', r.name);
        END IF;
        IF r.relacl IS NOT NULL AND EXISTS (SELECT 1 FROM aclexplode(r.relacl) a
                   WHERE a.grantee = 0) THEN
            EXECUTE format('REVOKE ALL ON %s FROM PUBLIC', r.name);
        END IF;
    END LOOP;

    -- Functions: never PUBLIC; EXECUTE for the runtime on fn_* only (helpers and trigger functions stay the owner's).
    FOR r IN
        SELECT p.oid, p.proname, format('%I.%I(%s)', n.nspname, p.proname, pg_get_function_identity_arguments(p.oid)) AS sig
        FROM pg_proc p
        JOIN pg_namespace n ON n.oid = p.pronamespace
        WHERE n.nspname = 'support' AND p.prokind = 'f'
    LOOP
        IF EXISTS (SELECT 1 FROM aclexplode(COALESCE((SELECT proacl FROM pg_proc WHERE oid = r.oid), acldefault('f', (SELECT proowner FROM pg_proc WHERE oid = r.oid)))) a
                   WHERE a.grantee = 0) THEN
            EXECUTE format('REVOKE EXECUTE ON FUNCTION %s FROM PUBLIC', r.sig);
        END IF;
        IF r.proname LIKE 'fn\_%' THEN
            IF NOT has_function_privilege('support_runtime', r.oid, 'EXECUTE') THEN
                EXECUTE format('GRANT EXECUTE ON FUNCTION %s TO support_runtime', r.sig);
            END IF;
        ELSIF has_function_privilege('support_runtime', r.oid, 'EXECUTE') THEN
            EXECUTE format('REVOKE EXECUTE ON FUNCTION %s FROM support_runtime', r.sig);
        END IF;
    END LOOP;
END $$;
RESET lock_timeout;
