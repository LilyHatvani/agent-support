-- ============================================================================
-- 0005: requests (docs/ROADMAP.md AS4b): bug reports, feature requests and feedback, beside tickets. A request is a
-- record of product work, not a conversation: a conversation with a reporter is a ticket the request links ("ask the
-- reporter"). Generic in the engine: the kinds are the tenant's list (three defaults), and nothing here names a host.
--
--   support_request_kind_defaults  the three kinds every tenant starts with: bug (the bug form), feature_request, feedback
--   support_request_kinds          a tenant's own kinds, and its changes to a default (same key: label, off, order)
--   support_request_counters       each tenant's next request number (its own sequence, apart from tickets)
--   support_requests               one per request: kind, staff's working title, status, priority, area, assignee,
--                                  duplicate_of (a merge), the reporter-facing resolution note, the shipped reference
--   support_request_filings        one per filing: who reported it and exactly what THEY wrote (title, summary, the bug
--                                  fields). A merge moves filings to the request that stays, never drops one, so every
--                                  reporter keeps following it; origin_request_id never moves (an old link still finds it)
--   support_request_files          a filing's files, sealed from the person's uploads (t/{tenant}/f/{filing}/{random})
--   support_request_events         append-only: the reporter's timeline (filed, status, shipped, a merge of theirs) and
--                                  the staff's audit (every kind, the staff note, the actor, what a revert needs)
--   support_request_links          the tickets a request opened to ask its reporter
--
-- Privacy across a merge lives in the reads: a reporter reads their own filings only (their title, summary, bug fields
-- and files), the request's status and reporter-facing notes, never a co-reporter's words, a staff note or an actor
-- (vw_support_request_reporter_events has no such column). Another tenant's request is the uniform not-found, and every
-- child row carries its tenant in a composite key, so no write can cross tenants.
--
-- Every staff change is an event with a one-click reverse (fn_support_revert_request_event): a status, the triage
-- fields, a merge, a shipped mark. A revert is a new event; nothing updates or deletes an event, except erasure turning
-- an erased person's note into the erasure text (the ticket events' rule). Asking the reporter sends a message: it can
-- be followed up or the ticket closed, never unread.
--
-- The engine's rules hold: every object is support_owner's, support_runtime reaches the tables only through
-- support.fn_* (SECURITY DEFINER, search_path pinned) and support.vw_* (tenant-scoped by support.tenant_id), and a
-- refusal is SQLSTATE 'SU' + the HTTP status with a stable code (support_refuse). No existing function is replaced.
-- ============================================================================

SET ROLE support_owner;

-- ----------------------------------------------------------------------------
-- Kinds
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_request_kind_defaults (
    kind            TEXT        PRIMARY KEY,
    label           TEXT        NOT NULL,
    description     TEXT        NULL,
    form            TEXT        NOT NULL,
    sort_order      INTEGER     NOT NULL,
    CONSTRAINT support_request_kind_defaults_form_check CHECK (form IN ('bug', 'plain'))
);

INSERT INTO support.support_request_kind_defaults (kind, label, description, form, sort_order) VALUES
    ('bug', 'Bug report', 'Something doesn''t work the way it should.', 'bug', 10),
    ('feature_request', 'Feature request', 'Something you''d like it to do.', 'plain', 20),
    ('feedback', 'Feedback', 'What you think of it, good or bad.', 'plain', 30)
ON CONFLICT (kind) DO NOTHING;

CREATE TABLE IF NOT EXISTS support.support_request_kinds (
    tenant_id       UUID        NOT NULL REFERENCES support.support_tenants (id),
    kind            TEXT        NOT NULL,
    label           TEXT        NOT NULL,
    description     TEXT        NULL,
    form            TEXT        NOT NULL DEFAULT 'plain',
    is_active       BOOLEAN     NOT NULL DEFAULT TRUE,
    sort_order      INTEGER     NOT NULL DEFAULT 100,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (tenant_id, kind),
    CONSTRAINT support_request_kinds_kind_format CHECK (kind ~ '^[a-z][a-z0-9_]{0,31}$'),
    CONSTRAINT support_request_kinds_label_length CHECK (char_length(btrim(label)) BETWEEN 1 AND 60),
    CONSTRAINT support_request_kinds_description_length CHECK (description IS NULL OR char_length(description) <= 300),
    CONSTRAINT support_request_kinds_form_check CHECK (form IN ('bug', 'plain'))
);

COMMENT ON TABLE support.support_request_kinds IS
    'A tenant''s request kinds: its own, and its changes to a default (the same key). vw_support_request_kinds is the list.';

CREATE TABLE IF NOT EXISTS support.support_request_counters (
    tenant_id       UUID        PRIMARY KEY REFERENCES support.support_tenants (id),
    next_number     BIGINT      NOT NULL DEFAULT 1,
    CONSTRAINT support_request_counters_positive CHECK (next_number >= 1)
);

