-- ============================================================================
-- 0006: the MCP door (docs/ROADMAP.md AS5; decisions 0001 agent levels, 0006 send hold).
--
-- An agent connection is one OAuth grant (AgentKit.McpOAuth, whose own tables live in the support_oauth schema, made at
-- boot from the package's script), bound to one community, minted by a person who manages it, at a level its
-- managers set: propose, reply or full. It acts as its own identity (subject 'agent:<connection id>' under the
-- community's issuer), so every message and event it causes names it, and staff see "AI" on every message it wrote.
--
-- What it does above its level becomes an approval request pinned to the exact change and to the ticket's last message
-- when it asked; a person approves (seeing anything the requester wrote since) or declines. A reply it sends waits out
-- the community's send hold as a held row of its own: the message is written only when the hold ends (release), so no
-- reader, relay or export ever sees a held or stopped reply. Stop and release lock the same row: one outcome. A delivered
-- reply can't be unread: a person retracts it (tombstone on every surface, the Discord copy deleted by the bot).
--
-- Every agent change is an action with its before and after; a person reverses one in one click (a new event, never an
-- edit of the old). Tickets gain tags (agents suggest them; staff set them) and the requester's "Talk to a person".
-- ============================================================================

SET ROLE support_owner;

-- ----------------------------------------------------------------------------
-- Ticket event kinds: tags, a retracted message, the requester asking for a person.
-- ----------------------------------------------------------------------------
ALTER TABLE support.support_ticket_events DROP CONSTRAINT IF EXISTS support_ticket_events_kind_check;
ALTER TABLE support.support_ticket_events ADD CONSTRAINT support_ticket_events_kind_check CHECK (kind IN (
    'created', 'status', 'priority', 'category', 'assigned', 'reopened', 'reopen_requested', 'reopen_declined',
    'transport_bound', 'transport_unbound', 'legal_hold', 'redacted', 'migrated',
    'tags', 'message_retracted', 'person_requested'));
ALTER TABLE support.support_ticket_events DROP CONSTRAINT IF EXISTS support_ticket_events_audience_by_kind;
ALTER TABLE support.support_ticket_events ADD CONSTRAINT support_ticket_events_audience_by_kind CHECK (
    (audience = 'requester') = (kind IN ('created', 'status', 'reopened', 'reopen_requested', 'reopen_declined', 'redacted',
                                         'message_retracted', 'person_requested')));

CREATE OR REPLACE FUNCTION support.support_event_audience(p_kind TEXT)
RETURNS TEXT
LANGUAGE sql
IMMUTABLE
SET search_path = support, pg_temp
AS $$
    SELECT CASE WHEN p_kind IN ('created', 'status', 'reopened', 'reopen_requested', 'reopen_declined', 'redacted',
                                'message_retracted', 'person_requested')
                THEN 'requester' ELSE 'staff' END;
$$;

-- ----------------------------------------------------------------------------
-- Retracted messages: the row stays (who sent it, who retracted it); every reader sees a tombstone instead.
-- ----------------------------------------------------------------------------
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = 'support.support_messages'::regclass
                   AND attname = 'retracted_at' AND NOT attisdropped) THEN
        ALTER TABLE support.support_messages ADD COLUMN retracted_at TIMESTAMPTZ NULL;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid = 'support.support_messages'::regclass
                   AND attname = 'retracted_by_identity_id' AND NOT attisdropped) THEN
        ALTER TABLE support.support_messages
            ADD COLUMN retracted_by_identity_id UUID NULL REFERENCES support.support_identities (id);
    END IF;
END $$;

-- A message's place, audience and time never change, and a retraction is never taken back.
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
    IF OLD.retracted_at IS NOT NULL AND (NEW.retracted_at IS DISTINCT FROM OLD.retracted_at
                                         OR NEW.retracted_by_identity_id IS DISTINCT FROM OLD.retracted_by_identity_id) THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'retraction_is_permanent';
    END IF;
    RETURN NEW;
END;
$$;

-- The Discord half of a retract: the bot deletes the message it posted (delivered_ref). Channel work, so the Discord
-- application's.
ALTER TABLE support.support_deliveries DROP CONSTRAINT IF EXISTS support_deliveries_kind_check;
ALTER TABLE support.support_deliveries ADD CONSTRAINT support_deliveries_kind_check CHECK (
    kind IN ('channel_message', 'channel_close', 'message_retract', 'user_event', 'staff_event', 'notification'));
ALTER TABLE support.support_deliveries DROP CONSTRAINT IF EXISTS support_deliveries_kind_matches_owner;
ALTER TABLE support.support_deliveries ADD CONSTRAINT support_deliveries_kind_matches_owner CHECK (
    (owner_kind = 'discord_app') = (kind IN ('channel_message', 'channel_close', 'message_retract')));

-- ----------------------------------------------------------------------------
-- Ticket tags: a few short words staff (and, at their level, agents) sort tickets by.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_ticket_tags (
    tenant_id   UUID        NOT NULL,
    ticket_id   UUID        NOT NULL,
    tag         TEXT        NOT NULL,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (ticket_id, tag),
    CONSTRAINT support_ticket_tags_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_ticket_tags_shape CHECK (tag ~ '^[a-z0-9][a-z0-9_-]{0,31}$')
);

SELECT support.support_ensure('ix_support_ticket_tags_tenant_tag',
    'CREATE INDEX ix_support_ticket_tags_tenant_tag ON support.support_ticket_tags (tenant_id, tag)');

-- ----------------------------------------------------------------------------
-- Agent connections and the community's agent settings.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_agent_connections (
    id                      UUID        PRIMARY KEY,
    tenant_id               UUID        NOT NULL REFERENCES support.support_tenants (id),
    -- The identity it acts as: subject 'agent:<id>' under the community's issuer. Never a person's.
    identity_id             UUID        NOT NULL REFERENCES support.support_identities (id),
    label                   TEXT        NOT NULL,
    -- The name on its messages (the client's own name at consent: "Claude"); staff and requesters see it with "AI".
    agent_name              TEXT        NOT NULL,
    client_id               TEXT        NOT NULL,
    oauth_authorization_id  TEXT        NOT NULL,
    level                   TEXT        NOT NULL DEFAULT 'propose',
    -- Read internal notes: NULL follows the level (on at propose, off at reply and full); a manager may set it.
    read_notes              BOOLEAN     NULL,
    created_by_account_id   UUID        NOT NULL REFERENCES support.support_accounts (id),
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_used_at            TIMESTAMPTZ NULL,
    revoked_at              TIMESTAMPTZ NULL,
    revoked_by_account_id   UUID        NULL REFERENCES support.support_accounts (id),
    CONSTRAINT support_agent_connections_tenant_id_unique UNIQUE (tenant_id, id),
    CONSTRAINT support_agent_connections_authorization_unique UNIQUE (oauth_authorization_id),
    CONSTRAINT support_agent_connections_identity_unique UNIQUE (identity_id),
    CONSTRAINT support_agent_connections_level_check CHECK (level IN ('propose', 'reply', 'full')),
    CONSTRAINT support_agent_connections_label_shape CHECK (char_length(btrim(label)) BETWEEN 1 AND 100),
    CONSTRAINT support_agent_connections_name_shape CHECK (char_length(btrim(agent_name)) BETWEEN 1 AND 60),
    CONSTRAINT support_agent_connections_client_length CHECK (char_length(client_id) BETWEEN 1 AND 500),
    CONSTRAINT support_agent_connections_authorization_length CHECK (char_length(oauth_authorization_id) BETWEEN 1 AND 200),
    CONSTRAINT support_agent_connections_revoked_by CHECK (revoked_by_account_id IS NULL OR revoked_at IS NOT NULL)
);

SELECT support.support_ensure('ix_support_agent_connections_live',
    'CREATE INDEX ix_support_agent_connections_live ON support.support_agent_connections (tenant_id) WHERE revoked_at IS NULL');

CREATE TABLE IF NOT EXISTS support.support_agent_settings (
    tenant_id               UUID        PRIMARY KEY REFERENCES support.support_tenants (id),
    -- 0006: an agent's reply waits this long before any transport may take it; 0 sends at once.
    send_hold_seconds       INTEGER     NOT NULL DEFAULT 60,
    -- 0006's scope by category: Reply and Full send on their own only in these; NULL is every category.
    send_category_ids       UUID[]      NULL,
    updated_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_by_account_id   UUID        NULL REFERENCES support.support_accounts (id),
    CONSTRAINT support_agent_settings_hold_range CHECK (send_hold_seconds BETWEEN 0 AND 600),
    CONSTRAINT support_agent_settings_categories_size CHECK (send_category_ids IS NULL OR cardinality(send_category_ids) <= 100)
);

-- ----------------------------------------------------------------------------
-- Approval requests: an agent's change above its level, for a person to approve or decline.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_agent_approvals (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL REFERENCES support.support_tenants (id),
    number                  BIGINT      NOT NULL,
    connection_id           UUID        NOT NULL,
    action                  TEXT        NOT NULL,
    ticket_id               UUID        NULL,
    request_id              UUID        NULL,
    -- The exact change, applied verbatim on approval.
    payload                 JSONB       NOT NULL,
    -- The level the change needs ('person': no level does it on its own, a retract).
    needs                   TEXT        NOT NULL,
    why                     TEXT        NOT NULL,
    -- What the change was asked against: the ticket's last message, status and category; a request's status.
    pinned_seq              BIGINT      NULL,
    pinned_status           TEXT        NULL,
    pinned_category_id      UUID        NULL,
    state                   TEXT        NOT NULL DEFAULT 'waiting',
    -- Why it went stale or failed (a stable code), or what applying it gave.
    outcome                 TEXT        NULL,
    decided_at              TIMESTAMPTZ NULL,
    decided_by_account_id   UUID        NULL REFERENCES support.support_accounts (id),
    decision_note           TEXT        NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_agent_approvals_tenant_number_unique UNIQUE (tenant_id, number),
    CONSTRAINT support_agent_approvals_tenant_id_unique UNIQUE (tenant_id, id),
    CONSTRAINT support_agent_approvals_connection_fk FOREIGN KEY (tenant_id, connection_id)
        REFERENCES support.support_agent_connections (tenant_id, id),
    CONSTRAINT support_agent_approvals_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_agent_approvals_action_check CHECK (action IN (
        'reply', 'ticket_fields', 'close', 'reopen', 'retract', 'file_request', 'triage_request', 'ask_reporter')),
    CONSTRAINT support_agent_approvals_needs_check CHECK (needs IN ('reply', 'full', 'person')),
    CONSTRAINT support_agent_approvals_state_check CHECK (state IN ('waiting', 'approved', 'declined', 'stale', 'failed')),
    CONSTRAINT support_agent_approvals_payload_object CHECK (jsonb_typeof(payload) = 'object'),
    CONSTRAINT support_agent_approvals_decided CHECK ((state = 'waiting') = (decided_at IS NULL)),
    CONSTRAINT support_agent_approvals_why_length CHECK (char_length(why) BETWEEN 1 AND 500),
    CONSTRAINT support_agent_approvals_note_length CHECK (decision_note IS NULL OR char_length(decision_note) <= 2000)
);