-- ----------------------------------------------------------------------------
-- Requests
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_requests (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL REFERENCES support.support_tenants (id),
    number                  BIGINT      NOT NULL,
    kind                    TEXT        NOT NULL,
    -- Staff's working title: the first filing's title until staff change it. Reporters never read it (their own
    -- filing's title is theirs).
    title                   TEXT        NOT NULL,
    status                  TEXT        NOT NULL DEFAULT 'new',
    priority                TEXT        NOT NULL DEFAULT 'normal',
    area                    TEXT        NULL,
    assignee_identity_id    UUID        NULL REFERENCES support.support_identities (id),
    duplicate_of_id         UUID        NULL,
    -- Reporter-facing: why it was declined, or what shipped.
    resolution_note         TEXT        NULL,
    -- What shipped it: the community's own reference (a version, a release, a link).
    shipped_ref             TEXT        NULL,
    status_changed_at       TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_requests_tenant_number_unique UNIQUE (tenant_id, number),
    CONSTRAINT support_requests_tenant_id_unique UNIQUE (tenant_id, id),
    CONSTRAINT support_requests_duplicate_fk FOREIGN KEY (tenant_id, duplicate_of_id)
        REFERENCES support.support_requests (tenant_id, id),
    CONSTRAINT support_requests_number_positive CHECK (number > 0),
    CONSTRAINT support_requests_kind_format CHECK (kind ~ '^[a-z][a-z0-9_]{0,31}$'),
    CONSTRAINT support_requests_title_length CHECK (char_length(btrim(title)) BETWEEN 1 AND 300),
    CONSTRAINT support_requests_status_check CHECK (status IN
        ('new', 'needs_info', 'accepted', 'planned', 'in_progress', 'done', 'declined', 'duplicate')),
    CONSTRAINT support_requests_priority_check CHECK (priority IN ('low', 'normal', 'high', 'urgent')),
    CONSTRAINT support_requests_area_length CHECK (area IS NULL OR char_length(area) BETWEEN 1 AND 120),
    CONSTRAINT support_requests_resolution_length CHECK (resolution_note IS NULL OR char_length(resolution_note) <= 2000),
    CONSTRAINT support_requests_shipped_ref_shape CHECK (
        shipped_ref IS NULL OR (char_length(shipped_ref) BETWEEN 1 AND 200 AND shipped_ref !~ '[[:cntrl:]]')),
    -- duplicate only through a merge, and then duplicate_of names the request that stays.
    CONSTRAINT support_requests_duplicate_shape CHECK ((status = 'duplicate') = (duplicate_of_id IS NOT NULL)),
    CONSTRAINT support_requests_not_self_duplicate CHECK (duplicate_of_id IS DISTINCT FROM id)
);

COMMENT ON TABLE support.support_requests IS
    'A request (bug report, feature request, feedback, or a kind the tenant added), numbered per tenant apart from tickets.';

SELECT support.support_ensure('ix_support_requests_queue',
    'CREATE INDEX ix_support_requests_queue ON support.support_requests (tenant_id, status, kind, created_at DESC)');
SELECT support.support_ensure('ix_support_requests_duplicate_of',
    'CREATE INDEX ix_support_requests_duplicate_of ON support.support_requests (duplicate_of_id) WHERE duplicate_of_id IS NOT NULL');
SELECT support.support_ensure('ix_support_requests_assignee',
    'CREATE INDEX ix_support_requests_assignee ON support.support_requests (assignee_identity_id) WHERE assignee_identity_id IS NOT NULL');

-- What a request is never changes: its tenant and its number.
CREATE OR REPLACE FUNCTION support.tg_support_requests_guard()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF NEW.tenant_id <> OLD.tenant_id OR NEW.number <> OLD.number OR NEW.created_at <> OLD.created_at THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'request_immutable_column',
            DETAIL = 'tenant_id, number and created_at never change.';
    END IF;
    RETURN NEW;
END;
$$;

SELECT support.support_ensure_trigger('support_requests', 'trg_support_requests_guard',
    'CREATE TRIGGER trg_support_requests_guard BEFORE UPDATE ON support.support_requests '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_requests_guard()');

-- ----------------------------------------------------------------------------
-- Filings: who reported it, and what they wrote
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_request_filings (
    id                      UUID        PRIMARY KEY,
    tenant_id               UUID        NOT NULL,
    -- Where it lives now: a merge moves it to the request that stays.
    request_id              UUID        NOT NULL,
    -- Where it was filed: never changes, so a link to a request merged away still finds its reporter's filing.
    origin_request_id       UUID        NOT NULL,
    reporter_identity_id    UUID        NOT NULL REFERENCES support.support_identities (id),
    -- The door it came through: the console (web), the community's bot (discord), an agent's tool (agent).
    source                  TEXT        NOT NULL,
    title                   TEXT        NOT NULL,
    summary                 TEXT        NULL,
    -- The bug form's fields (a kind whose form is 'bug'); NULL otherwise.
    affected_area           TEXT        NULL,
    expected_result         TEXT        NULL,
    actual_result           TEXT        NULL,
    steps                   TEXT        NULL,
    environment             TEXT        NULL,
    frequency               TEXT        NULL,
    -- The reporter's create key: the same key yields the same filing.
    client_request_id       TEXT        NULL,
    filed_at                TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    -- The reporter was erased: their words are gone.
    redacted_at             TIMESTAMPTZ NULL,
    CONSTRAINT support_request_filings_tenant_id_unique UNIQUE (tenant_id, id),
    CONSTRAINT support_request_filings_request_fk FOREIGN KEY (tenant_id, request_id)
        REFERENCES support.support_requests (tenant_id, id),
    CONSTRAINT support_request_filings_origin_fk FOREIGN KEY (tenant_id, origin_request_id)
        REFERENCES support.support_requests (tenant_id, id),
    CONSTRAINT support_request_filings_source_check CHECK (source IN ('web', 'discord', 'agent')),
    CONSTRAINT support_request_filings_title_length CHECK (char_length(btrim(title)) BETWEEN 1 AND 300),
    CONSTRAINT support_request_filings_summary_length CHECK (summary IS NULL OR char_length(summary) <= 20000),
    CONSTRAINT support_request_filings_area_length CHECK (affected_area IS NULL OR char_length(affected_area) <= 120),
    CONSTRAINT support_request_filings_expected_length CHECK (expected_result IS NULL OR char_length(expected_result) <= 5000),
    CONSTRAINT support_request_filings_actual_length CHECK (actual_result IS NULL OR char_length(actual_result) <= 5000),
    CONSTRAINT support_request_filings_steps_length CHECK (steps IS NULL OR char_length(steps) <= 5000),
    CONSTRAINT support_request_filings_environment_length CHECK (environment IS NULL OR char_length(environment) <= 300),
    CONSTRAINT support_request_filings_frequency_length CHECK (frequency IS NULL OR char_length(frequency) <= 120),
    CONSTRAINT support_request_filings_client_request_length CHECK (
        client_request_id IS NULL OR char_length(client_request_id) BETWEEN 1 AND 128),
    -- A redacted filing keeps nothing of its words.
    CONSTRAINT support_request_filings_redacted_shape CHECK (redacted_at IS NULL OR (
        summary IS NULL AND affected_area IS NULL AND expected_result IS NULL AND actual_result IS NULL AND steps IS NULL
        AND environment IS NULL AND frequency IS NULL AND client_request_id IS NULL))
);

COMMENT ON TABLE support.support_request_filings IS
    'One filing of a request: its reporter and what they wrote. A merge moves it (request_id), never drops it; origin_request_id stays.';

SELECT support.support_ensure('ux_support_request_filings_client_request',
    'CREATE UNIQUE INDEX ux_support_request_filings_client_request ON support.support_request_filings '
    || '(tenant_id, reporter_identity_id, client_request_id) WHERE client_request_id IS NOT NULL');
SELECT support.support_ensure('ix_support_request_filings_request',
    'CREATE INDEX ix_support_request_filings_request ON support.support_request_filings (request_id, filed_at)');
SELECT support.support_ensure('ix_support_request_filings_origin',
    'CREATE INDEX ix_support_request_filings_origin ON support.support_request_filings (origin_request_id)');
SELECT support.support_ensure('ix_support_request_filings_reporter',
    'CREATE INDEX ix_support_request_filings_reporter ON support.support_request_filings (tenant_id, reporter_identity_id, filed_at DESC)');

-- Who filed what, where and when never changes; the words change only to nothing (erasure).
CREATE OR REPLACE FUNCTION support.tg_support_request_filings_guard()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF NEW.id <> OLD.id OR NEW.tenant_id <> OLD.tenant_id OR NEW.origin_request_id <> OLD.origin_request_id
       OR NEW.reporter_identity_id <> OLD.reporter_identity_id OR NEW.source <> OLD.source OR NEW.filed_at <> OLD.filed_at THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'filing_immutable_column',
            DETAIL = 'A filing''s tenant, origin, reporter, source and time never change.';
    END IF;
    IF OLD.redacted_at IS NOT NULL AND NEW.redacted_at IS NULL THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'filing_redaction_is_permanent';
    END IF;
    IF NEW.redacted_at IS NULL AND (NEW.title, NEW.summary, NEW.affected_area, NEW.expected_result, NEW.actual_result,
            NEW.steps, NEW.environment, NEW.frequency, NEW.client_request_id)
        IS DISTINCT FROM (OLD.title, OLD.summary, OLD.affected_area, OLD.expected_result, OLD.actual_result,
            OLD.steps, OLD.environment, OLD.frequency, OLD.client_request_id) THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'filing_words_immutable',
            DETAIL = 'What a reporter filed changes only by erasure.';
    END IF;
    RETURN NEW;
END;
$$;

SELECT support.support_ensure_trigger('support_request_filings', 'trg_support_request_filings_guard',
    'CREATE TRIGGER trg_support_request_filings_guard BEFORE UPDATE ON support.support_request_filings '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_request_filings_guard()');

-- ----------------------------------------------------------------------------
-- Files: a filing's attachments
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_request_files (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL,
    filing_id               UUID        NOT NULL,
    uploader_identity_id    UUID        NOT NULL REFERENCES support.support_identities (id),
    object_key              TEXT        NOT NULL,
    file_name               TEXT        NOT NULL,
    size_bytes              BIGINT      NOT NULL,
    content_type            TEXT        NOT NULL,
    sha256                  TEXT        NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_request_files_filing_fk FOREIGN KEY (tenant_id, filing_id)
        REFERENCES support.support_request_filings (tenant_id, id),
    CONSTRAINT support_request_files_object_key_unique UNIQUE (tenant_id, object_key),
    -- t/{tenantId}/f/{filingId}/{random}: no file name and no identity in a key.
    CONSTRAINT support_request_files_object_key_shape CHECK (
        object_key ~ ('^t/' || tenant_id::text || '/f/' || filing_id::text || '/[A-Za-z0-9_-]{16,64}$')),
    CONSTRAINT support_request_files_file_name_length CHECK (char_length(file_name) BETWEEN 1 AND 255),
    CONSTRAINT support_request_files_size_positive CHECK (size_bytes > 0),
    CONSTRAINT support_request_files_content_type_length CHECK (char_length(content_type) BETWEEN 1 AND 100),
    CONSTRAINT support_request_files_sha256_format CHECK (sha256 ~ '^[0-9a-f]{64}$')
);

COMMENT ON TABLE support.support_request_files IS
    'A filing''s sealed files: its reporter and staff read them, nobody else (not a co-reporter after a merge).';

SELECT support.support_ensure('ix_support_request_files_filing',
    'CREATE INDEX ix_support_request_files_filing ON support.support_request_files (filing_id)');
SELECT support.support_ensure('ix_support_request_files_uploader',
    'CREATE INDEX ix_support_request_files_uploader ON support.support_request_files (uploader_identity_id)');

-- ----------------------------------------------------------------------------
-- Events: append-only
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_request_events (
    id                  BIGINT      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tenant_id           UUID        NOT NULL,
    request_id          UUID        NOT NULL,
    kind                TEXT        NOT NULL,
    actor_identity_id   UUID        NULL REFERENCES support.support_identities (id),
    via_caller          TEXT        NULL,
    from_status         TEXT        NULL,
    to_status           TEXT        NULL,
    -- Reporter-visible text (the timeline shows it to every reporter of the request).
    note                TEXT        NULL,
    -- Staff-only text. Never shown to a reporter.
    staff_note          TEXT        NULL,
    -- What it points at: request:<number>, ticket:<number>, or the shipped reference.
    ref                 TEXT        NULL,
    -- The filing it is about (filed, asked_reporter).
    filing_id           UUID        NULL,
    -- What a revert needs: the fields before and after, the filings a merge moved, the previous status.
    detail              JSONB       NOT NULL DEFAULT '{}'::jsonb,
    -- A revert names the event it reverses; an event is reversed at most once.
    reverts_event_id    BIGINT      NULL REFERENCES support.support_request_events (id),
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_request_events_request_fk FOREIGN KEY (tenant_id, request_id)
        REFERENCES support.support_requests (tenant_id, id),
    CONSTRAINT support_request_events_kind_check CHECK (kind IN (
        'filed', 'status', 'fields', 'merged_into', 'merged_in', 'unmerged', 'shipped', 'asked_reporter')),
    CONSTRAINT support_request_events_status_check CHECK (kind <> 'status' OR to_status IS NOT NULL),
    CONSTRAINT support_request_events_note_length CHECK (note IS NULL OR char_length(note) <= 2000),
    CONSTRAINT support_request_events_staff_note_length CHECK (staff_note IS NULL OR char_length(staff_note) <= 2000),
    CONSTRAINT support_request_events_via_caller_format CHECK (via_caller IS NULL OR via_caller ~ '^[a-z][a-z0-9-]{0,63}$')
);

COMMENT ON TABLE support.support_request_events IS
    'Append-only request history: the reporters'' timeline (note) and the staff audit (staff_note, actor, detail). Only erasure may change a row, and only its notes, to the erasure text.';

SELECT support.support_ensure('ix_support_request_events_request',
    'CREATE INDEX ix_support_request_events_request ON support.support_request_events (request_id, id)');
SELECT support.support_ensure('ix_support_request_events_actor',
    'CREATE INDEX ix_support_request_events_actor ON support.support_request_events (actor_identity_id) WHERE actor_identity_id IS NOT NULL');
SELECT support.support_ensure('ux_support_request_events_reverts',
    'CREATE UNIQUE INDEX ux_support_request_events_reverts ON support.support_request_events (reverts_event_id) '
    || 'WHERE reverts_event_id IS NOT NULL');

-- Erasure's rewrite of a fields event's detail: the same keys, each value the same or the erasure text (an erased
-- person's words a title or an area carried), and nothing else of the detail changed.
CREATE OR REPLACE FUNCTION support.support_request_detail_redaction(p_old JSONB, p_new JSONB)
RETURNS BOOLEAN
LANGUAGE sql
IMMUTABLE
SET search_path = support, pg_temp
AS $$
    SELECT (p_old - 'before' - 'after') = (p_new - 'before' - 'after')
       AND jsonb_typeof(COALESCE(p_old -> 'before', '{}'::jsonb)) = 'object' AND jsonb_typeof(COALESCE(p_new -> 'before', '{}'::jsonb)) = 'object'
       AND jsonb_typeof(COALESCE(p_old -> 'after', '{}'::jsonb)) = 'object' AND jsonb_typeof(COALESCE(p_new -> 'after', '{}'::jsonb)) = 'object'
       AND NOT EXISTS (
           SELECT 1
           FROM (VALUES ('before'), ('after')) side(name)
           CROSS JOIN LATERAL (
               SELECT k FROM jsonb_object_keys(COALESCE(p_old -> side.name, '{}'::jsonb)) k
               UNION
               SELECT k FROM jsonb_object_keys(COALESCE(p_new -> side.name, '{}'::jsonb)) k) keys
           WHERE NOT (COALESCE(p_old -> side.name, '{}'::jsonb) ? keys.k AND COALESCE(p_new -> side.name, '{}'::jsonb) ? keys.k)
              OR ((p_new -> side.name -> keys.k) IS DISTINCT FROM (p_old -> side.name -> keys.k)
                  AND (p_new -> side.name -> keys.k) IS DISTINCT FROM to_jsonb('[removed - account removed]'::text)));
$$;

-- The same rewrite, made: every string value under before / after that is one of p_words becomes the erasure text.
CREATE OR REPLACE FUNCTION support.support_request_detail_scrub(p_detail JSONB, p_words TEXT[])
RETURNS JSONB
LANGUAGE sql
IMMUTABLE
SET search_path = support, pg_temp
AS $$
    SELECT p_detail
        || CASE WHEN jsonb_typeof(p_detail -> 'before') = 'object' THEN jsonb_build_object('before', COALESCE((
               SELECT jsonb_object_agg(e.key, CASE WHEN jsonb_typeof(e.value) = 'string' AND (e.value #>> '{}') = ANY (p_words)
                                                   THEN to_jsonb('[removed - account removed]'::text) ELSE e.value END)
               FROM jsonb_each(p_detail -> 'before') e), '{}'::jsonb)) ELSE '{}'::jsonb END
        || CASE WHEN jsonb_typeof(p_detail -> 'after') = 'object' THEN jsonb_build_object('after', COALESCE((
               SELECT jsonb_object_agg(e.key, CASE WHEN jsonb_typeof(e.value) = 'string' AND (e.value #>> '{}') = ANY (p_words)
                                                   THEN to_jsonb('[removed - account removed]'::text) ELSE e.value END)
               FROM jsonb_each(p_detail -> 'after') e), '{}'::jsonb)) ELSE '{}'::jsonb END;
$$;

-- The append-only guard, the ticket events' rule: an UPDATE only when nothing but the notes change, each to NULL or the
-- erasure text (an erased person's note), or a fields event's detail loses an erased person's words to the erasure text
-- (support_request_detail_redaction); never a DELETE, never a TRUNCATE.
CREATE OR REPLACE FUNCTION support.tg_support_request_events_append_only()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF (NEW.id, NEW.tenant_id, NEW.request_id, NEW.kind, NEW.actor_identity_id, NEW.via_caller, NEW.from_status,
            NEW.to_status, NEW.ref, NEW.filing_id, NEW.reverts_event_id, NEW.created_at)
           IS NOT DISTINCT FROM
           (OLD.id, OLD.tenant_id, OLD.request_id, OLD.kind, OLD.actor_identity_id, OLD.via_caller, OLD.from_status,
            OLD.to_status, OLD.ref, OLD.filing_id, OLD.reverts_event_id, OLD.created_at)
           AND (NEW.detail = OLD.detail OR (OLD.kind = 'fields' AND support_request_detail_redaction(OLD.detail, NEW.detail)))
           AND (NEW.note IS NULL OR NEW.note = '[note deleted - account removed]' OR NEW.note IS NOT DISTINCT FROM OLD.note)
           AND (NEW.staff_note IS NULL OR NEW.staff_note = '[note deleted - account removed]' OR NEW.staff_note IS NOT DISTINCT FROM OLD.staff_note) THEN
            RETURN NEW;
        END IF;
    END IF;
    RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'events_append_only',
        DETAIL = 'support_request_events rows are never changed or deleted, except erasure redacting a note or an erased person''s words.';
END;
$$;

SELECT support.support_ensure_trigger('support_request_events', 'trg_support_request_events_append_only',
    'CREATE TRIGGER trg_support_request_events_append_only BEFORE UPDATE OR DELETE ON support.support_request_events '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_request_events_append_only()');
SELECT support.support_ensure_trigger('support_request_events', 'trg_support_request_events_no_truncate',
    'CREATE TRIGGER trg_support_request_events_no_truncate BEFORE TRUNCATE ON support.support_request_events '
    || 'FOR EACH STATEMENT EXECUTE FUNCTION support.tg_support_request_events_append_only()');

-- ----------------------------------------------------------------------------
-- Links: the tickets a request opened to ask its reporter
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_request_links (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL,
    request_id              UUID        NOT NULL,
    ticket_id               UUID        NOT NULL,
    -- The filing whose reporter was asked.
    filing_id               UUID        NOT NULL,
    purpose                 TEXT        NOT NULL DEFAULT 'ask_reporter',
    idempotency_key         TEXT        NOT NULL,
    created_by_identity_id  UUID        NULL REFERENCES support.support_identities (id),
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_request_links_request_fk FOREIGN KEY (tenant_id, request_id)
        REFERENCES support.support_requests (tenant_id, id),
    CONSTRAINT support_request_links_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id),
    CONSTRAINT support_request_links_filing_fk FOREIGN KEY (tenant_id, filing_id)
        REFERENCES support.support_request_filings (tenant_id, id),
    CONSTRAINT support_request_links_unique UNIQUE (tenant_id, request_id, ticket_id),
    CONSTRAINT support_request_links_key_unique UNIQUE (tenant_id, idempotency_key),
    CONSTRAINT support_request_links_purpose_check CHECK (purpose IN ('ask_reporter')),
    CONSTRAINT support_request_links_key_length CHECK (char_length(idempotency_key) BETWEEN 1 AND 128)
);

SELECT support.support_ensure('ix_support_request_links_request',
    'CREATE INDEX ix_support_request_links_request ON support.support_request_links (request_id, created_at)');
SELECT support.support_ensure('ix_support_request_links_ticket',
    'CREATE INDEX ix_support_request_links_ticket ON support.support_request_links (ticket_id)');

-- ----------------------------------------------------------------------------
-- Helpers (not fn_*: never granted to support_runtime)
-- ----------------------------------------------------------------------------

-- The tenant's kind (its own row, else the default), or no row.
CREATE OR REPLACE FUNCTION support.support_request_kind(p_tenant_id UUID, p_kind TEXT)
RETURNS TABLE (kind TEXT, label TEXT, form TEXT, is_active BOOLEAN)
LANGUAGE sql
STABLE
SET search_path = support, pg_temp
AS $$
    SELECT k.kind, k.label, k.form, k.is_active FROM support_request_kinds k WHERE k.tenant_id = p_tenant_id AND k.kind = p_kind
    UNION ALL
    SELECT d.kind, d.label, d.form, TRUE FROM support_request_kind_defaults d
    WHERE d.kind = p_kind AND NOT EXISTS (SELECT 1 FROM support_request_kinds k WHERE k.tenant_id = p_tenant_id AND k.kind = p_kind);
$$;

-- The request (tenant, number), row-locked for the write that follows. Another tenant's number is the uniform not-found.
CREATE OR REPLACE FUNCTION support.support_request_for_update(p_tenant_id UUID, p_number BIGINT)
RETURNS support.support_requests
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_r support_requests;
BEGIN
    SELECT * INTO v_r FROM support_requests r WHERE r.tenant_id = p_tenant_id AND r.number = p_number FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'request_not_found');
    END IF;
    RETURN v_r;
END;
$$;

-- A change to a request that was merged away is refused, naming the request it lives on now.
CREATE OR REPLACE FUNCTION support.support_request_not_merged(p_r support.support_requests)
RETURNS VOID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF p_r.status = 'duplicate' THEN
        PERFORM support_refuse(409, 'request_merged',
            'Merged into request #' || (SELECT d.number FROM support_requests d WHERE d.id = p_r.duplicate_of_id) || '; change that one.');
    END IF;
END;
$$;

CREATE OR REPLACE FUNCTION support.support_request_event(
    p_tenant_id UUID, p_request_id UUID, p_kind TEXT, p_actor UUID, p_via_caller TEXT,
    p_from TEXT DEFAULT NULL, p_to TEXT DEFAULT NULL, p_note TEXT DEFAULT NULL, p_staff_note TEXT DEFAULT NULL,
    p_ref TEXT DEFAULT NULL, p_filing_id UUID DEFAULT NULL, p_detail JSONB DEFAULT '{}'::jsonb, p_reverts BIGINT DEFAULT NULL)
RETURNS BIGINT
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_id BIGINT;
BEGIN
    BEGIN
        INSERT INTO support_request_events (tenant_id, request_id, kind, actor_identity_id, via_caller, from_status, to_status,
                                            note, staff_note, ref, filing_id, detail, reverts_event_id)
        VALUES (p_tenant_id, p_request_id, p_kind, p_actor, p_via_caller, p_from, p_to,
                NULLIF(btrim(p_note), ''), NULLIF(btrim(p_staff_note), ''), p_ref, p_filing_id, COALESCE(p_detail, '{}'::jsonb), p_reverts)
        RETURNING id INTO v_id;
    EXCEPTION
        WHEN unique_violation THEN PERFORM support_refuse(409, 'already_reverted');
        WHEN check_violation THEN PERFORM support_refuse(422, 'note_invalid');
    END;
    RETURN v_id;
END;
$$;

-- An optional text: NULL stays NULL, blank becomes NULL, a value over p_max is refused with p_code.
CREATE OR REPLACE FUNCTION support.support_request_text(p_value TEXT, p_max INTEGER, p_code TEXT)
RETURNS TEXT
LANGUAGE plpgsql
IMMUTABLE
SET search_path = support, pg_temp
AS $$
DECLARE
    v TEXT := NULLIF(btrim(p_value), '');
BEGIN
    IF v IS NOT NULL AND char_length(v) > p_max THEN
        PERFORM support_refuse(422, p_code);
    END IF;
    RETURN v;
END;
$$;

-- ----------------------------------------------------------------------------
-- Filing
-- ----------------------------------------------------------------------------

-- Files a request: a new request (the tenant's next request number), its first filing (what the reporter wrote,
-- p_filing_id chosen by the caller, whose files' keys name it) and its 'filed' event. The same (reporter,
-- p_client_request_id) returns the existing filing with created = FALSE and changes nothing.
--   p_bug: {"affectedArea", "expectedResult", "actualResult", "steps", "environment", "frequency"} (strings), for a kind
--     whose form is 'bug'; any of them on another kind is SU422 request_fields_invalid.
--   p_files: [{"uploadId", "objectKey", "sizeBytes", "sha256"}], each a sealed copy of one of the reporter's open,
--     ticketless upload records (fn_support_add_message's rule); the record is used up (deleted) here, its file name
--     and content type kept on the file.
CREATE OR REPLACE FUNCTION support.fn_support_file_request(
    p_tenant_id             UUID,
    p_reporter_identity_id  UUID,
    p_filing_id             UUID,
    p_kind                  TEXT,
    p_title                 TEXT,
    p_summary               TEXT    DEFAULT NULL,
    p_bug                   JSONB   DEFAULT NULL,
    p_source                TEXT    DEFAULT 'web',
    p_client_request_id     TEXT    DEFAULT NULL,
    p_files                 JSONB   DEFAULT '[]'::jsonb,
    p_via_caller            TEXT    DEFAULT NULL
)
RETURNS TABLE (request_id UUID, number BIGINT, filing_id UUID, created BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t         support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_kind      RECORD;
    v_title     TEXT := btrim(COALESCE(p_title, ''));
    v_summary   TEXT := support_request_text(p_summary, 20000, 'request_summary_invalid');
    v_existing  support_request_filings;
    v_number    BIGINT;
    v_rid       UUID;
    v_file      JSONB;
    v_rec       support_upload_records;
    v_upload_id UUID;
    v_size      BIGINT;
    v_count     INTEGER := 0;
    v_area      TEXT;
BEGIN
    PERFORM support_require_identity(v_t, p_reporter_identity_id);
    IF p_filing_id IS NULL THEN
        PERFORM support_refuse(422, 'filing_id_required');
    END IF;
    IF p_source IS NULL OR p_source NOT IN ('web', 'discord', 'agent') THEN
        PERFORM support_refuse(422, 'source_invalid');
    END IF;
    IF char_length(v_title) NOT BETWEEN 1 AND 300 THEN
        PERFORM support_refuse(422, 'request_title_invalid');
    END IF;
    IF p_client_request_id IS NOT NULL AND char_length(p_client_request_id) NOT BETWEEN 1 AND 128 THEN
        PERFORM support_refuse(422, 'client_request_id_invalid');
    END IF;
    IF p_files IS NOT NULL AND jsonb_typeof(p_files) <> 'array' THEN
        PERFORM support_refuse(422, 'attachments_invalid');
    END IF;
    IF p_bug IS NOT NULL AND jsonb_typeof(p_bug) <> 'object' THEN
        PERFORM support_refuse(422, 'request_fields_invalid');
    END IF;

    SELECT * INTO v_kind FROM support_request_kind(v_t.id, p_kind);
    IF v_kind.kind IS NULL OR NOT v_kind.is_active THEN
        PERFORM support_refuse(422, 'request_kind_invalid');
    END IF;
    IF p_bug IS NOT NULL AND p_bug <> '{}'::jsonb THEN
        IF v_kind.form <> 'bug' OR EXISTS (
            SELECT 1 FROM jsonb_each(p_bug) e
            WHERE e.key NOT IN ('affectedArea', 'expectedResult', 'actualResult', 'steps', 'environment', 'frequency')
               OR jsonb_typeof(e.value) NOT IN ('string', 'null')) THEN
            PERFORM support_refuse(422, 'request_fields_invalid');
        END IF;
    END IF;

    -- Serializes this tenant's filings: the number, and the client key's check below.
    INSERT INTO support_request_counters AS c (tenant_id, next_number) VALUES (v_t.id, 1)
    ON CONFLICT (tenant_id) DO UPDATE SET next_number = c.next_number;
    PERFORM 1 FROM support_request_counters c WHERE c.tenant_id = v_t.id FOR UPDATE;

    IF p_client_request_id IS NOT NULL THEN
        SELECT * INTO v_existing FROM support_request_filings f
        WHERE f.tenant_id = v_t.id AND f.reporter_identity_id = p_reporter_identity_id AND f.client_request_id = p_client_request_id;
        IF FOUND THEN
            RETURN QUERY SELECT v_existing.request_id, (SELECT r.number FROM support_requests r WHERE r.id = v_existing.request_id),
                                v_existing.id, FALSE;
            RETURN;
        END IF;
    END IF;

    UPDATE support_request_counters c SET next_number = c.next_number + 1 WHERE c.tenant_id = v_t.id
    RETURNING c.next_number - 1 INTO v_number;

    v_area := support_request_text(p_bug ->> 'affectedArea', 120, 'request_fields_invalid');
    INSERT INTO support_requests (tenant_id, number, kind, title, area)
    VALUES (v_t.id, v_number, v_kind.kind, v_title, v_area)
    RETURNING id INTO v_rid;

    BEGIN
        INSERT INTO support_request_filings (id, tenant_id, request_id, origin_request_id, reporter_identity_id, source, title,
                                             summary, affected_area, expected_result, actual_result, steps, environment,
                                             frequency, client_request_id)
        VALUES (p_filing_id, v_t.id, v_rid, v_rid, p_reporter_identity_id, p_source, v_title, v_summary, v_area,
                support_request_text(p_bug ->> 'expectedResult', 5000, 'request_fields_invalid'),
                support_request_text(p_bug ->> 'actualResult', 5000, 'request_fields_invalid'),
                support_request_text(p_bug ->> 'steps', 5000, 'request_fields_invalid'),
                support_request_text(p_bug ->> 'environment', 300, 'request_fields_invalid'),
                support_request_text(p_bug ->> 'frequency', 120, 'request_fields_invalid'),
                p_client_request_id);
    EXCEPTION
        WHEN unique_violation THEN PERFORM support_refuse(409, 'filing_id_taken');
    END;

    FOR v_file IN SELECT e FROM jsonb_array_elements(COALESCE(p_files, '[]'::jsonb)) e LOOP
        v_count := v_count + 1;
        IF v_count > 10 THEN
            PERFORM support_refuse(422, 'attachments_invalid', 'At most 10 files per request.');
        END IF;
        IF jsonb_typeof(v_file) <> 'object' OR jsonb_typeof(v_file -> 'uploadId') IS DISTINCT FROM 'string'
           OR jsonb_typeof(v_file -> 'objectKey') IS DISTINCT FROM 'string'
           OR jsonb_typeof(v_file -> 'sizeBytes') IS DISTINCT FROM 'number'
           OR jsonb_typeof(v_file -> 'sha256') IS DISTINCT FROM 'string' THEN
            PERFORM support_refuse(422, 'attachments_invalid');
        END IF;
        BEGIN
            v_upload_id := (v_file ->> 'uploadId')::uuid;
            v_size := (v_file ->> 'sizeBytes')::bigint;
        EXCEPTION WHEN invalid_text_representation OR numeric_value_out_of_range THEN
            PERFORM support_refuse(422, 'attachments_invalid');
        END;
        SELECT * INTO v_rec FROM support_upload_records u
        WHERE u.id = v_upload_id
          AND u.tenant_id = v_t.id
          AND (u.uploader_identity_id = p_reporter_identity_id
               OR u.uploader_identity_id IN (SELECT i.id FROM support_identities i WHERE i.merged_into = p_reporter_identity_id))
          AND u.consumed_at IS NULL
          AND u.expires_at > NOW()
          AND u.ticket_id IS NULL
        FOR UPDATE;
        IF NOT FOUND THEN
            PERFORM support_refuse(404, 'upload_not_found');
        END IF;
        IF v_size IS NULL OR v_size <= 0 THEN
            PERFORM support_refuse(422, 'attachments_invalid');
        END IF;
        IF v_size > v_rec.ceiling_bytes OR v_size > v_t.attachment_ceiling_bytes THEN
            PERFORM support_refuse(413, 'file_too_large');
        END IF;
        BEGIN
            INSERT INTO support_request_files (tenant_id, filing_id, uploader_identity_id, object_key, file_name, size_bytes,
                                               content_type, sha256)
            VALUES (v_t.id, p_filing_id, p_reporter_identity_id, v_file ->> 'objectKey', v_rec.file_name, v_size,
                    v_rec.content_type, lower(v_file ->> 'sha256'));
        EXCEPTION
            WHEN check_violation OR not_null_violation OR unique_violation THEN
                PERFORM support_refuse(422, 'attachments_invalid');
        END;
        -- Used up: a request file isn't a ticket attachment, so the record goes rather than pointing at one.
        DELETE FROM support_upload_records u WHERE u.id = v_rec.id;
    END LOOP;

    PERFORM support_request_event(v_t.id, v_rid, 'filed', p_reporter_identity_id, p_via_caller, NULL, 'new',
                                  NULL, NULL, NULL, p_filing_id);

    RETURN QUERY SELECT v_rid, v_number, p_filing_id, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_file_request(UUID, UUID, UUID, TEXT, TEXT, TEXT, JSONB, TEXT, TEXT, JSONB, TEXT) IS
    'Files a request: the next request number, its first filing (the reporter''s words, the bug fields, sealed files) and its filed event; idempotent per client_request_id.';

-- ----------------------------------------------------------------------------
-- Triage
-- ----------------------------------------------------------------------------

-- A status change by staff: never into duplicate (a merge does that) and never out of it. The same status saves a
-- moved resolution note and, with p_note, tells the reporters once (a same-status event carrying it). p_resolution_note:
-- NULL keeps, '' clears, a value sets.
CREATE OR REPLACE FUNCTION support.fn_support_set_request_status(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_actor_identity_id UUID,
    p_status            TEXT,
    p_note              TEXT DEFAULT NULL,
    p_staff_note        TEXT DEFAULT NULL,
    p_resolution_note   TEXT DEFAULT NULL,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (number BIGINT, from_status TEXT, to_status TEXT, event_id BIGINT, changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t         support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_r         support_requests;
    v_event     BIGINT;
    v_note      TEXT := support_request_text(p_note, 2000, 'note_invalid');
    v_resolution TEXT;
    v_last      RECORD;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    v_r := support_request_for_update(v_t.id, p_number);
    PERFORM support_request_not_merged(v_r);
    IF p_status = 'duplicate' THEN
        PERFORM support_refuse(422, 'request_status_invalid', 'A request becomes a duplicate by merging it into the one it duplicates.');
    END IF;
    IF p_status IS NULL OR p_status NOT IN ('new', 'needs_info', 'accepted', 'planned', 'in_progress', 'done', 'declined') THEN
        PERFORM support_refuse(422, 'request_status_invalid');
    END IF;
    IF p_resolution_note IS NOT NULL THEN
        v_resolution := support_request_text(p_resolution_note, 2000, 'note_invalid');
    END IF;

    IF v_r.status = p_status THEN
        IF p_resolution_note IS NOT NULL AND v_resolution IS DISTINCT FROM v_r.resolution_note THEN
            UPDATE support_requests r SET resolution_note = v_resolution, updated_at = NOW() WHERE r.id = v_r.id;
            v_event := support_request_event(v_t.id, v_r.id, 'fields', p_actor_identity_id, p_via_caller, NULL, NULL, NULL,
                p_staff_note, NULL, NULL,
                jsonb_build_object('before', jsonb_build_object('resolutionNote', v_r.resolution_note),
                                   'after', jsonb_build_object('resolutionNote', v_resolution)));
        END IF;
        -- A note to the reporters on the same status: once per note (a retry of the same press sends nothing again).
        IF v_note IS NOT NULL THEN
            SELECT e.to_status, e.note INTO v_last FROM support_request_events e
            WHERE e.request_id = v_r.id AND e.kind IN ('status', 'shipped') ORDER BY e.id DESC LIMIT 1;
            IF v_last.to_status IS DISTINCT FROM v_r.status OR v_last.note IS DISTINCT FROM v_note THEN
                v_event := support_request_event(v_t.id, v_r.id, 'status', p_actor_identity_id, p_via_caller, v_r.status, v_r.status,
                                                 v_note, p_staff_note);
            END IF;
        END IF;
        IF v_event IS NOT NULL THEN
            UPDATE support_requests r SET updated_at = NOW() WHERE r.id = v_r.id;
        END IF;
        RETURN QUERY SELECT v_r.number, v_r.status, v_r.status, v_event, v_event IS NOT NULL;
        RETURN;
    END IF;

    UPDATE support_requests r
    SET status = p_status, status_changed_at = NOW(), updated_at = NOW(),
        resolution_note = CASE WHEN p_resolution_note IS NULL THEN r.resolution_note ELSE v_resolution END
    WHERE r.id = v_r.id;
    v_event := support_request_event(v_t.id, v_r.id, 'status', p_actor_identity_id, p_via_caller, v_r.status, p_status,
                                     v_note, p_staff_note, NULL, NULL,
                                     CASE WHEN p_resolution_note IS NOT NULL AND v_resolution IS DISTINCT FROM v_r.resolution_note
                                          THEN jsonb_build_object('before', jsonb_build_object('resolutionNote', v_r.resolution_note),
                                                                  'after', jsonb_build_object('resolutionNote', v_resolution))
                                          ELSE '{}'::jsonb END);
    RETURN QUERY SELECT v_r.number, v_r.status, p_status, v_event, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_set_request_status(UUID, BIGINT, UUID, TEXT, TEXT, TEXT, TEXT, TEXT) IS
    'Staff status change of a request (never into or out of duplicate); a same-status note reaches reporters once; status event.';

-- The triage fields, surgically: NULL keeps a field; area '' clears; the title can't be cleared; p_clear_assignee clears
-- the assignee. One 'fields' event with what was before and after, or nothing when nothing moved.
CREATE OR REPLACE FUNCTION support.fn_support_update_request(
    p_tenant_id             UUID,
    p_number                BIGINT,
    p_actor_identity_id     UUID,
    p_title                 TEXT    DEFAULT NULL,
    p_priority              TEXT    DEFAULT NULL,
    p_area                  TEXT    DEFAULT NULL,
    p_assignee_identity_id  UUID    DEFAULT NULL,
    p_clear_assignee        BOOLEAN DEFAULT FALSE,
    p_staff_note            TEXT    DEFAULT NULL,
    p_via_caller            TEXT    DEFAULT NULL
)
RETURNS TABLE (number BIGINT, event_id BIGINT, changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t       support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_r       support_requests;
    v_after   support_requests;
    v_before  JSONB := '{}'::jsonb;
    v_now     JSONB := '{}'::jsonb;
    v_event   BIGINT;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    IF p_assignee_identity_id IS NOT NULL THEN
        PERFORM support_require_identity(v_t, p_assignee_identity_id);
    END IF;
    v_r := support_request_for_update(v_t.id, p_number);
    PERFORM support_request_not_merged(v_r);
    IF p_priority IS NOT NULL AND p_priority NOT IN ('low', 'normal', 'high', 'urgent') THEN
        PERFORM support_refuse(422, 'priority_invalid');
    END IF;
    IF p_title IS NOT NULL AND char_length(btrim(p_title)) NOT BETWEEN 1 AND 300 THEN
        PERFORM support_refuse(422, 'request_title_invalid');
    END IF;

    UPDATE support_requests r
    SET title = COALESCE(btrim(p_title), r.title),
        priority = COALESCE(p_priority, r.priority),
        area = CASE WHEN p_area IS NULL THEN r.area ELSE support_request_text(p_area, 120, 'request_fields_invalid') END,
        assignee_identity_id = CASE WHEN COALESCE(p_clear_assignee, FALSE) THEN NULL
                                    ELSE COALESCE(p_assignee_identity_id, r.assignee_identity_id) END
    WHERE r.id = v_r.id
    RETURNING * INTO v_after;

    IF v_after.title IS DISTINCT FROM v_r.title THEN
        v_before := v_before || jsonb_build_object('title', v_r.title); v_now := v_now || jsonb_build_object('title', v_after.title);
    END IF;
    IF v_after.priority IS DISTINCT FROM v_r.priority THEN
        v_before := v_before || jsonb_build_object('priority', v_r.priority); v_now := v_now || jsonb_build_object('priority', v_after.priority);
    END IF;
    IF v_after.area IS DISTINCT FROM v_r.area THEN
        v_before := v_before || jsonb_build_object('area', v_r.area); v_now := v_now || jsonb_build_object('area', v_after.area);
    END IF;
    IF v_after.assignee_identity_id IS DISTINCT FROM v_r.assignee_identity_id THEN
        v_before := v_before || jsonb_build_object('assignee', v_r.assignee_identity_id);
        v_now := v_now || jsonb_build_object('assignee', v_after.assignee_identity_id);
    END IF;

    IF v_now <> '{}'::jsonb THEN
        UPDATE support_requests r SET updated_at = NOW() WHERE r.id = v_r.id;
        v_event := support_request_event(v_t.id, v_r.id, 'fields', p_actor_identity_id, p_via_caller, NULL, NULL, NULL,
                                         p_staff_note, NULL, NULL, jsonb_build_object('before', v_before, 'after', v_now));
    ELSIF NULLIF(btrim(p_staff_note), '') IS NOT NULL THEN
        -- A staff note with no field moved is still kept (an audit line, nothing to revert).
        v_event := support_request_event(v_t.id, v_r.id, 'fields', p_actor_identity_id, p_via_caller, NULL, NULL, NULL, p_staff_note);
    END IF;
    RETURN QUERY SELECT v_r.number, v_event, v_now <> '{}'::jsonb;
END;
$$;

COMMENT ON FUNCTION support.fn_support_update_request(UUID, BIGINT, UUID, TEXT, TEXT, TEXT, UUID, BOOLEAN, TEXT, TEXT) IS
    'Surgical triage-field update (title, priority, area, assignee); one fields event with before and after.';

-- Merges request p_number into p_into_number: its filings move to the one that stays, so every reporter keeps following
-- it; requests merged into it earlier re-point there (one hop, always); it becomes duplicate. A target that was itself
-- merged resolves to the request it became. The event's detail keeps what moved, for the revert.
CREATE OR REPLACE FUNCTION support.fn_support_merge_request(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_into_number       BIGINT,
    p_actor_identity_id UUID,
    p_note              TEXT DEFAULT NULL,
    p_staff_note        TEXT DEFAULT NULL,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (number BIGINT, into_number BIGINT, moved_filings INTEGER, event_id BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t        support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_source   support_requests;
    v_target   support_requests;
    v_into     UUID;
    v_source_id UUID;
    v_filings  JSONB;
    v_repoint  JSONB;
    v_out      BIGINT;
    v_in       BIGINT;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    IF NULLIF(btrim(p_note), '') IS NOT NULL AND char_length(btrim(p_note)) > 2000 THEN
        PERFORM support_refuse(422, 'note_invalid');
    END IF;

    -- Both by (tenant, number): another tenant's request can't be named.
    SELECT COALESCE(r.duplicate_of_id, r.id) INTO v_into
    FROM support_requests r WHERE r.tenant_id = v_t.id AND r.number = p_into_number;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'request_not_found');
    END IF;
    SELECT r.id INTO v_source_id FROM support_requests r WHERE r.tenant_id = v_t.id AND r.number = p_number;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'request_not_found');
    END IF;

    -- Both rows locked, lower id first (two merges crossing each other can't deadlock).
    PERFORM 1 FROM support_requests r WHERE r.id IN (v_source_id, v_into) ORDER BY r.id FOR UPDATE;
    SELECT * INTO v_source FROM support_requests r WHERE r.id = v_source_id;
    SELECT * INTO v_target FROM support_requests r WHERE r.id = v_into;
    -- Re-read under the lock: the target may have been merged away since.
    IF v_target.status = 'duplicate' THEN
        SELECT * INTO v_target FROM support_requests r WHERE r.id = v_target.duplicate_of_id FOR UPDATE;
    END IF;

    IF v_target.id = v_source.id THEN
        PERFORM support_refuse(422, 'merge_into_self');
    END IF;
    PERFORM support_request_not_merged(v_source);

    WITH moved AS (
        UPDATE support_request_filings f SET request_id = v_target.id
        WHERE f.tenant_id = v_t.id AND f.request_id = v_source.id
        RETURNING f.id
    )
    SELECT COALESCE(jsonb_agg(moved.id ORDER BY moved.id), '[]'::jsonb) INTO v_filings FROM moved;

    WITH repointed AS (
        UPDATE support_requests r SET duplicate_of_id = v_target.id, updated_at = NOW()
        WHERE r.tenant_id = v_t.id AND r.duplicate_of_id = v_source.id AND r.status = 'duplicate'
        RETURNING r.id
    )
    SELECT COALESCE(jsonb_agg(repointed.id ORDER BY repointed.id), '[]'::jsonb) INTO v_repoint FROM repointed;

    UPDATE support_requests r
    SET status = 'duplicate', duplicate_of_id = v_target.id, status_changed_at = NOW(), updated_at = NOW()
    WHERE r.id = v_source.id;
    UPDATE support_requests r SET updated_at = NOW() WHERE r.id = v_target.id;

    v_out := support_request_event(v_t.id, v_source.id, 'merged_into', p_actor_identity_id, p_via_caller, v_source.status, 'duplicate',
        p_note, p_staff_note, 'request:' || v_target.number, NULL,
        jsonb_build_object('into', v_target.id, 'filings', v_filings, 'repointed', v_repoint, 'previousStatus', v_source.status));
    v_in := support_request_event(v_t.id, v_target.id, 'merged_in', p_actor_identity_id, p_via_caller, NULL, NULL,
        p_note, p_staff_note, 'request:' || v_source.number, NULL,
        jsonb_build_object('from', v_source.id, 'filings', v_filings, 'mergeEvent', v_out));

    RETURN QUERY SELECT v_source.number, v_target.number, jsonb_array_length(v_filings), v_out;
END;
$$;

COMMENT ON FUNCTION support.fn_support_merge_request(UUID, BIGINT, BIGINT, UUID, TEXT, TEXT, TEXT) IS
    'Merges a duplicate request into the one it duplicates (resolving a merged target): its filings move, earlier duplicates re-point, it becomes duplicate; merged_into / merged_in events.';

-- Marks a request shipped: its shipped reference (the community's own: a version, a release, a link) and status done.
-- Already done: the reference changes, a shipped event records it.
CREATE OR REPLACE FUNCTION support.fn_support_mark_request_shipped(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_actor_identity_id UUID,
    p_ref               TEXT,
    p_note              TEXT DEFAULT NULL,
    p_staff_note        TEXT DEFAULT NULL,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (number BIGINT, from_status TEXT, shipped_ref TEXT, event_id BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t     support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_r     support_requests;
    v_ref   TEXT := btrim(COALESCE(p_ref, ''));
    v_event BIGINT;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    v_r := support_request_for_update(v_t.id, p_number);
    PERFORM support_request_not_merged(v_r);
    IF char_length(v_ref) NOT BETWEEN 1 AND 200 OR v_ref ~ '[[:cntrl:]]' THEN
        PERFORM support_refuse(422, 'shipped_ref_invalid');
    END IF;

    UPDATE support_requests r
    SET shipped_ref = v_ref, status = 'done',
        status_changed_at = CASE WHEN r.status <> 'done' THEN NOW() ELSE r.status_changed_at END, updated_at = NOW()
    WHERE r.id = v_r.id;
    v_event := support_request_event(v_t.id, v_r.id, 'shipped', p_actor_identity_id, p_via_caller, v_r.status, 'done',
        p_note, p_staff_note, v_ref, NULL,
        jsonb_build_object('previousStatus', v_r.status, 'previousRef', v_r.shipped_ref));
    RETURN QUERY SELECT v_r.number, v_r.status, v_ref, v_event;
END;
$$;

COMMENT ON FUNCTION support.fn_support_mark_request_shipped(UUID, BIGINT, UUID, TEXT, TEXT, TEXT, TEXT) IS
    'Marks a request shipped: shipped_ref and status done, one shipped event (previous status and reference kept for the revert).';

-- Ask the reporter: a ticket opened for one reporter (by default the first who filed), its first message the staff
-- question, waiting on them; linked to the request, an asked_reporter event, and the request to needs_info. All in one
-- transaction, keyed by p_idempotency_key: a repeat returns the same ticket and changes nothing. The reporter answers in
-- the ticket. Only the asked reporter's view of the request says it waits on them.
CREATE OR REPLACE FUNCTION support.fn_support_ask_request_reporter(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_actor_identity_id UUID,
    p_question          TEXT,
    p_idempotency_key   TEXT,
    p_filing_id         UUID DEFAULT NULL,
    p_subject           TEXT DEFAULT NULL,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (number BIGINT, ticket_number BIGINT, reporter_identity_id UUID, created BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t         support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_r         support_requests;
    v_link      support_request_links;
    v_filing    support_request_filings;
    v_reporter  UUID;
    v_ticket    RECORD;
    v_subject   TEXT;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    IF p_idempotency_key IS NULL OR char_length(p_idempotency_key) NOT BETWEEN 1 AND 100 THEN
        PERFORM support_refuse(422, 'idempotency_key_invalid');
    END IF;
    v_r := support_request_for_update(v_t.id, p_number);

    SELECT * INTO v_link FROM support_request_links l WHERE l.tenant_id = v_t.id AND l.idempotency_key = p_idempotency_key;
    IF FOUND THEN
        IF v_link.request_id <> v_r.id THEN
            PERFORM support_refuse(409, 'idempotency_key_conflict');
        END IF;
        RETURN QUERY SELECT v_r.number, k.number, k.requester_identity_id, FALSE
                     FROM support_tickets k WHERE k.id = v_link.ticket_id;
        RETURN;
    END IF;

    PERFORM support_request_not_merged(v_r);
    IF p_question IS NULL OR char_length(btrim(p_question)) = 0 THEN
        PERFORM support_refuse(422, 'question_required');
    END IF;

    -- The reporter: the named filing (it must be on this request), else the first filing whose reporter is still here.
    SELECT f.* INTO v_filing FROM support_request_filings f
    JOIN support_identities i ON i.id = f.reporter_identity_id
    JOIN support_identities c ON c.id = COALESCE(i.merged_into, i.id)
    WHERE f.tenant_id = v_t.id AND f.request_id = v_r.id
      AND (p_filing_id IS NULL OR f.id = p_filing_id)
      AND c.erased_at IS NULL AND f.redacted_at IS NULL
    ORDER BY f.filed_at, f.id
    LIMIT 1;
    IF v_filing.id IS NULL THEN
        IF p_filing_id IS NOT NULL THEN
            PERFORM support_refuse(404, 'filing_not_found');
        END IF;
        PERFORM support_refuse(409, 'no_reporter_to_ask', 'Nobody who filed this request can be asked any more.');
    END IF;
    SELECT COALESCE(i.merged_into, i.id) INTO v_reporter FROM support_identities i WHERE i.id = v_filing.reporter_identity_id;

    v_subject := COALESCE(NULLIF(btrim(p_subject), ''), left('About your request: ' || v_filing.title, 300));
    SELECT * INTO v_ticket FROM fn_support_create_ticket(
        p_tenant_id => v_t.id, p_requester_identity_id => v_reporter, p_subject => v_subject, p_origin => 'web',
        p_created_via => 'staff', p_actor_identity_id => p_actor_identity_id,
        p_client_request_id => 'ask:' || p_idempotency_key, p_via_caller => p_via_caller);
    PERFORM fn_support_add_message(
        p_tenant_id => v_t.id, p_number => v_ticket.number, p_author_identity_id => p_actor_identity_id,
        p_author_role => 'staff', p_visibility => 'public', p_content => btrim(p_question), p_origin => 'web',
        p_client_message_id => 'ask:' || p_idempotency_key, p_set_waiting => TRUE, p_via_caller => p_via_caller);

    INSERT INTO support_request_links (tenant_id, request_id, ticket_id, filing_id, purpose, idempotency_key, created_by_identity_id)
    VALUES (v_t.id, v_r.id, v_ticket.ticket_id, v_filing.id, 'ask_reporter', p_idempotency_key, p_actor_identity_id);

    PERFORM support_request_event(v_t.id, v_r.id, 'asked_reporter', p_actor_identity_id, p_via_caller, NULL, NULL, NULL, NULL,
                                  'ticket:' || v_ticket.number, v_filing.id);
    IF v_r.status <> 'needs_info' THEN
        UPDATE support_requests r SET status = 'needs_info', status_changed_at = NOW(), updated_at = NOW() WHERE r.id = v_r.id;
        PERFORM support_request_event(v_t.id, v_r.id, 'status', p_actor_identity_id, p_via_caller, v_r.status, 'needs_info',
                                      NULL, NULL, 'ticket:' || v_ticket.number);
    ELSE
        UPDATE support_requests r SET updated_at = NOW() WHERE r.id = v_r.id;
    END IF;

    RETURN QUERY SELECT v_r.number, v_ticket.number, v_reporter, TRUE;
END;
$$;

COMMENT ON FUNCTION support.fn_support_ask_request_reporter(UUID, BIGINT, UUID, TEXT, TEXT, UUID, TEXT, TEXT) IS
    'Ask the reporter: a ticket for one reporter with the staff question (waiting on them), linked; asked_reporter event; request to needs_info. Idempotent per key.';

-- Reverses one staff change, as a new event: a status change, a fields change, a merge (given its merged_into or
-- merged_in event), a shipped mark. Refused when something changed since (SU409 request_changed_since: the current
-- value isn't the one the change left), when it was reverted already (SU409 already_reverted), or for an event that has
-- no reverse here (SU422 not_revertible: a filing, a question sent, a revert itself).
CREATE OR REPLACE FUNCTION support.fn_support_revert_request_event(
    p_tenant_id         UUID,
    p_number            BIGINT,
    p_event_id          BIGINT,
    p_actor_identity_id UUID,
    p_via_caller        TEXT DEFAULT NULL
)
RETURNS TABLE (number BIGINT, event_id BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t       support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_r       support_requests;
    v_e       support_request_events;
    v_source  support_requests;
    v_target  support_requests;
    v_key     TEXT;
    v_new     BIGINT;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    SELECT r.* INTO v_r FROM support_requests r WHERE r.tenant_id = v_t.id AND r.number = p_number;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'request_not_found');
    END IF;
    SELECT e.* INTO v_e FROM support_request_events e WHERE e.id = p_event_id AND e.tenant_id = v_t.id AND e.request_id = v_r.id;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'event_not_found');
    END IF;
    -- A merge is reverted from its merged_into event (the source's), whichever side the person pressed it on.
    IF v_e.kind = 'merged_in' THEN
        SELECT e.* INTO v_e FROM support_request_events e WHERE e.id = (v_e.detail ->> 'mergeEvent')::bigint AND e.tenant_id = v_t.id;
    END IF;
    -- A revert of a status or a fields change is itself one, so it can be reverted too; an un-shipping is re-marked
    -- shipped instead, an un-merge merged again.
    IF v_e.kind NOT IN ('status', 'fields', 'merged_into', 'shipped')
       OR (v_e.kind = 'fields' AND NOT (v_e.detail ? 'after'))
       OR (v_e.kind = 'status' AND (v_e.from_status IS NULL OR v_e.from_status = v_e.to_status OR v_e.detail ? 'unshipped')) THEN
        PERFORM support_refuse(422, 'not_revertible');
    END IF;
    IF EXISTS (SELECT 1 FROM support_request_events e WHERE e.reverts_event_id = v_e.id) THEN
        PERFORM support_refuse(409, 'already_reverted');
    END IF;
    -- A change that remembers an erased person's words can't put them back.
    IF v_e.kind = 'fields' AND v_e.detail::text LIKE '%[removed - account removed]%' THEN
        PERFORM support_refuse(422, 'not_revertible', 'It would put back words of an account that was erased.');
    END IF;

    IF v_e.kind = 'merged_into' THEN
        -- Both rows locked, lower id first, as the merge locks them.
        PERFORM 1 FROM support_requests r WHERE r.id IN (v_e.request_id, (v_e.detail ->> 'into')::uuid) ORDER BY r.id FOR UPDATE;
        SELECT * INTO v_source FROM support_requests r WHERE r.id = v_e.request_id;
        SELECT * INTO v_target FROM support_requests r WHERE r.id = (v_e.detail ->> 'into')::uuid;
        IF v_source.status <> 'duplicate' OR v_source.duplicate_of_id <> v_target.id OR v_target.status = 'duplicate'
           OR EXISTS (SELECT 1 FROM jsonb_array_elements_text(v_e.detail -> 'filings') x
                      WHERE NOT EXISTS (SELECT 1 FROM support_request_filings f WHERE f.id = x::uuid AND f.request_id = v_target.id)) THEN
            PERFORM support_refuse(409, 'request_changed_since');
        END IF;
        UPDATE support_request_filings f SET request_id = v_source.id
        WHERE f.tenant_id = v_t.id AND f.id IN (SELECT x::uuid FROM jsonb_array_elements_text(v_e.detail -> 'filings') x);
        UPDATE support_requests r SET duplicate_of_id = v_source.id, updated_at = NOW()
        WHERE r.tenant_id = v_t.id AND r.status = 'duplicate' AND r.duplicate_of_id = v_target.id
          AND r.id IN (SELECT x::uuid FROM jsonb_array_elements_text(v_e.detail -> 'repointed') x);
        UPDATE support_requests r
        SET status = v_e.detail ->> 'previousStatus', duplicate_of_id = NULL, status_changed_at = NOW(), updated_at = NOW()
        WHERE r.id = v_source.id;
        UPDATE support_requests r SET updated_at = NOW() WHERE r.id = v_target.id;
        v_new := support_request_event(v_t.id, v_source.id, 'unmerged', p_actor_identity_id, p_via_caller, 'duplicate',
            v_e.detail ->> 'previousStatus', NULL, NULL, 'request:' || v_target.number, NULL,
            jsonb_build_object('filings', v_e.detail -> 'filings', 'from', v_target.id), v_e.id);
        PERFORM support_request_event(v_t.id, v_target.id, 'unmerged', p_actor_identity_id, p_via_caller, NULL, NULL, NULL, NULL,
            'request:' || v_source.number, NULL, jsonb_build_object('filings', v_e.detail -> 'filings', 'to', v_source.id));
        RETURN QUERY SELECT v_source.number, v_new;
        RETURN;
    END IF;

    v_r := support_request_for_update(v_t.id, p_number);
    PERFORM support_request_not_merged(v_r);

    IF v_e.kind = 'status' THEN
        IF v_r.status IS DISTINCT FROM v_e.to_status
           OR (v_e.detail ? 'after' AND v_r.resolution_note IS DISTINCT FROM v_e.detail -> 'after' ->> 'resolutionNote') THEN
            PERFORM support_refuse(409, 'request_changed_since');
        END IF;
        UPDATE support_requests r
        SET status = v_e.from_status, status_changed_at = NOW(), updated_at = NOW(),
            resolution_note = CASE WHEN v_e.detail ? 'before' THEN v_e.detail -> 'before' ->> 'resolutionNote' ELSE r.resolution_note END
        WHERE r.id = v_r.id;
        v_new := support_request_event(v_t.id, v_r.id, 'status', p_actor_identity_id, p_via_caller, v_e.to_status, v_e.from_status,
            NULL, NULL, NULL, NULL,
            CASE WHEN v_e.detail ? 'before' THEN jsonb_build_object('before', v_e.detail -> 'after', 'after', v_e.detail -> 'before')
                 ELSE '{}'::jsonb END, v_e.id);
    ELSIF v_e.kind = 'shipped' THEN
        IF v_r.status <> 'done' OR v_r.shipped_ref IS DISTINCT FROM v_e.ref THEN
            PERFORM support_refuse(409, 'request_changed_since');
        END IF;
        UPDATE support_requests r
        SET status = v_e.detail ->> 'previousStatus', shipped_ref = v_e.detail ->> 'previousRef',
            status_changed_at = CASE WHEN v_e.detail ->> 'previousStatus' <> 'done' THEN NOW() ELSE r.status_changed_at END,
            updated_at = NOW()
        WHERE r.id = v_r.id;
        v_new := support_request_event(v_t.id, v_r.id, 'status', p_actor_identity_id, p_via_caller, 'done', v_e.detail ->> 'previousStatus',
            NULL, NULL, v_e.detail ->> 'previousRef', NULL, jsonb_build_object('unshipped', v_e.ref), v_e.id);
    ELSE
        -- fields: every field the change set must still hold what it set.
        FOR v_key IN SELECT jsonb_object_keys(v_e.detail -> 'after') LOOP
            IF (v_key = 'title' AND v_r.title IS DISTINCT FROM v_e.detail -> 'after' ->> 'title')
               OR (v_key = 'priority' AND v_r.priority IS DISTINCT FROM v_e.detail -> 'after' ->> 'priority')
               OR (v_key = 'area' AND v_r.area IS DISTINCT FROM v_e.detail -> 'after' ->> 'area')
               OR (v_key = 'assignee' AND v_r.assignee_identity_id::text IS DISTINCT FROM v_e.detail -> 'after' ->> 'assignee')
               OR (v_key = 'resolutionNote' AND v_r.resolution_note IS DISTINCT FROM v_e.detail -> 'after' ->> 'resolutionNote') THEN
                PERFORM support_refuse(409, 'request_changed_since');
            END IF;
        END LOOP;
        -- An assignee who was erased since isn't put back.
        IF v_e.detail -> 'before' ->> 'assignee' IS NOT NULL AND EXISTS (
            SELECT 1 FROM support_identities i WHERE i.id = (v_e.detail -> 'before' ->> 'assignee')::uuid AND i.erased_at IS NOT NULL) THEN
            PERFORM support_refuse(409, 'request_changed_since', 'The assignee it would put back is no longer here.');
        END IF;
        UPDATE support_requests r
        SET title = CASE WHEN v_e.detail -> 'before' ? 'title' THEN v_e.detail -> 'before' ->> 'title' ELSE r.title END,
            priority = CASE WHEN v_e.detail -> 'before' ? 'priority' THEN v_e.detail -> 'before' ->> 'priority' ELSE r.priority END,
            area = CASE WHEN v_e.detail -> 'before' ? 'area' THEN v_e.detail -> 'before' ->> 'area' ELSE r.area END,
            assignee_identity_id = CASE WHEN v_e.detail -> 'before' ? 'assignee' THEN (v_e.detail -> 'before' ->> 'assignee')::uuid
                                        ELSE r.assignee_identity_id END,
            resolution_note = CASE WHEN v_e.detail -> 'before' ? 'resolutionNote' THEN v_e.detail -> 'before' ->> 'resolutionNote'
                                   ELSE r.resolution_note END,
            updated_at = NOW()
        WHERE r.id = v_r.id;
        v_new := support_request_event(v_t.id, v_r.id, 'fields', p_actor_identity_id, p_via_caller, NULL, NULL, NULL, NULL, NULL, NULL,
            jsonb_build_object('before', v_e.detail -> 'after', 'after', v_e.detail -> 'before'), v_e.id);
    END IF;
    RETURN QUERY SELECT v_r.number, v_new;
END;
$$;

COMMENT ON FUNCTION support.fn_support_revert_request_event(UUID, BIGINT, BIGINT, UUID, TEXT) IS
    'Reverses one staff change of a request as a new event (status, fields, merge, shipped); refused when stale or already reverted.';

-- ----------------------------------------------------------------------------
-- Kinds
-- ----------------------------------------------------------------------------

-- Adds a kind, or changes one (a default too: the same key). NULL keeps a field when the kind exists; a new kind needs
-- its label. A kind is turned off, never deleted: requests of it keep it.
CREATE OR REPLACE FUNCTION support.fn_support_upsert_request_kind(
    p_tenant_id     UUID,
    p_kind          TEXT,
    p_label         TEXT    DEFAULT NULL,
    p_description   TEXT    DEFAULT NULL,
    p_form          TEXT    DEFAULT NULL,
    p_is_active     BOOLEAN DEFAULT NULL,
    p_sort_order    INTEGER DEFAULT NULL
)
RETURNS TEXT
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t     support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_cur   RECORD;
BEGIN
    IF p_kind IS NULL OR p_kind !~ '^[a-z][a-z0-9_]{0,31}$' THEN
        PERFORM support_refuse(422, 'request_kind_invalid');
    END IF;
    SELECT * INTO v_cur FROM support_request_kinds k WHERE k.tenant_id = v_t.id AND k.kind = p_kind FOR UPDATE;
    IF NOT FOUND THEN
        SELECT d.kind, d.label, d.description, d.form, TRUE AS is_active, d.sort_order INTO v_cur
        FROM support_request_kind_defaults d WHERE d.kind = p_kind;
    END IF;
    BEGIN
        INSERT INTO support_request_kinds AS k (tenant_id, kind, label, description, form, is_active, sort_order)
        VALUES (v_t.id, p_kind,
                COALESCE(NULLIF(btrim(p_label), ''), v_cur.label),
                CASE WHEN p_description IS NULL THEN v_cur.description ELSE NULLIF(btrim(p_description), '') END,
                COALESCE(p_form, v_cur.form, 'plain'),
                COALESCE(p_is_active, v_cur.is_active, TRUE),
                COALESCE(p_sort_order, v_cur.sort_order, 100))
        ON CONFLICT (tenant_id, kind) DO UPDATE SET
            label = EXCLUDED.label, description = EXCLUDED.description, form = EXCLUDED.form,
            is_active = EXCLUDED.is_active, sort_order = EXCLUDED.sort_order, updated_at = NOW();
    EXCEPTION
        WHEN check_violation OR not_null_violation THEN PERFORM support_refuse(422, 'request_kind_invalid');
    END;
    RETURN p_kind;
END;
$$;

COMMENT ON FUNCTION support.fn_support_upsert_request_kind(UUID, TEXT, TEXT, TEXT, TEXT, BOOLEAN, INTEGER) IS
    'Adds or changes a tenant''s request kind (a default''s too, by its key); NULL keeps a field; never deleted, only turned off.';

-- ----------------------------------------------------------------------------
-- Erasure
-- ----------------------------------------------------------------------------

-- The request half of an erasure job, run in the same transaction just before fn_support_run_erasure (SupportJobStore):
-- the person's filings lose their words (and a request titled with them its title, its area, and a staff change's
-- record of them), their files' rows go and the
-- objects become the job's pending object targets (fn_support_run_erasure keeps them and the service deletes them),
-- their event notes become the erasure text, and they stop being an assignee. "The person" is the job's subject and
-- every identity merged into them, as for tickets. Re-runnable; a job that isn't pending is left alone. Returns how many
-- filings it redacted.
CREATE OR REPLACE FUNCTION support.fn_support_erase_requests(p_tenant_id UUID, p_job_id UUID)
RETURNS INTEGER
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_job    support_jobs;
    v_iids   UUID[];
    v_keys   TEXT[];
    v_words  TEXT[];
    v_requests UUID[];
    v_n      INTEGER;
BEGIN
    SELECT * INTO v_job FROM support_jobs j WHERE j.id = p_job_id AND j.tenant_id = v_t.id FOR UPDATE;
    IF NOT FOUND OR v_job.kind <> 'identity_erasure' THEN
        PERFORM support_refuse(404, 'job_not_found');
    END IF;
    IF v_job.state <> 'pending' THEN
        RETURN 0;
    END IF;

    PERFORM pg_advisory_xact_lock(hashtext('support_identity_merge'), hashtext(i.issuer))
    FROM support_identities i WHERE i.id = v_job.subject_identity_id;
    v_iids := ARRAY[v_job.subject_identity_id] || COALESCE((SELECT array_agg(i.id ORDER BY i.id) FROM support_identities i
                                                            WHERE i.merged_into = v_job.subject_identity_id), '{}');
    PERFORM 1 FROM support_identities i WHERE i.id = ANY (v_iids) ORDER BY i.id FOR NO KEY UPDATE;

    -- Their words a request took on (its working title, its area: copied from a filing) and a staff change remembers
    -- (a fields event's before and after, which an Undo would put back): read before the filings lose them.
    SELECT COALESCE(array_agg(DISTINCT w) FILTER (WHERE w IS NOT NULL), '{}'), COALESCE(array_agg(DISTINCT f.request_id), '{}')
           || COALESCE(array_agg(DISTINCT f.origin_request_id), '{}')
    INTO v_words, v_requests
    FROM support_request_filings f
    CROSS JOIN LATERAL (VALUES (f.title), (f.affected_area)) words(w)
    WHERE f.tenant_id = v_t.id AND f.reporter_identity_id = ANY (v_iids) AND f.redacted_at IS NULL;

    UPDATE support_requests r
    SET title = CASE WHEN r.title = ANY (v_words) THEN 'Request #' || r.number ELSE r.title END,
        area = CASE WHEN r.area = ANY (v_words) THEN NULL ELSE r.area END,
        updated_at = NOW()
    WHERE r.tenant_id = v_t.id AND r.id = ANY (v_requests) AND (r.title = ANY (v_words) OR r.area = ANY (v_words));

    UPDATE support_request_events e
    SET detail = support_request_detail_scrub(e.detail, v_words)
    WHERE e.tenant_id = v_t.id AND e.kind = 'fields' AND e.request_id = ANY (v_requests)
      AND e.detail IS DISTINCT FROM support_request_detail_scrub(e.detail, v_words);

    UPDATE support_request_filings f
    SET title = '[Removed]', summary = NULL, affected_area = NULL, expected_result = NULL, actual_result = NULL, steps = NULL,
        environment = NULL, frequency = NULL, client_request_id = NULL, redacted_at = NOW()
    WHERE f.tenant_id = v_t.id AND f.reporter_identity_id = ANY (v_iids) AND f.redacted_at IS NULL;
    GET DIAGNOSTICS v_n = ROW_COUNT;

    UPDATE support_request_events e
    SET note = CASE WHEN e.note IS NULL THEN NULL ELSE '[note deleted - account removed]' END,
        staff_note = CASE WHEN e.staff_note IS NULL THEN NULL ELSE '[note deleted - account removed]' END
    WHERE e.tenant_id = v_t.id AND e.actor_identity_id = ANY (v_iids)
      AND (e.note IS DISTINCT FROM '[note deleted - account removed]' AND e.note IS NOT NULL
           OR e.staff_note IS DISTINCT FROM '[note deleted - account removed]' AND e.staff_note IS NOT NULL);

    UPDATE support_requests r SET assignee_identity_id = NULL, updated_at = NOW()
    WHERE r.tenant_id = v_t.id AND r.assignee_identity_id = ANY (v_iids);

    WITH d AS (
        DELETE FROM support_request_files x
        WHERE x.tenant_id = v_t.id
          AND (x.uploader_identity_id = ANY (v_iids)
               OR x.filing_id IN (SELECT f.id FROM support_request_filings f
                                  WHERE f.tenant_id = v_t.id AND f.reporter_identity_id = ANY (v_iids)))
        RETURNING x.object_key
    )
    SELECT COALESCE(array_agg(d.object_key), '{}') INTO v_keys FROM d;

    IF cardinality(v_keys) > 0 THEN
        UPDATE support_jobs j
        SET targets = j.targets || COALESCE((SELECT jsonb_agg(jsonb_build_object('kind', 'object', 'key', k, 'state', 'pending', 'attempts', 0))
                                             FROM unnest(v_keys) k
                                             WHERE NOT EXISTS (SELECT 1 FROM jsonb_array_elements(j.targets) e
                                                               WHERE e ->> 'kind' = 'object' AND e ->> 'key' = k)), '[]'::jsonb),
            updated_at = NOW()
        WHERE j.id = v_job.id;
    END IF;
    RETURN v_n;
END;
$$;

COMMENT ON FUNCTION support.fn_support_erase_requests(UUID, UUID) IS
    'The request half of an erasure job (before fn_support_run_erasure, same transaction): filings redacted, files'' rows gone and their objects pending targets, notes erased, assignee cleared.';

-- ----------------------------------------------------------------------------
-- Reads (tenant-scoped by support.tenant_id)
-- ----------------------------------------------------------------------------

CREATE OR REPLACE VIEW support.vw_support_request_kinds AS
SELECT t.id AS tenant_id, d.kind,
       COALESCE(k.label, d.label) AS label,
       CASE WHEN k.kind IS NULL THEN d.description ELSE k.description END AS description,
       COALESCE(k.form, d.form) AS form,
       COALESCE(k.is_active, TRUE) AS is_active,
       COALESCE(k.sort_order, d.sort_order) AS sort_order,
       TRUE AS is_default
FROM support.support_tenants t
CROSS JOIN support.support_request_kind_defaults d
LEFT JOIN support.support_request_kinds k ON k.tenant_id = t.id AND k.kind = d.kind
WHERE t.id = NULLIF(current_setting('support.tenant_id', true), '')::uuid
UNION ALL
SELECT k.tenant_id, k.kind, k.label, k.description, k.form, k.is_active, k.sort_order, FALSE AS is_default
FROM support.support_request_kinds k
WHERE k.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid
  AND NOT EXISTS (SELECT 1 FROM support.support_request_kind_defaults d WHERE d.kind = k.kind);

-- A request for staff: its counts, who it duplicates, its assignee. The reporter's reads never take this view's title.
CREATE OR REPLACE VIEW support.vw_support_requests AS
SELECT
    r.tenant_id,
    r.id AS request_id,
    r.number,
    r.kind,
    COALESCE(k.label, d.label, r.kind) AS kind_label,
    COALESCE(k.form, d.form, 'plain') AS kind_form,
    r.title,
    r.status,
    r.priority,
    r.area,
    COALESCE(ai0.merged_into, r.assignee_identity_id) AS assignee_identity_id,
    ai.display_name AS assignee_display_name,
    r.duplicate_of_id,
    dup.number AS duplicate_of_number,
    r.resolution_note,
    r.shipped_ref,
    r.status_changed_at,
    r.created_at,
    r.updated_at,
    (SELECT count(*) FROM support.support_request_filings f WHERE f.request_id = r.id) AS filing_count,
    (SELECT count(DISTINCT COALESCE(fi.merged_into, f.reporter_identity_id))
       FROM support.support_request_filings f JOIN support.support_identities fi ON fi.id = f.reporter_identity_id
      WHERE f.request_id = r.id) AS reporter_count,
    -- When the outcome note was last written (a status or fields event that set it): a reporter who arrived later reads
    -- it only from then (RequestAudience).
    (SELECT max(e.created_at) FROM support.support_request_events e
      WHERE e.request_id = r.id AND e.kind IN ('status', 'fields') AND (e.detail -> 'after') ? 'resolutionNote') AS resolution_set_at
FROM support.support_requests r
LEFT JOIN support.support_request_kinds k ON k.tenant_id = r.tenant_id AND k.kind = r.kind
LEFT JOIN support.support_request_kind_defaults d ON d.kind = r.kind
LEFT JOIN support.support_identities ai0 ON ai0.id = r.assignee_identity_id
LEFT JOIN support.support_identities ai ON ai.id = COALESCE(ai0.merged_into, ai0.id)
LEFT JOIN support.support_requests dup ON dup.id = r.duplicate_of_id
WHERE r.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- Each filing with its reporter as they are now (merged identities resolved) and where it was filed.
CREATE OR REPLACE VIEW support.vw_support_request_filings AS
SELECT
    f.tenant_id,
    f.id AS filing_id,
    f.request_id,
    r.number,
    f.origin_request_id,
    o.number AS origin_number,
    COALESCE(ri.merged_into, f.reporter_identity_id) AS reporter_identity_id,
    rn.display_name AS reporter_display_name,
    (rn.erased_at IS NOT NULL) AS reporter_erased,
    f.source,
    f.title,
    f.summary,
    f.affected_area,
    f.expected_result,
    f.actual_result,
    f.steps,
    f.environment,
    f.frequency,
    f.client_request_id,
    f.filed_at,
    f.redacted_at,
    (SELECT count(*) FROM support.support_request_files x WHERE x.filing_id = f.id) AS file_count
FROM support.support_request_filings f
JOIN support.support_requests r ON r.id = f.request_id
JOIN support.support_requests o ON o.id = f.origin_request_id
JOIN support.support_identities ri ON ri.id = f.reporter_identity_id
JOIN support.support_identities rn ON rn.id = COALESCE(ri.merged_into, ri.id)
WHERE f.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_request_files AS
SELECT
    x.tenant_id,
    x.id AS file_id,
    x.filing_id,
    f.request_id,
    COALESCE(ui.merged_into, x.uploader_identity_id) AS uploader_identity_id,
    x.object_key,
    x.file_name,
    x.size_bytes,
    x.content_type,
    x.sha256,
    x.created_at
FROM support.support_request_files x
JOIN support.support_request_filings f ON f.id = x.filing_id
JOIN support.support_identities ui ON ui.id = x.uploader_identity_id
WHERE x.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- The staff's history of a request: every event, both notes, the actor.
CREATE OR REPLACE VIEW support.vw_support_request_events AS
SELECT
    e.tenant_id,
    e.request_id,
    r.number,
    e.id AS event_id,
    e.kind,
    COALESCE(ai0.merged_into, e.actor_identity_id) AS actor_identity_id,
    ai.display_name AS actor_display_name,
    e.via_caller,
    e.from_status,
    e.to_status,
    e.note,
    e.staff_note,
    e.ref,
    e.filing_id,
    e.detail,
    e.reverts_event_id,
    (SELECT x.id FROM support.support_request_events x WHERE x.reverts_event_id = e.id) AS reverted_by_event_id,
    e.created_at
FROM support.support_request_events e
JOIN support.support_requests r ON r.id = e.request_id
LEFT JOIN support.support_identities ai0 ON ai0.id = e.actor_identity_id
LEFT JOIN support.support_identities ai ON ai.id = COALESCE(ai0.merged_into, ai0.id)
WHERE e.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- The reporters' timeline: only what a reporter may read, and no column that could carry more. No actor, no staff note,
-- no detail. filing_ids names the filings an event concerns (a filed event: its filing; a merge: the filings it moved),
-- so a reader keeps only their own; an event of the whole request (a status change, a shipped mark) has none. A merge
-- that moved no filing of the reader's isn't theirs to read. A question sent (asked_reporter) is not on it: the asked
-- reporter has the ticket.
CREATE OR REPLACE VIEW support.vw_support_request_reporter_events AS
SELECT
    e.tenant_id,
    e.request_id,
    r.number,
    e.id AS event_id,
    e.kind,
    e.from_status,
    e.to_status,
    e.note,
    CASE WHEN e.kind = 'shipped' THEN e.ref END AS shipped_ref,
    CASE
        WHEN e.kind = 'filed' THEN ARRAY[e.filing_id]
        WHEN e.kind IN ('merged_in', 'unmerged') THEN ARRAY(SELECT x::uuid FROM jsonb_array_elements_text(e.detail -> 'filings') x)
        ELSE NULL
    END AS filing_ids,
    e.created_at
FROM support.support_request_events e
JOIN support.support_requests r ON r.id = e.request_id
WHERE e.kind IN ('filed', 'status', 'shipped', 'merged_in', 'unmerged')
  AND NOT (e.kind = 'status' AND e.from_status IS NOT DISTINCT FROM e.to_status AND e.note IS NULL)
  AND e.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- The tickets a request opened to ask its reporter, with where each stands: answered once the reporter's word is the
-- latest public one.
CREATE OR REPLACE VIEW support.vw_support_request_links AS
SELECT
    l.tenant_id,
    l.id AS link_id,
    l.request_id,
    r.number,
    l.filing_id,
    l.purpose,
    k.number AS ticket_number,
    k.status AS ticket_status,
    COALESCE(qi.merged_into, k.requester_identity_id) AS ticket_requester_identity_id,
    (lp.author_identity_id IS NOT NULL AND lp.author_identity_id = COALESCE(qi.merged_into, k.requester_identity_id)) AS answered,
    l.created_at
FROM support.support_request_links l
JOIN support.support_requests r ON r.id = l.request_id
JOIN support.support_tickets k ON k.id = l.ticket_id
JOIN support.support_identities qi ON qi.id = k.requester_identity_id
LEFT JOIN LATERAL (
    SELECT COALESCE(ai.merged_into, m.author_identity_id) AS author_identity_id
    FROM support.support_messages m
    LEFT JOIN support.support_identities ai ON ai.id = m.author_identity_id
    WHERE m.ticket_id = k.id AND m.visibility = 'public'
    ORDER BY m.seq DESC
    LIMIT 1
) lp ON TRUE
WHERE l.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

RESET ROLE;