SELECT support.support_ensure('ix_support_agent_approvals_waiting',
    'CREATE INDEX ix_support_agent_approvals_waiting ON support.support_agent_approvals (tenant_id, created_at) WHERE state = ''waiting''');
SELECT support.support_ensure('ix_support_agent_approvals_ticket',
    'CREATE INDEX ix_support_agent_approvals_ticket ON support.support_agent_approvals (ticket_id) WHERE ticket_id IS NOT NULL');

-- What an approval asks for never changes after it is made: only its decision does.
CREATE OR REPLACE FUNCTION support.tg_support_agent_approvals_guard()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF (NEW.id, NEW.tenant_id, NEW.number, NEW.connection_id, NEW.action, NEW.ticket_id, NEW.request_id, NEW.payload,
        NEW.needs, NEW.pinned_seq, NEW.pinned_status, NEW.pinned_category_id, NEW.created_at)
       IS DISTINCT FROM
       (OLD.id, OLD.tenant_id, OLD.number, OLD.connection_id, OLD.action, OLD.ticket_id, OLD.request_id, OLD.payload,
        OLD.needs, OLD.pinned_seq, OLD.pinned_status, OLD.pinned_category_id, OLD.created_at) THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'approval_immutable';
    END IF;
    IF OLD.state <> 'waiting' THEN
        RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'approval_decided';
    END IF;
    RETURN NEW;
END;
$$;

SELECT support.support_ensure_trigger('support_agent_approvals', 'trg_support_agent_approvals_guard',
    'CREATE TRIGGER trg_support_agent_approvals_guard BEFORE UPDATE ON support.support_agent_approvals '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_agent_approvals_guard()');

-- ----------------------------------------------------------------------------
-- Held replies: an agent's reply (or question to a request's reporter) waiting out the send hold. The message is
-- written at release, never before; a stopped one stays here as a draft and is never delivered anywhere.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_agent_replies (
    id                      UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    tenant_id               UUID        NOT NULL REFERENCES support.support_tenants (id),
    connection_id           UUID        NOT NULL,
    approval_id             UUID        NULL,
    kind                    TEXT        NOT NULL,
    ticket_id               UUID        NULL,
    request_id              UUID        NULL,
    content                 TEXT        NOT NULL,
    -- Reply: the status the agent set with it (waiting or resolved), applied at release.
    set_status              TEXT        NULL,
    staff_masked            BOOLEAN     NOT NULL DEFAULT FALSE,
    hold_until              TIMESTAMPTZ NOT NULL,
    state                   TEXT        NOT NULL DEFAULT 'held',
    -- Released: the message it became (and for a question, the ticket it opened).
    message_id              UUID        NULL,
    released_ticket_number  BIGINT      NULL,
    -- Failed: why it couldn't go (a stable code). Stopped: who stopped it.
    outcome                 TEXT        NULL,
    stopped_by_account_id   UUID        NULL REFERENCES support.support_accounts (id),
    decided_at              TIMESTAMPTZ NULL,
    fanned_out_at           TIMESTAMPTZ NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_agent_replies_tenant_id_unique UNIQUE (tenant_id, id),
    CONSTRAINT support_agent_replies_connection_fk FOREIGN KEY (tenant_id, connection_id)
        REFERENCES support.support_agent_connections (tenant_id, id),
    CONSTRAINT support_agent_replies_approval_fk FOREIGN KEY (tenant_id, approval_id)
        REFERENCES support.support_agent_approvals (tenant_id, id),
    CONSTRAINT support_agent_replies_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_agent_replies_kind_check CHECK (kind IN ('reply', 'ask')),
    CONSTRAINT support_agent_replies_target CHECK (
        (kind = 'reply' AND ticket_id IS NOT NULL AND request_id IS NULL)
        OR (kind = 'ask' AND request_id IS NOT NULL AND ticket_id IS NULL)),
    CONSTRAINT support_agent_replies_content_length CHECK (char_length(btrim(content)) BETWEEN 1 AND 20000),
    CONSTRAINT support_agent_replies_set_status CHECK (set_status IS NULL OR (kind = 'reply' AND set_status IN ('waiting', 'resolved'))),
    CONSTRAINT support_agent_replies_state_check CHECK (state IN ('held', 'released', 'stopped', 'failed')),
    CONSTRAINT support_agent_replies_released CHECK ((state = 'released') = (message_id IS NOT NULL)),
    CONSTRAINT support_agent_replies_decided CHECK ((state = 'held') = (decided_at IS NULL)),
    CONSTRAINT support_agent_replies_stopped_by CHECK (stopped_by_account_id IS NULL OR state = 'stopped')
);

SELECT support.support_ensure('ix_support_agent_replies_due',
    'CREATE INDEX ix_support_agent_replies_due ON support.support_agent_replies (hold_until) WHERE state = ''held''');
SELECT support.support_ensure('ix_support_agent_replies_unfanned',
    'CREATE INDEX ix_support_agent_replies_unfanned ON support.support_agent_replies (decided_at) '
    || 'WHERE state = ''released'' AND fanned_out_at IS NULL');
SELECT support.support_ensure('ix_support_agent_replies_ticket',
    'CREATE INDEX ix_support_agent_replies_ticket ON support.support_agent_replies (ticket_id) WHERE ticket_id IS NOT NULL');

-- ----------------------------------------------------------------------------
-- Agent actions: every change an agent made, with its before and after, and its reversal by a person. Append-only.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_agent_actions (
    id                  BIGINT      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tenant_id           UUID        NOT NULL,
    connection_id       UUID        NOT NULL,
    approval_id         UUID        NULL,
    kind                TEXT        NOT NULL,
    ticket_id           UUID        NULL,
    request_id          UUID        NULL,
    message_id          UUID        NULL,
    reply_id            UUID        NULL,
    before              JSONB       NOT NULL DEFAULT '{}'::jsonb,
    after               JSONB       NOT NULL DEFAULT '{}'::jsonb,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_agent_actions_connection_fk FOREIGN KEY (tenant_id, connection_id)
        REFERENCES support.support_agent_connections (tenant_id, id),
    CONSTRAINT support_agent_actions_ticket_fk FOREIGN KEY (tenant_id, ticket_id)
        REFERENCES support.support_tickets (tenant_id, id) ON DELETE CASCADE,
    CONSTRAINT support_agent_actions_kind_check CHECK (kind IN (
        'note', 'reply', 'ticket_fields', 'close', 'reopen', 'file_request', 'triage_request', 'ask_reporter'))
);

SELECT support.support_ensure('ix_support_agent_actions_ticket',
    'CREATE INDEX ix_support_agent_actions_ticket ON support.support_agent_actions (ticket_id, id) WHERE ticket_id IS NOT NULL');
SELECT support.support_ensure('ix_support_agent_actions_tenant',
    'CREATE INDEX ix_support_agent_actions_tenant ON support.support_agent_actions (tenant_id, id)');

CREATE TABLE IF NOT EXISTS support.support_agent_action_reversals (
    action_id               BIGINT      PRIMARY KEY REFERENCES support.support_agent_actions (id),
    tenant_id               UUID        NOT NULL,
    reversed_by_account_id  UUID        NULL REFERENCES support.support_accounts (id),
    reversed_by_identity_id UUID        NOT NULL REFERENCES support.support_identities (id),
    -- How: "stopped" (a held reply), "retracted" (a sent one), "reverted" (fields, a note's retract, a request event).
    how                     TEXT        NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_agent_action_reversals_how CHECK (how IN ('stopped', 'retracted', 'reverted'))
);

-- Append-only, as the engine's events: a DELETE only while the tenant is provisioning (a wiped migration).
CREATE OR REPLACE FUNCTION support.tg_support_agent_log_append_only()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    IF TG_OP = 'DELETE' AND EXISTS (SELECT 1 FROM support.support_tenants t WHERE t.id = OLD.tenant_id AND t.state = 'provisioning') THEN
        RETURN OLD;
    END IF;
    RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'events_append_only',
        DETAIL = TG_TABLE_NAME || ' rows are never changed or deleted.';
END;
$$;

SELECT support.support_ensure_trigger('support_agent_actions', 'trg_support_agent_actions_append_only',
    'CREATE TRIGGER trg_support_agent_actions_append_only BEFORE UPDATE OR DELETE ON support.support_agent_actions '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_agent_log_append_only()');
SELECT support.support_ensure_trigger('support_agent_action_reversals', 'trg_support_agent_action_reversals_append_only',
    'CREATE TRIGGER trg_support_agent_action_reversals_append_only BEFORE UPDATE OR DELETE ON support.support_agent_action_reversals '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_agent_log_append_only()');

-- ============================================================================
-- Helpers
-- ============================================================================

-- A live connection of this tenant, locked for a change; anything else is the uniform not-found.
CREATE OR REPLACE FUNCTION support.support_agent_connection(p_tenant_id UUID, p_connection_id UUID)
RETURNS support.support_agent_connections
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_c support_agent_connections;
BEGIN
    SELECT * INTO v_c FROM support_agent_connections c
    WHERE c.id = p_connection_id AND c.tenant_id = p_tenant_id FOR UPDATE;
    IF NOT FOUND OR v_c.revoked_at IS NOT NULL THEN
        PERFORM support_refuse(404, 'connection_not_found');
    END IF;
    RETURN v_c;
END;
$$;

-- The ticket's last message seq (internal notes included, since every staff surface shows them).
CREATE OR REPLACE FUNCTION support.support_ticket_last_seq(p_ticket_id UUID)
RETURNS BIGINT
LANGUAGE sql
STABLE
SET search_path = support, pg_temp
AS $$
    SELECT COALESCE(max(m.seq), 0) FROM support_messages m WHERE m.ticket_id = p_ticket_id;
$$;

CREATE OR REPLACE FUNCTION support.support_ticket_tag_list(p_ticket_id UUID)
RETURNS TEXT[]
LANGUAGE sql
STABLE
SET search_path = support, pg_temp
AS $$
    SELECT COALESCE(array_agg(g.tag ORDER BY g.tag), '{}') FROM support_ticket_tags g WHERE g.ticket_id = p_ticket_id;
$$;

CREATE OR REPLACE FUNCTION support.support_record_agent_action(
    p_tenant_id UUID, p_connection_id UUID, p_approval_id UUID, p_kind TEXT, p_ticket_id UUID, p_request_id UUID,
    p_message_id UUID, p_reply_id UUID, p_before JSONB, p_after JSONB)
RETURNS BIGINT
LANGUAGE sql
SET search_path = support, pg_temp
AS $$
    INSERT INTO support_agent_actions (tenant_id, connection_id, approval_id, kind, ticket_id, request_id, message_id, reply_id, before, after)
    VALUES (p_tenant_id, p_connection_id, p_approval_id, p_kind, p_ticket_id, p_request_id, p_message_id, p_reply_id,
            COALESCE(p_before, '{}'::jsonb), COALESCE(p_after, '{}'::jsonb))
    RETURNING id;
$$;

-- The seq the agent read must still be the ticket's last it can see (public only, unless it reads notes), checked under
-- the ticket's lock so a requester message racing the call can't slip in between its read and its write. NULL: no
-- check (a change a person approved: they saw the ticket).
CREATE OR REPLACE FUNCTION support.support_agent_require_fresh(
    p_connection support.support_agent_connections, p_ticket_id UUID, p_read_seq BIGINT)
RETURNS VOID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_last BIGINT;
BEGIN
    IF p_read_seq IS NULL THEN RETURN; END IF;
    SELECT COALESCE(max(m.seq), 0) INTO v_last FROM support_messages m
    WHERE m.ticket_id = p_ticket_id
      AND (m.visibility = 'public' OR COALESCE(p_connection.read_notes, p_connection.level = 'propose'));
    IF v_last > p_read_seq THEN
        PERFORM support_refuse(409, 'stale_read', v_last::text);
    END IF;
END;
$$;

-- ============================================================================
-- Tags and "Talk to a person"
-- ============================================================================

-- Replaces a ticket's tags (lower-cased, deduplicated, at most 10); a 'tags' event when they changed.
CREATE OR REPLACE FUNCTION support.fn_support_set_ticket_tags(
    p_tenant_id UUID, p_number BIGINT, p_actor_identity_id UUID, p_tags TEXT[], p_via_caller TEXT DEFAULT NULL)
RETURNS TABLE (tags TEXT[], changed BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t     support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k     support_tickets;
    v_old   TEXT[];
    v_new   TEXT[];
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    v_k := support_ticket_for_update(v_t.id, p_number);
    SELECT COALESCE(array_agg(DISTINCT lower(btrim(x)) ORDER BY lower(btrim(x))), '{}') INTO v_new
    FROM unnest(COALESCE(p_tags, '{}')) x WHERE btrim(x) <> '';
    IF cardinality(v_new) > 10 THEN
        PERFORM support_refuse(422, 'tags_invalid', 'At most 10 tags.');
    END IF;
    IF EXISTS (SELECT 1 FROM unnest(v_new) x WHERE x !~ '^[a-z0-9][a-z0-9_-]{0,31}$') THEN
        PERFORM support_refuse(422, 'tags_invalid', 'A tag is up to 32 letters, digits, - and _.');
    END IF;
    v_old := support_ticket_tag_list(v_k.id);
    IF v_old = v_new THEN
        RETURN QUERY SELECT v_new, FALSE;
        RETURN;
    END IF;
    DELETE FROM support_ticket_tags g WHERE g.ticket_id = v_k.id AND NOT (g.tag = ANY (v_new));
    INSERT INTO support_ticket_tags (tenant_id, ticket_id, tag)
    SELECT v_t.id, v_k.id, x FROM unnest(v_new) x ON CONFLICT DO NOTHING;
    UPDATE support_tickets k SET updated_at = NOW() WHERE k.id = v_k.id;
    PERFORM support_add_event(v_t.id, v_k.id, 'tags', p_actor_identity_id, p_via_caller,
                              array_to_string(v_old, ','), array_to_string(v_new, ','), NULL);
    RETURN QUERY SELECT v_new, TRUE;
END;
$$;

-- The requester asks for a person: staff see it, and agents stop sending on the ticket until a person replies. Once
-- per wait (a second press while it stands changes nothing).
CREATE OR REPLACE FUNCTION support.fn_support_request_person(p_tenant_id UUID, p_number BIGINT, p_requester_identity_id UUID)
RETURNS BOOLEAN
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k support_tickets;
BEGIN
    PERFORM support_require_identity(v_t, p_requester_identity_id);
    v_k := support_ticket_for_update(v_t.id, p_number);
    IF v_k.requester_identity_id <> p_requester_identity_id THEN
        PERFORM support_refuse(404, 'ticket_not_found');
    END IF;
    IF v_k.status = 'closed' THEN
        PERFORM support_refuse(409, 'ticket_closed');
    END IF;
    IF support_person_requested(v_k.id) THEN
        RETURN FALSE;
    END IF;
    PERFORM support_add_event(v_t.id, v_k.id, 'person_requested', p_requester_identity_id, NULL, NULL, NULL, NULL);
    UPDATE support_tickets k SET updated_at = NOW() WHERE k.id = v_k.id;
    RETURN TRUE;
END;
$$;

-- Whether the requester's "Talk to a person" stands: asked, and no person on staff has replied publicly since.
CREATE OR REPLACE FUNCTION support.support_person_requested(p_ticket_id UUID)
RETURNS BOOLEAN
LANGUAGE sql
STABLE
SET search_path = support, pg_temp
AS $$
    SELECT EXISTS (
        SELECT 1 FROM (SELECT max(e.created_at) AS asked_at FROM support_ticket_events e
                       WHERE e.ticket_id = p_ticket_id AND e.kind = 'person_requested') p
        WHERE p.asked_at IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM support_messages m
                          WHERE m.ticket_id = p_ticket_id AND m.author_role = 'staff' AND m.visibility = 'public'
                            AND NOT m.is_assistant AND m.created_at >= p.asked_at));
$$;

-- ============================================================================
-- Connections
-- ============================================================================

-- A connection behind a grant a manager of the community just approved on the consent page: at propose, as its own
-- identity. Refused (not found) unless the account manages a live community tenant.
CREATE OR REPLACE FUNCTION support.fn_support_create_agent_connection(
    p_tenant_id UUID, p_connection_id UUID, p_account_id UUID, p_label TEXT, p_agent_name TEXT, p_client_id TEXT,
    p_authorization_id TEXT)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t         support_tenants := support_managed_community(p_tenant_id, p_account_id);
    v_identity  UUID;
    v_name      TEXT := left(btrim(regexp_replace(COALESCE(p_agent_name, ''), '[[:cntrl:]]', '', 'g')), 60);
    v_label     TEXT := left(btrim(regexp_replace(COALESCE(p_label, ''), '[[:cntrl:]]', '', 'g')), 100);
BEGIN
    IF v_t.state <> 'active' THEN
        PERFORM support_refuse(409, 'tenant_not_active');
    END IF;
    IF v_t.identity_issuer IS NULL THEN
        PERFORM support_refuse(409, 'tenant_not_active');
    END IF;
    IF p_connection_id IS NULL OR p_authorization_id IS NULL OR btrim(COALESCE(p_client_id, '')) = '' THEN
        PERFORM support_refuse(422, 'connection_invalid');
    END IF;
    IF v_name = '' THEN v_name := 'AI agent'; END IF;
    IF v_label = '' THEN v_label := v_name; END IF;
    INSERT INTO support_identities (issuer, subject, display_name, display_refreshed_at)
    VALUES (v_t.identity_issuer, 'agent:' || p_connection_id::text, v_name, NOW())
    RETURNING id INTO v_identity;
    INSERT INTO support_agent_connections (id, tenant_id, identity_id, label, agent_name, client_id, oauth_authorization_id,
                                           level, created_by_account_id)
    VALUES (p_connection_id, v_t.id, v_identity, v_label, v_name, left(p_client_id, 500), p_authorization_id, 'propose', p_account_id);
    RETURN p_connection_id;
END;
$$;

-- What an MCP call runs as, read fresh on every call: NULL unless the connection is live, its grant is this one, its
-- community is active, and the person who connected it still manages that community. Notes when it was last used (at
-- most once a minute).
CREATE OR REPLACE FUNCTION support.fn_support_resolve_agent_connection(p_connection_id UUID, p_authorization_id TEXT)
RETURNS TABLE (connection_id UUID, tenant_id UUID, tenant_key TEXT, identity_id UUID, level TEXT, read_notes BOOLEAN,
               agent_name TEXT, label TEXT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_c support_agent_connections;
    v_t support_tenants;
BEGIN
    SELECT * INTO v_c FROM support_agent_connections c
    WHERE c.id = p_connection_id AND c.oauth_authorization_id = p_authorization_id AND c.revoked_at IS NULL;
    IF NOT FOUND THEN RETURN; END IF;
    SELECT * INTO v_t FROM support_tenants t WHERE t.id = v_c.tenant_id;
    IF v_t.state <> 'active' OR v_t.kind <> 'community' OR NOT support_can_manage(v_t.id, v_c.created_by_account_id) THEN
        RETURN;
    END IF;
    UPDATE support_agent_connections c SET last_used_at = NOW()
    WHERE c.id = v_c.id AND (c.last_used_at IS NULL OR c.last_used_at < NOW() - interval '1 minute');
    RETURN QUERY SELECT v_c.id, v_t.id, v_t.key, v_c.identity_id, v_c.level,
                        COALESCE(v_c.read_notes, v_c.level = 'propose'), v_c.agent_name, v_c.label;
END;
$$;

-- Why a grant's connection refuses (for the 401's reason): revoked, its person no longer manages, or unknown.
CREATE OR REPLACE FUNCTION support.fn_support_agent_connection_refusal(p_authorization_id TEXT)
RETURNS TEXT
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_c support_agent_connections;
    v_t support_tenants;
BEGIN
    SELECT * INTO v_c FROM support_agent_connections c WHERE c.oauth_authorization_id = p_authorization_id;
    IF NOT FOUND THEN RETURN NULL; END IF;
    IF v_c.revoked_at IS NOT NULL THEN RETURN 'connection_revoked'; END IF;
    SELECT * INTO v_t FROM support_tenants t WHERE t.id = v_c.tenant_id;
    IF v_t.state <> 'active' THEN RETURN 'community_not_active'; END IF;
    IF NOT support_can_manage(v_t.id, v_c.created_by_account_id) THEN RETURN 'connector_left'; END IF;
    RETURN NULL;
END;
$$;

-- A manager sets a connection's level (Full only with the plain-words confirmation) and its Read internal notes switch
-- (NULL keeps it). A level never changes from a tool: only this, called by a signed-in manager.
CREATE OR REPLACE FUNCTION support.fn_support_set_agent_connection(
    p_tenant_id UUID, p_account_id UUID, p_connection_id UUID, p_level TEXT, p_confirm_full BOOLEAN, p_read_notes BOOLEAN,
    p_set_read_notes BOOLEAN, p_label TEXT)
RETURNS TEXT
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t     support_tenants := support_managed_community(p_tenant_id, p_account_id);
    v_c     support_agent_connections := support_agent_connection(v_t.id, p_connection_id);
    v_label TEXT := NULLIF(left(btrim(regexp_replace(COALESCE(p_label, ''), '[[:cntrl:]]', '', 'g')), 100), '');
BEGIN
    IF p_level IS NOT NULL AND p_level NOT IN ('propose', 'reply', 'full') THEN
        PERFORM support_refuse(422, 'level_invalid');
    END IF;
    IF p_level = 'full' AND v_c.level <> 'full' AND NOT COALESCE(p_confirm_full, FALSE) THEN
        PERFORM support_refuse(409, 'full_needs_confirmation',
            'This agent will send replies, close and assign tickets without asking you. You can stop a reply during the hold, and undo everything except a reply someone has already read.');
    END IF;
    UPDATE support_agent_connections c
    SET level = COALESCE(p_level, c.level),
        read_notes = CASE WHEN COALESCE(p_set_read_notes, FALSE) THEN p_read_notes ELSE c.read_notes END,
        label = COALESCE(v_label, c.label),
        updated_at = NOW()
    WHERE c.id = v_c.id;
    RETURN COALESCE(p_level, v_c.level);
END;
$$;

-- Revokes a connection (a manager). Answers its OAuth authorization id, for the caller to revoke the grant's tokens too.
CREATE OR REPLACE FUNCTION support.fn_support_revoke_agent_connection(p_tenant_id UUID, p_account_id UUID, p_connection_id UUID)
RETURNS TEXT
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_managed_community(p_tenant_id, p_account_id);
    v_c support_agent_connections := support_agent_connection(v_t.id, p_connection_id);
BEGIN
    UPDATE support_agent_connections c
    SET revoked_at = NOW(), revoked_by_account_id = p_account_id, updated_at = NOW()
    WHERE c.id = v_c.id;
    RETURN v_c.oauth_authorization_id;
END;
$$;

-- The community's agent settings (a manager): the send hold (0 to 600 s) and the categories where Reply and Full send
-- on their own (NULL: every one; p_set_categories FALSE keeps them).
CREATE OR REPLACE FUNCTION support.fn_support_set_agent_settings(
    p_tenant_id UUID, p_account_id UUID, p_send_hold_seconds INTEGER, p_set_categories BOOLEAN, p_category_ids UUID[])
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_managed_community(p_tenant_id, p_account_id);
BEGIN
    IF p_send_hold_seconds IS NOT NULL AND p_send_hold_seconds NOT BETWEEN 0 AND 600 THEN
        PERFORM support_refuse(422, 'hold_invalid', 'The hold is 0 to 600 seconds.');
    END IF;
    IF COALESCE(p_set_categories, FALSE) AND p_category_ids IS NOT NULL AND EXISTS (
        SELECT 1 FROM unnest(p_category_ids) x
        WHERE NOT EXISTS (SELECT 1 FROM support_categories c WHERE c.tenant_id = v_t.id AND c.id = x)) THEN
        PERFORM support_refuse(422, 'category_invalid');
    END IF;
    INSERT INTO support_agent_settings (tenant_id, send_hold_seconds, send_category_ids, updated_by_account_id)
    VALUES (v_t.id, COALESCE(p_send_hold_seconds, 60), CASE WHEN COALESCE(p_set_categories, FALSE) THEN p_category_ids END, p_account_id)
    ON CONFLICT (tenant_id) DO UPDATE
    SET send_hold_seconds = COALESCE(p_send_hold_seconds, support_agent_settings.send_hold_seconds),
        send_category_ids = CASE WHEN COALESCE(p_set_categories, FALSE) THEN p_category_ids ELSE support_agent_settings.send_category_ids END,
        updated_at = NOW(),
        updated_by_account_id = p_account_id;
END;
$$;

-- ============================================================================
-- Approvals
-- ============================================================================

-- An agent's change above its level becomes a waiting request, pinned to the ticket's last message, status and
-- category (or the request's status). p_number names the ticket, or the request for a request's action.
CREATE OR REPLACE FUNCTION support.fn_support_create_agent_approval(
    p_tenant_id UUID, p_connection_id UUID, p_action TEXT, p_ticket_number BIGINT, p_request_number BIGINT,
    p_payload JSONB, p_needs TEXT, p_why TEXT, p_read_seq BIGINT DEFAULT NULL)
RETURNS TABLE (number BIGINT, approval_id UUID, pinned_seq BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_c      support_agent_connections := support_agent_connection(v_t.id, p_connection_id);
    v_k      support_tickets;
    v_r      support_requests;
    v_number BIGINT;
    v_id     UUID;
    v_seq    BIGINT;
BEGIN
    IF p_ticket_number IS NOT NULL THEN
        v_k := support_ticket_for_update(v_t.id, p_ticket_number);
        -- Pinned to what the agent read (checked fresh under the lock), so a requester message racing the call is
        -- after the pin and the approver sees it.
        PERFORM support_agent_require_fresh(v_c, v_k.id, p_read_seq);
        v_seq := COALESCE(p_read_seq, support_ticket_last_seq(v_k.id));
    END IF;
    IF p_request_number IS NOT NULL THEN
        v_r := support_request_for_update(v_t.id, p_request_number);
    END IF;
    PERFORM pg_advisory_xact_lock(hashtext('support_agent_approvals'), hashtext(v_t.id::text));
    SELECT COALESCE(max(a.number), 0) + 1 INTO v_number FROM support_agent_approvals a WHERE a.tenant_id = v_t.id;
    INSERT INTO support_agent_approvals (tenant_id, number, connection_id, action, ticket_id, request_id, payload, needs, why,
                                         pinned_seq, pinned_status, pinned_category_id)
    VALUES (v_t.id, v_number, v_c.id, p_action, v_k.id, v_r.id, COALESCE(p_payload, '{}'::jsonb), p_needs, left(p_why, 500),
            v_seq, COALESCE(v_k.status, v_r.status), v_k.category_id)
    RETURNING id INTO v_id;
    RETURN QUERY SELECT v_number, v_id, v_seq;
END;
$$;

-- A person decides: decline (any time while waiting), or approve. Approve checks the pin first: a request whose
-- ticket closed or moved category, or whose request moved on, goes stale (says so, applies nothing); a requester
-- message after the pin that the approver hasn't seen (seq above p_seen_seq) refuses 409 requester_wrote_since, so the
-- person reads it and chooses again. Approve marks it approved here; the caller applies the payload in the same
-- transaction (SupportAgentStore.ApproveAsync), or the whole decision rolls back.
CREATE OR REPLACE FUNCTION support.fn_support_decide_agent_approval(
    p_tenant_id UUID, p_number BIGINT, p_account_id UUID, p_approve BOOLEAN, p_seen_seq BIGINT, p_note TEXT)
RETURNS TABLE (state TEXT, action TEXT, payload JSONB, connection_id UUID, approval_id UUID, ticket_number BIGINT,
               request_number BIGINT, outcome TEXT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t     support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_a     support_agent_approvals;
    v_k     support_tickets;
    v_r     support_requests;
    v_stale TEXT;
    v_new   BIGINT;
BEGIN
    SELECT * INTO v_a FROM support_agent_approvals a WHERE a.tenant_id = v_t.id AND a.number = p_number FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'approval_not_found');
    END IF;
    IF v_a.state <> 'waiting' THEN
        PERFORM support_refuse(409, 'approval_decided', v_a.state);
    END IF;
    IF p_note IS NOT NULL AND char_length(p_note) > 2000 THEN
        PERFORM support_refuse(422, 'note_invalid');
    END IF;
    IF v_a.ticket_id IS NOT NULL THEN
        SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_a.ticket_id FOR UPDATE;
    END IF;
    IF v_a.request_id IS NOT NULL THEN
        SELECT * INTO v_r FROM support_requests r WHERE r.id = v_a.request_id FOR UPDATE;
    END IF;

    IF NOT COALESCE(p_approve, FALSE) THEN
        UPDATE support_agent_approvals a
        SET state = 'declined', decided_at = NOW(), decided_by_account_id = p_account_id, decision_note = NULLIF(btrim(p_note), '')
        WHERE a.id = v_a.id;
        RETURN QUERY SELECT 'declined'::text, v_a.action, v_a.payload, v_a.connection_id, v_a.id, v_k.number, v_r.number, NULL::text;
        RETURN;
    END IF;

    -- Stale: the ticket closed (for anything but a reopen) or moved to another category; the request moved on.
    IF v_k.id IS NOT NULL THEN
        IF v_k.status = 'closed' AND v_a.action NOT IN ('reopen', 'retract') THEN
            v_stale := 'ticket_closed';
        ELSIF v_k.category_id IS DISTINCT FROM v_a.pinned_category_id THEN
            v_stale := 'ticket_moved';
        END IF;
    END IF;
    IF v_stale IS NULL AND v_r.id IS NOT NULL AND (v_r.status IS DISTINCT FROM v_a.pinned_status OR v_r.duplicate_of_id IS NOT NULL) THEN
        v_stale := 'request_moved';
    END IF;
    IF v_stale IS NULL AND v_a.connection_id IS NOT NULL
       AND EXISTS (SELECT 1 FROM support_agent_connections c WHERE c.id = v_a.connection_id AND c.revoked_at IS NOT NULL) THEN
        v_stale := 'connection_revoked';
    END IF;
    -- Its connector no longer manages the community: the agent's calls are refused, so is what it asked for.
    IF v_stale IS NULL AND EXISTS (SELECT 1 FROM support_agent_connections c WHERE c.id = v_a.connection_id
                                   AND NOT support_can_manage(v_t.id, c.created_by_account_id)) THEN
        v_stale := 'connector_left';
    END IF;
    IF v_stale IS NOT NULL THEN
        UPDATE support_agent_approvals a
        SET state = 'stale', outcome = v_stale, decided_at = NOW(), decided_by_account_id = p_account_id,
            decision_note = NULLIF(btrim(p_note), '')
        WHERE a.id = v_a.id;
        RETURN QUERY SELECT 'stale'::text, v_a.action, v_a.payload, v_a.connection_id, v_a.id, v_k.number, v_r.number, v_stale;
        RETURN;
    END IF;

    -- The requester (or a participant) wrote after the pin, and the approver hasn't seen it.
    IF v_k.id IS NOT NULL THEN
        SELECT max(m.seq) INTO v_new FROM support_messages m
        WHERE m.ticket_id = v_k.id AND m.visibility = 'public' AND m.author_role IN ('requester', 'participant')
          AND m.seq > COALESCE(v_a.pinned_seq, 0) AND m.seq > COALESCE(p_seen_seq, 0);
        IF v_new IS NOT NULL THEN
            PERFORM support_refuse(409, 'requester_wrote_since', v_new::text);
        END IF;
    END IF;

    UPDATE support_agent_approvals a
    SET state = 'approved', decided_at = NOW(), decided_by_account_id = p_account_id, decision_note = NULLIF(btrim(p_note), '')
    WHERE a.id = v_a.id;
    RETURN QUERY SELECT 'approved'::text, v_a.action, v_a.payload, v_a.connection_id, v_a.id, v_k.number, v_r.number, NULL::text;
END;
$$;

-- ============================================================================
-- Agent writes. Each applies through the engine's own functions as the agent's identity (via_caller 'agent') and
-- records the action with its before and after, in one transaction.
-- ============================================================================

-- An internal note.
CREATE OR REPLACE FUNCTION support.fn_support_agent_note(
    p_tenant_id UUID, p_connection_id UUID, p_approval_id UUID, p_number BIGINT, p_content TEXT, p_read_seq BIGINT DEFAULT NULL)
RETURNS TABLE (message_id UUID, seq BIGINT, action_id BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t   support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_c   support_agent_connections := support_agent_connection(v_t.id, p_connection_id);
    v_k   support_tickets := support_ticket_for_update(v_t.id, p_number);
    v_m   RECORD;
    v_act BIGINT;
BEGIN
    PERFORM support_agent_require_fresh(v_c, v_k.id, p_read_seq);
    SELECT * INTO v_m FROM fn_support_add_message(
        p_tenant_id => v_t.id, p_number => p_number, p_author_identity_id => v_c.identity_id, p_author_role => 'staff',
        p_visibility => 'internal', p_content => p_content, p_origin => 'web', p_is_assistant => TRUE, p_via_caller => 'agent');
    v_act := support_record_agent_action(v_t.id, v_c.id, p_approval_id, 'note', v_k.id, NULL, v_m.message_id, NULL,
                                         NULL, jsonb_build_object('seq', v_m.seq));
    RETURN QUERY SELECT v_m.message_id, v_m.seq, v_act;
END;
$$;

-- Status, priority, category, tags and assignee in one change (NULL keeps a field; p_set_category / p_set_assignee
-- with a NULL value clears it). A status of closed is a close; leaving closed is a reopen.
CREATE OR REPLACE FUNCTION support.fn_support_agent_ticket_fields(
    p_tenant_id UUID, p_connection_id UUID, p_approval_id UUID, p_number BIGINT, p_status TEXT, p_priority TEXT,
    p_set_category BOOLEAN, p_category_id UUID, p_tags TEXT[], p_set_assignee BOOLEAN, p_assignee_identity_id UUID,
    p_read_seq BIGINT DEFAULT NULL)
RETURNS TABLE (action_id BIGINT, status_changed BOOLEAN, ticket_status TEXT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_c      support_agent_connections := support_agent_connection(v_t.id, p_connection_id);
    v_k      support_tickets := support_ticket_for_update(v_t.id, p_number);
    v_after  support_tickets;
    v_before JSONB;
    v_afterj JSONB;
    v_kind   TEXT := 'ticket_fields';
    v_act    BIGINT;
BEGIN
    PERFORM support_agent_require_fresh(v_c, v_k.id, p_read_seq);
    v_before := jsonb_build_object('status', v_k.status, 'priority', v_k.priority, 'category_id', v_k.category_id,
                                   'tags', to_jsonb(support_ticket_tag_list(v_k.id)), 'assignee_identity_id', v_k.assignee_identity_id);
    IF COALESCE(p_set_category, FALSE) AND p_category_id IS DISTINCT FROM v_k.category_id THEN
        PERFORM fn_support_set_category(v_t.id, p_number, v_c.identity_id, p_category_id, 'agent');
    END IF;
    IF p_priority IS NOT NULL AND p_priority <> v_k.priority THEN
        PERFORM fn_support_set_priority(v_t.id, p_number, v_c.identity_id, p_priority, 'agent');
    END IF;
    IF p_tags IS NOT NULL THEN
        PERFORM fn_support_set_ticket_tags(v_t.id, p_number, v_c.identity_id, p_tags, 'agent');
    END IF;
    IF COALESCE(p_set_assignee, FALSE) THEN
        IF p_assignee_identity_id IS NOT NULL AND NOT EXISTS (
            SELECT 1 FROM support_identities i
            JOIN support_community_members m ON m.tenant_id = v_t.id AND m.account_id::text = i.subject
            WHERE i.id = p_assignee_identity_id AND i.issuer = v_t.identity_issuer) THEN
            PERFORM support_refuse(409, 'assignee_not_staff');
        END IF;
        IF p_assignee_identity_id IS DISTINCT FROM v_k.assignee_identity_id THEN
            PERFORM fn_support_assign(v_t.id, p_number, v_c.identity_id, p_assignee_identity_id, 'agent');
        END IF;
    END IF;
    IF p_status IS NOT NULL THEN
        SELECT * INTO v_after FROM support_tickets k WHERE k.id = v_k.id;
        IF p_status <> v_after.status THEN
            IF v_after.status = 'closed' THEN
                PERFORM fn_support_reopen(v_t.id, p_number, v_c.identity_id, 'Reopened by an AI agent', 'agent');
                v_kind := 'reopen';
                SELECT * INTO v_after FROM support_tickets k WHERE k.id = v_k.id;
            END IF;
            IF p_status <> v_after.status THEN
                PERFORM fn_support_set_status(v_t.id, p_number, v_c.identity_id, 'staff', p_status, 'agent');
                IF p_status = 'closed' THEN v_kind := 'close'; END IF;
            END IF;
        END IF;
    END IF;
    SELECT * INTO v_after FROM support_tickets k WHERE k.id = v_k.id;
    v_afterj := jsonb_build_object('status', v_after.status, 'priority', v_after.priority, 'category_id', v_after.category_id,
                                   'tags', to_jsonb(support_ticket_tag_list(v_k.id)), 'assignee_identity_id', v_after.assignee_identity_id);
    v_act := support_record_agent_action(v_t.id, v_c.id, p_approval_id, v_kind, v_k.id, NULL, NULL, NULL, v_before, v_afterj);
    RETURN QUERY SELECT v_act, v_after.status <> v_k.status, v_after.status;
END;
$$;

-- A reply (or a question to a request's reporter) into the hold: it waits until hold_until, then the release writes it.
-- p_hold_seconds NULL takes the community's setting.
CREATE OR REPLACE FUNCTION support.fn_support_hold_agent_reply(
    p_tenant_id UUID, p_connection_id UUID, p_approval_id UUID, p_kind TEXT, p_ticket_number BIGINT, p_request_number BIGINT,
    p_content TEXT, p_set_status TEXT, p_read_seq BIGINT DEFAULT NULL)
RETURNS TABLE (reply_id UUID, hold_until TIMESTAMPTZ, action_id BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_c      support_agent_connections := support_agent_connection(v_t.id, p_connection_id);
    v_k      support_tickets;
    v_r      support_requests;
    v_hold   INTEGER;
    v_until  TIMESTAMPTZ;
    v_id     UUID;
    v_masked BOOLEAN := FALSE;
    v_act    BIGINT;
BEGIN
    IF p_kind NOT IN ('reply', 'ask') THEN
        PERFORM support_refuse(422, 'reply_invalid');
    END IF;
    IF COALESCE(btrim(p_content), '') = '' OR char_length(p_content) > 20000 THEN
        PERFORM support_refuse(422, 'content_required');
    END IF;
    IF p_kind = 'reply' THEN
        v_k := support_ticket_for_update(v_t.id, p_ticket_number);
        IF v_k.status = 'closed' THEN
            PERFORM support_refuse(409, 'ticket_closed');
        END IF;
        IF v_k.redacted_at IS NOT NULL THEN
            PERFORM support_refuse(409, 'ticket_redacted');
        END IF;
        PERFORM support_agent_require_fresh(v_c, v_k.id, p_read_seq);
        -- Staff hidden on this ticket: the agent's reply is signed "Support Team" too (with its AI label).
        v_masked := v_k.identity_mode IN ('staff_hidden', 'both_hidden');
    ELSE
        v_r := support_request_for_update(v_t.id, p_request_number);
        PERFORM support_request_not_merged(v_r);
    END IF;
    IF p_set_status IS NOT NULL AND (p_kind <> 'reply' OR p_set_status NOT IN ('waiting', 'resolved')) THEN
        PERFORM support_refuse(422, 'status_invalid');
    END IF;
    SELECT s.send_hold_seconds INTO v_hold FROM support_agent_settings s WHERE s.tenant_id = v_t.id;
    v_until := clock_timestamp() + make_interval(secs => COALESCE(v_hold, 60));
    INSERT INTO support_agent_replies (tenant_id, connection_id, approval_id, kind, ticket_id, request_id, content, set_status,
                                       staff_masked, hold_until)
    VALUES (v_t.id, v_c.id, p_approval_id, p_kind, v_k.id, v_r.id, btrim(p_content), p_set_status, v_masked, v_until)
    RETURNING id INTO v_id;
    v_act := support_record_agent_action(v_t.id, v_c.id, p_approval_id, CASE WHEN p_kind = 'reply' THEN 'reply' ELSE 'ask_reporter' END,
                                         v_k.id, v_r.id, NULL, v_id, NULL, jsonb_build_object('hold_until', v_until));
    RETURN QUERY SELECT v_id, v_until, v_act;
END;
$$;

-- Stop, as the hold runs: a held reply becomes a stopped draft and is never delivered. Answers the reply's state after
-- the call: 'stopped' (this call or an earlier one), or 'released' / 'failed' when it had already gone or ended. Locks the
-- row the release locks, so exactly one of them wins.
CREATE OR REPLACE FUNCTION support.fn_support_stop_agent_reply(
    p_tenant_id UUID, p_reply_id UUID, p_actor_identity_id UUID, p_account_id UUID)
RETURNS TEXT
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_h support_agent_replies;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    SELECT * INTO v_h FROM support_agent_replies h WHERE h.id = p_reply_id AND h.tenant_id = v_t.id FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'reply_not_found');
    END IF;
    IF v_h.state <> 'held' THEN
        RETURN v_h.state;
    END IF;
    UPDATE support_agent_replies h
    SET state = 'stopped', stopped_by_account_id = p_account_id, decided_at = NOW()
    WHERE h.id = v_h.id;
    INSERT INTO support_agent_action_reversals (action_id, tenant_id, reversed_by_account_id, reversed_by_identity_id, how)
    SELECT a.id, v_t.id, p_account_id, p_actor_identity_id, 'stopped'
    FROM support_agent_actions a
    WHERE a.reply_id = v_h.id AND a.tenant_id = v_t.id
    ON CONFLICT (action_id) DO NOTHING;
    RETURN 'stopped';
END;
$$;

-- The release: a held reply whose hold has ended is written as the agent's message (AI-labelled, idempotent per held
-- row), its status applied; or ends 'failed' with why (the ticket closed, the connection was revoked, the request was
-- merged away). Answers the state and what it became; a row not yet due, or decided already, is answered as it stands.
CREATE OR REPLACE FUNCTION support.fn_support_release_agent_reply(p_tenant_id UUID, p_reply_id UUID)
RETURNS TABLE (state TEXT, ticket_number BIGINT, message_id UUID, outcome TEXT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_h      support_agent_replies;
    v_c      support_agent_connections;
    v_number BIGINT;
    v_msg    UUID;
    v_ask    RECORD;
    v_fail   TEXT;
    v_status TEXT;
    v_scope  UUID[];
BEGIN
    SELECT * INTO v_h FROM support_agent_replies h WHERE h.id = p_reply_id AND h.tenant_id = v_t.id FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'reply_not_found');
    END IF;
    IF v_h.state <> 'held' OR v_h.hold_until > clock_timestamp() THEN
        RETURN QUERY SELECT v_h.state, COALESCE(v_h.released_ticket_number, (SELECT k.number FROM support_tickets k WHERE k.id = v_h.ticket_id)),
                            v_h.message_id, v_h.outcome;
        RETURN;
    END IF;
    SELECT * INTO v_c FROM support_agent_connections c WHERE c.id = v_h.connection_id;
    -- What the hold was for: anything that changed during it and would refuse the send now ends it, unsent. A reply a
    -- person approved keeps their word on the level and the send scope, and on a "Talk to a person" pressed before they
    -- approved; one pressed after stops it.
    SELECT s.send_category_ids INTO v_scope FROM support_agent_settings s WHERE s.tenant_id = v_t.id;
    IF v_c.revoked_at IS NOT NULL THEN
        v_fail := 'connection_revoked';
    ELSIF v_t.state <> 'active' THEN
        v_fail := 'tenant_not_active';
    ELSIF NOT support_can_manage(v_t.id, v_c.created_by_account_id) THEN
        v_fail := 'connector_left';
    ELSIF v_h.kind = 'reply' AND EXISTS (SELECT 1 FROM support_tickets k WHERE k.id = v_h.ticket_id AND k.redacted_at IS NOT NULL) THEN
        v_fail := 'ticket_redacted';
    ELSIF v_h.kind = 'reply' AND support_person_requested(v_h.ticket_id)
          -- A reply a person approved after the requester asked for one is that person's answer to the ask.
          AND (v_h.approval_id IS NULL OR (SELECT max(e.created_at) FROM support_ticket_events e
                                           WHERE e.ticket_id = v_h.ticket_id AND e.kind = 'person_requested')
                                          > (SELECT a.decided_at FROM support_agent_approvals a WHERE a.id = v_h.approval_id)) THEN
        v_fail := 'person_requested';
    ELSIF v_h.approval_id IS NULL AND v_c.level = 'propose' THEN
        v_fail := 'level_lowered';
    ELSIF v_h.approval_id IS NULL AND v_scope IS NOT NULL AND (v_h.kind = 'ask'
          OR NOT EXISTS (SELECT 1 FROM support_tickets k WHERE k.id = v_h.ticket_id AND k.category_id = ANY (v_scope))) THEN
        v_fail := 'outside_send_scope';
    END IF;

    IF v_fail IS NULL THEN
        BEGIN
            IF v_h.kind = 'reply' THEN
                SELECT k.number INTO v_number FROM support_tickets k WHERE k.id = v_h.ticket_id;
                SELECT m.message_id INTO v_msg FROM fn_support_add_message(
                    p_tenant_id => v_t.id, p_number => v_number, p_author_identity_id => v_c.identity_id,
                    p_author_role => 'staff', p_visibility => 'public', p_content => v_h.content, p_origin => 'web',
                    p_client_message_id => 'agent:' || v_h.id::text, p_staff_masked => v_h.staff_masked,
                    p_is_assistant => TRUE, p_via_caller => 'agent') m;
                -- As a staff reply moves it: open goes in progress; the status the agent set with it (waiting: it asked
                -- something; resolved) after that. A status the ticket can't take now is left as it is: the reply went.
                SELECT k.status INTO v_status FROM support_tickets k WHERE k.id = v_h.ticket_id;
                BEGIN
                    IF v_status = 'open' AND COALESCE(v_h.set_status, 'waiting') = 'waiting' THEN
                        PERFORM fn_support_set_status(v_t.id, v_number, v_c.identity_id, 'staff', 'in_progress', 'agent');
                    END IF;
                    IF v_h.set_status IS NOT NULL THEN
                        PERFORM fn_support_set_status(v_t.id, v_number, v_c.identity_id, 'staff', v_h.set_status, 'agent');
                    END IF;
                EXCEPTION WHEN SQLSTATE 'SU409' OR SQLSTATE 'SU422' THEN
                    NULL;
                END;
            ELSE
                SELECT * INTO v_ask FROM fn_support_ask_request_reporter(
                    p_tenant_id => v_t.id, p_number => (SELECT r.number FROM support_requests r WHERE r.id = v_h.request_id),
                    p_actor_identity_id => v_c.identity_id, p_question => v_h.content,
                    p_idempotency_key => 'agent:' || v_h.id::text, p_via_caller => 'agent');
                v_number := v_ask.ticket_number;
                -- The question is the agent's: labelled AI in the same transaction, before anyone can read it.
                UPDATE support_messages m SET is_assistant = TRUE
                WHERE m.tenant_id = v_t.id AND m.client_message_id = 'ask:agent:' || v_h.id::text
                RETURNING m.id INTO v_msg;
            END IF;
        EXCEPTION WHEN SQLSTATE 'SU404' OR SQLSTATE 'SU409' OR SQLSTATE 'SU422' THEN
            GET STACKED DIAGNOSTICS v_fail = MESSAGE_TEXT;
        END;
    END IF;

    IF v_fail IS NOT NULL THEN
        UPDATE support_agent_replies h SET state = 'failed', outcome = left(v_fail, 100), decided_at = NOW() WHERE h.id = v_h.id;
        RETURN QUERY SELECT 'failed'::text, v_number, NULL::uuid, left(v_fail, 100);
        RETURN;
    END IF;
    UPDATE support_agent_replies h
    SET state = 'released', message_id = v_msg, released_ticket_number = v_number, decided_at = NOW()
    WHERE h.id = v_h.id;
    RETURN QUERY SELECT 'released'::text, v_number, v_msg, NULL::text;
END;
$$;

-- The worker's work list, across communities: held replies whose hold has ended, and released ones not yet fanned out.
CREATE OR REPLACE FUNCTION support.fn_support_due_agent_replies(p_limit INTEGER)
RETURNS TABLE (tenant_id UUID, reply_id UUID, released BOOLEAN)
LANGUAGE sql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
    (SELECT h.tenant_id, h.id, FALSE FROM support_agent_replies h
     WHERE h.state = 'held' AND h.hold_until <= clock_timestamp()
     ORDER BY h.hold_until LIMIT LEAST(GREATEST(COALESCE(p_limit, 50), 1), 500))
    UNION ALL
    (SELECT h.tenant_id, h.id, TRUE FROM support_agent_replies h
     WHERE h.state = 'released' AND h.fanned_out_at IS NULL
     ORDER BY h.decided_at LIMIT LEAST(GREATEST(COALESCE(p_limit, 50), 1), 500));
$$;

CREATE OR REPLACE FUNCTION support.fn_support_mark_agent_reply_fanned_out(p_tenant_id UUID, p_reply_id UUID)
RETURNS VOID
LANGUAGE sql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
    UPDATE support_agent_replies h SET fanned_out_at = NOW()
    WHERE h.id = p_reply_id AND h.tenant_id = p_tenant_id AND h.state = 'released' AND h.fanned_out_at IS NULL;
$$;

-- An agent files a request: as itself (staff-side only), or for a ticket's requester (it shows in their My requests).
CREATE OR REPLACE FUNCTION support.fn_support_agent_file_request(
    p_tenant_id UUID, p_connection_id UUID, p_approval_id UUID, p_for_ticket_number BIGINT, p_filing_id UUID, p_kind TEXT,
    p_title TEXT, p_summary TEXT, p_bug JSONB)
RETURNS TABLE (number BIGINT, request_id UUID, action_id BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t        support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_c        support_agent_connections := support_agent_connection(v_t.id, p_connection_id);
    v_k        support_tickets;
    v_reporter UUID := v_c.identity_id;
    v_f        RECORD;
    v_act      BIGINT;
BEGIN
    IF p_for_ticket_number IS NOT NULL THEN
        v_k := support_ticket_for_update(v_t.id, p_for_ticket_number);
        SELECT COALESCE(i.merged_into, i.id) INTO v_reporter FROM support_identities i WHERE i.id = v_k.requester_identity_id;
    END IF;
    SELECT * INTO v_f FROM fn_support_file_request(
        p_tenant_id => v_t.id, p_reporter_identity_id => v_reporter, p_filing_id => p_filing_id, p_kind => p_kind,
        p_title => p_title, p_summary => p_summary, p_bug => p_bug, p_source => 'agent',
        p_client_request_id => 'agent:' || p_filing_id::text, p_via_caller => 'agent');
    v_act := support_record_agent_action(v_t.id, v_c.id, p_approval_id, 'file_request', v_k.id, v_f.request_id, NULL, NULL,
                                         NULL, jsonb_build_object('number', v_f.number, 'filing_id', v_f.filing_id,
                                                                  'reporter', CASE WHEN p_for_ticket_number IS NULL THEN 'agent' ELSE 'requester' END));
    RETURN QUERY SELECT v_f.number, v_f.request_id, v_act;
END;
$$;

-- An agent triages a request: a status (with a note the reporters read), priority, area, assignee. Each change is a
-- request event a person can reverse (fn_support_revert_request_event); the action remembers which.
CREATE OR REPLACE FUNCTION support.fn_support_agent_triage_request(
    p_tenant_id UUID, p_connection_id UUID, p_approval_id UUID, p_number BIGINT, p_status TEXT, p_note TEXT, p_priority TEXT,
    p_area TEXT, p_set_assignee BOOLEAN, p_assignee_identity_id UUID)
RETURNS TABLE (action_id BIGINT, event_ids BIGINT[])
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t      support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_c      support_agent_connections := support_agent_connection(v_t.id, p_connection_id);
    v_r      support_requests := support_request_for_update(v_t.id, p_number);
    v_mark   BIGINT;
    v_events BIGINT[];
    v_act    BIGINT;
BEGIN
    SELECT COALESCE(max(e.id), 0) INTO v_mark FROM support_request_events e WHERE e.request_id = v_r.id;
    IF p_priority IS NOT NULL OR p_area IS NOT NULL OR COALESCE(p_set_assignee, FALSE) THEN
        IF COALESCE(p_set_assignee, FALSE) AND p_assignee_identity_id IS NOT NULL AND NOT EXISTS (
            SELECT 1 FROM support_identities i
            JOIN support_community_members m ON m.tenant_id = v_t.id AND m.account_id::text = i.subject
            WHERE i.id = p_assignee_identity_id AND i.issuer = v_t.identity_issuer) THEN
            PERFORM support_refuse(409, 'assignee_not_staff');
        END IF;
        PERFORM fn_support_update_request(v_t.id, p_number, v_c.identity_id, NULL, p_priority, p_area,
                                          CASE WHEN COALESCE(p_set_assignee, FALSE) THEN p_assignee_identity_id END,
                                          COALESCE(p_set_assignee, FALSE) AND p_assignee_identity_id IS NULL, NULL, 'agent');
    END IF;
    IF p_status IS NOT NULL AND p_status <> v_r.status THEN
        PERFORM fn_support_set_request_status(v_t.id, p_number, v_c.identity_id, p_status, NULLIF(btrim(p_note), ''), NULL, NULL, 'agent');
    END IF;
    SELECT COALESCE(array_agg(e.id ORDER BY e.id), '{}') INTO v_events FROM support_request_events e
    WHERE e.request_id = v_r.id AND e.id > v_mark;
    v_act := support_record_agent_action(v_t.id, v_c.id, p_approval_id, 'triage_request', NULL, v_r.id, NULL, NULL,
                                         jsonb_build_object('status', v_r.status, 'priority', v_r.priority, 'area', v_r.area),
                                         jsonb_build_object('event_ids', to_jsonb(v_events)));
    RETURN QUERY SELECT v_act, v_events;
END;
$$;

-- ============================================================================
-- Retract, and the person's one-click reverse of an agent's action.
-- ============================================================================

-- A person retracts an agent's message (a delivered reply, or a note): every surface shows a tombstone, the event keeps
-- who sent it and who retracted it. Its Discord copies: a relay still waiting never goes; one delivered gets a
-- message_retract delivery for the bot to delete it. Answers the ticket number and how many Discord copies are to go.
CREATE OR REPLACE FUNCTION support.fn_support_retract_message(
    p_tenant_id UUID, p_number BIGINT, p_message_id UUID, p_actor_identity_id UUID)
RETURNS TABLE (retracted BOOLEAN, discord_copies INTEGER, in_flight INTEGER)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t       support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_k       support_tickets := support_ticket_for_update(v_t.id, p_number);
    v_m       support_messages;
    v_copies  INTEGER := 0;
    v_flight  INTEGER := 0;
    v_d       RECORD;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    SELECT * INTO v_m FROM support_messages m WHERE m.id = p_message_id AND m.ticket_id = v_k.id FOR UPDATE;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'message_not_found');
    END IF;
    -- Only an agent's message is retractable: a person's words are theirs (deleting a message stays a person's line).
    IF NOT v_m.is_assistant OR NOT EXISTS (SELECT 1 FROM support_agent_connections c WHERE c.identity_id = v_m.author_identity_id) THEN
        PERFORM support_refuse(422, 'not_retractable', 'Only an AI agent''s message can be retracted.');
    END IF;
    IF v_m.retracted_at IS NOT NULL THEN
        RETURN QUERY SELECT FALSE, 0, 0;
        RETURN;
    END IF;
    UPDATE support_messages m SET retracted_at = NOW(), retracted_by_identity_id = p_actor_identity_id WHERE m.id = v_m.id;
    PERFORM support_add_event(v_t.id, v_k.id, 'message_retracted', p_actor_identity_id, NULL,
                              CASE WHEN v_m.visibility = 'public' THEN 'reply' ELSE 'note' END, v_m.seq::text, NULL);

    FOR v_d IN SELECT d.* FROM support_deliveries d
               WHERE d.message_id = v_m.id AND d.kind = 'channel_message' FOR UPDATE LOOP
        IF v_d.state = 'pending' THEN
            UPDATE support_deliveries d SET state = 'failed', last_error = 'retracted', updated_at = NOW() WHERE d.id = v_d.id;
        ELSIF v_d.state = 'claimed' THEN
            v_flight := v_flight + 1;
        ELSIF v_d.state = 'delivered' AND v_d.delivered_ref ~ '^[1-9][0-9]{0,19}$' THEN
            INSERT INTO support_deliveries (tenant_id, ticket_id, message_id, owner_kind, owner_application_id, kind, payload,
                                            idempotency_key)
            VALUES (v_t.id, v_k.id, v_m.id, 'discord_app', v_d.owner_application_id, 'message_retract',
                    jsonb_build_object('ticketNumber', v_k.number, 'messageSeq', v_m.seq, 'discordMessageId', v_d.delivered_ref),
                    'r:' || v_d.id::text)
            ON CONFLICT (tenant_id, idempotency_key) DO NOTHING;
            v_copies := v_copies + 1;
        END IF;
    END LOOP;
    UPDATE support_tickets k SET updated_at = NOW() WHERE k.id = v_k.id;
    RETURN QUERY SELECT TRUE, v_copies, v_flight;
END;
$$;

-- A person reverses one agent action, as new events: a note is retracted; ticket fields go back to their before (409
-- changed_since when a field no longer holds what the agent left); a close reopens; a reopen closes; a held reply stops
-- (a sent one is retracted with the Retract dialog instead); a request triage reverts its events. Once per action.
CREATE OR REPLACE FUNCTION support.fn_support_reverse_agent_action(
    p_tenant_id UUID, p_action_id BIGINT, p_actor_identity_id UUID, p_account_id UUID)
RETURNS TABLE (how TEXT, ticket_number BIGINT, status_changed BOOLEAN, request_number BIGINT)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t       support_tenants := support_tenant_row(p_tenant_id, 'write');
    v_a       support_agent_actions;
    v_k       support_tickets;
    v_r       support_requests;
    v_h       support_agent_replies;
    v_how     TEXT := 'reverted';
    v_status0 TEXT;
    v_ev      BIGINT;
    v_cur     JSONB;
BEGIN
    PERFORM support_require_identity(v_t, p_actor_identity_id);
    SELECT * INTO v_a FROM support_agent_actions a WHERE a.id = p_action_id AND a.tenant_id = v_t.id;
    IF NOT FOUND THEN
        PERFORM support_refuse(404, 'action_not_found');
    END IF;
    PERFORM pg_advisory_xact_lock(hashtext('support_agent_reverse'), hashtext(p_action_id::text));
    IF EXISTS (SELECT 1 FROM support_agent_action_reversals x WHERE x.action_id = v_a.id) THEN
        PERFORM support_refuse(409, 'already_reversed');
    END IF;
    IF v_a.ticket_id IS NOT NULL THEN
        SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_a.ticket_id FOR UPDATE;
        v_status0 := v_k.status;
    END IF;

    IF v_a.kind = 'note' THEN
        PERFORM fn_support_retract_message(v_t.id, v_k.number, v_a.message_id, p_actor_identity_id);
    ELSIF v_a.kind IN ('reply', 'ask_reporter') THEN
        SELECT * INTO v_h FROM support_agent_replies h WHERE h.id = v_a.reply_id FOR UPDATE;
        IF v_h.state = 'held' THEN
            UPDATE support_agent_replies h SET state = 'stopped', stopped_by_account_id = p_account_id, decided_at = NOW()
            WHERE h.id = v_h.id;
            v_how := 'stopped';
        ELSIF v_h.state = 'released' THEN
            PERFORM support_refuse(409, 'reply_delivered', 'It has gone out: retract it instead, which says it may have been read.');
        ELSE
            PERFORM support_refuse(409, 'reply_not_sent', 'It never went out: there is nothing to reverse.');
        END IF;
    ELSIF v_a.kind IN ('ticket_fields', 'close', 'reopen') THEN
        v_cur := jsonb_build_object('status', v_k.status, 'priority', v_k.priority, 'category_id', v_k.category_id,
                                    'tags', to_jsonb(support_ticket_tag_list(v_k.id)), 'assignee_identity_id', v_k.assignee_identity_id);
        IF v_cur <> v_a.after THEN
            PERFORM support_refuse(409, 'changed_since', 'The ticket changed since the agent''s change; set it by hand.');
        END IF;
        IF (v_a.before ->> 'category_id') IS DISTINCT FROM (v_a.after ->> 'category_id') THEN
            PERFORM fn_support_set_category(v_t.id, v_k.number, p_actor_identity_id, (v_a.before ->> 'category_id')::uuid, NULL);
        END IF;
        IF (v_a.before ->> 'priority') IS DISTINCT FROM (v_a.after ->> 'priority') THEN
            PERFORM fn_support_set_priority(v_t.id, v_k.number, p_actor_identity_id, v_a.before ->> 'priority', NULL);
        END IF;
        IF (v_a.before -> 'tags') IS DISTINCT FROM (v_a.after -> 'tags') THEN
            PERFORM fn_support_set_ticket_tags(v_t.id, v_k.number, p_actor_identity_id,
                                               ARRAY(SELECT jsonb_array_elements_text(v_a.before -> 'tags')), NULL);
        END IF;
        IF (v_a.before ->> 'assignee_identity_id') IS DISTINCT FROM (v_a.after ->> 'assignee_identity_id') THEN
            PERFORM fn_support_assign(v_t.id, v_k.number, p_actor_identity_id, (v_a.before ->> 'assignee_identity_id')::uuid, NULL);
        END IF;
        SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_a.ticket_id;
        IF (v_a.before ->> 'status') <> v_k.status THEN
            IF v_k.status = 'closed' THEN
                PERFORM fn_support_reopen(v_t.id, v_k.number, p_actor_identity_id, 'Undoing an AI agent''s close', NULL);
                SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_a.ticket_id;
            END IF;
            IF (v_a.before ->> 'status') <> v_k.status THEN
                PERFORM fn_support_set_status(v_t.id, v_k.number, p_actor_identity_id, 'staff', v_a.before ->> 'status', NULL);
            END IF;
        END IF;
    ELSIF v_a.kind = 'triage_request' THEN
        SELECT * INTO v_r FROM support_requests r WHERE r.id = v_a.request_id;
        FOR v_ev IN SELECT x::bigint FROM jsonb_array_elements_text(v_a.after -> 'event_ids') x ORDER BY 1 DESC LOOP
            IF EXISTS (SELECT 1 FROM support_request_events e WHERE e.id = v_ev AND e.kind IN ('status', 'fields')) THEN
                PERFORM fn_support_revert_request_event(v_t.id, v_r.number, v_ev, p_actor_identity_id, NULL);
            END IF;
        END LOOP;
    ELSIF v_a.kind = 'file_request' THEN
        SELECT * INTO v_r FROM support_requests r WHERE r.id = v_a.request_id FOR UPDATE;
        -- Only as the agent left it: triaged since, or another report merged in, and a decline would speak for others.
        IF v_r.status <> 'new' OR v_r.duplicate_of_id IS NOT NULL
           OR (SELECT count(*) FROM support_request_filings f WHERE f.request_id = v_r.id) > 1 THEN
            PERFORM support_refuse(409, 'request_changed_since', 'The request changed since the agent filed it; decide it by hand.');
        END IF;
        PERFORM fn_support_set_request_status(v_t.id, v_r.number, p_actor_identity_id, 'declined',
                                              'Withdrawn: filed by an AI agent and undone by the team.', NULL, NULL, NULL);
    ELSE
        PERFORM support_refuse(422, 'not_reversible');
    END IF;

    INSERT INTO support_agent_action_reversals (action_id, tenant_id, reversed_by_account_id, reversed_by_identity_id, how)
    VALUES (v_a.id, v_t.id, p_account_id, p_actor_identity_id, v_how);
    IF v_a.ticket_id IS NOT NULL THEN
        SELECT * INTO v_k FROM support_tickets k WHERE k.id = v_a.ticket_id;
    END IF;
    RETURN QUERY SELECT v_how, v_k.number, v_k.status IS DISTINCT FROM v_status0, v_r.number;
END;
$$;

-- ============================================================================
-- Reads (tenant-scoped by support.tenant_id)
-- ============================================================================

-- A view only gains columns at its end.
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
    (SELECT count(*) FROM support.support_attachments a WHERE a.message_id = m.id AND a.deleted_at IS NULL) AS attachment_count,
    m.retracted_at,
    m.retracted_by_identity_id
FROM support.support_messages m
JOIN support.support_tickets k ON k.id = m.ticket_id
LEFT JOIN support.support_identities ai0 ON ai0.id = m.author_identity_id
LEFT JOIN support.support_identities ai ON ai.id = COALESCE(ai0.merged_into, ai0.id)
WHERE m.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_ticket_tags AS
SELECT g.tenant_id, g.ticket_id, k.number, g.tag, g.created_at
FROM support.support_ticket_tags g
JOIN support.support_tickets k ON k.id = g.ticket_id
WHERE g.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_agent_connections AS
SELECT c.tenant_id, c.id AS connection_id, c.identity_id, c.label, c.agent_name, c.client_id, c.level,
       c.read_notes, COALESCE(c.read_notes, c.level = 'propose') AS reads_notes, c.created_by_account_id,
       a.display_name AS created_by_name, c.created_at, c.updated_at, c.last_used_at, c.revoked_at
FROM support.support_agent_connections c
JOIN support.support_accounts a ON a.id = c.created_by_account_id
WHERE c.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_agent_settings AS
SELECT t.id AS tenant_id, COALESCE(s.send_hold_seconds, 60) AS send_hold_seconds, s.send_category_ids,
       EXISTS (SELECT 1 FROM support.support_agent_connections c WHERE c.tenant_id = t.id AND c.revoked_at IS NULL) AS has_live_connection
FROM support.support_tenants t
LEFT JOIN support.support_agent_settings s ON s.tenant_id = t.id
WHERE t.id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_agent_approvals AS
SELECT a.tenant_id, a.id AS approval_id, a.number, a.connection_id, c.label AS connection_label, c.agent_name, a.action,
       a.ticket_id, k.number AS ticket_number, k.subject AS ticket_subject, a.request_id, r.number AS request_number,
       a.payload, a.needs, a.why, a.pinned_seq, a.pinned_status, a.pinned_category_id, a.state, a.outcome,
       a.decided_at, a.decided_by_account_id, da.display_name AS decided_by_name, a.decision_note, a.created_at
FROM support.support_agent_approvals a
JOIN support.support_agent_connections c ON c.id = a.connection_id
LEFT JOIN support.support_tickets k ON k.id = a.ticket_id
LEFT JOIN support.support_requests r ON r.id = a.request_id
LEFT JOIN support.support_accounts da ON da.id = a.decided_by_account_id
WHERE a.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_agent_replies AS
SELECT h.tenant_id, h.id AS reply_id, h.connection_id, c.agent_name, h.approval_id, h.kind, h.ticket_id,
       k.number AS ticket_number, h.request_id, r.number AS request_number, h.content, h.set_status, h.staff_masked,
       h.hold_until, h.state, h.message_id, h.released_ticket_number, h.outcome, h.stopped_by_account_id,
       sa.display_name AS stopped_by_name, h.decided_at, h.created_at
FROM support.support_agent_replies h
JOIN support.support_agent_connections c ON c.id = h.connection_id
LEFT JOIN support.support_tickets k ON k.id = h.ticket_id
LEFT JOIN support.support_requests r ON r.id = h.request_id
LEFT JOIN support.support_accounts sa ON sa.id = h.stopped_by_account_id
WHERE h.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

CREATE OR REPLACE VIEW support.vw_support_agent_actions AS
SELECT a.tenant_id, a.id AS action_id, a.connection_id, c.agent_name, a.approval_id, a.kind, a.ticket_id,
       k.number AS ticket_number, a.request_id, r.number AS request_number, a.message_id, a.reply_id, a.before, a.after,
       a.created_at, x.how AS reversed_how, x.created_at AS reversed_at, x.reversed_by_identity_id,
       xi.display_name AS reversed_by_name
FROM support.support_agent_actions a
JOIN support.support_agent_connections c ON c.id = a.connection_id
LEFT JOIN support.support_tickets k ON k.id = a.ticket_id
LEFT JOIN support.support_requests r ON r.id = a.request_id
LEFT JOIN support.support_agent_action_reversals x ON x.action_id = a.id
LEFT JOIN support.support_identities xi ON xi.id = x.reversed_by_identity_id
WHERE a.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- The requester's "Talk to a person", standing or not, per ticket.
CREATE OR REPLACE VIEW support.vw_support_person_requests AS
SELECT k.tenant_id, k.id AS ticket_id, k.number, p.asked_at,
       NOT EXISTS (SELECT 1 FROM support.support_messages m
                   WHERE m.ticket_id = k.id AND m.author_role = 'staff' AND m.visibility = 'public'
                     AND NOT m.is_assistant AND m.created_at >= p.asked_at) AS standing
FROM support.support_tickets k
JOIN LATERAL (SELECT max(e.created_at) AS asked_at FROM support.support_ticket_events e
              WHERE e.ticket_id = k.id AND e.kind = 'person_requested') p ON p.asked_at IS NOT NULL
WHERE k.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

RESET ROLE;
