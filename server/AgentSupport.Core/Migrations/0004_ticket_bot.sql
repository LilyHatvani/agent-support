-- ============================================================================
-- 0004: the standalone Ticket Bot (docs/ROADMAP.md AS4). What the instance's own bot needs beyond the engine's relay:
--   * a server's ticket mode: a private channel per ticket (the default) or a private thread (D-27);
--   * what the bot last reported about each server it serves (when it was last seen, and the problems it can't fix
--     itself: a lost permission, a deleted log channel), so the console says it and never stays silent;
--   * the catch-up read: every live channel binding with the last Discord message captured from it, so a bot back from
--     an outage records what was posted while it was away, once (capture is idempotent by the Discord message id).
--
-- The engine's rules hold: support_runtime reaches the tables only through support.fn_* and support.vw_*, a tenant's
-- views are scoped by support.tenant_id, and a refusal is SQLSTATE 'SU' + the HTTP status with a stable code.
-- ============================================================================

SET ROLE support_owner;

-- ----------------------------------------------------------------------------
-- The ticket mode, per server
-- ----------------------------------------------------------------------------
ALTER TABLE support.support_discord_settings ADD COLUMN IF NOT EXISTS ticket_mode TEXT NOT NULL DEFAULT 'channel';
ALTER TABLE support.support_discord_settings DROP CONSTRAINT IF EXISTS support_discord_settings_ticket_mode_check;
ALTER TABLE support.support_discord_settings ADD CONSTRAINT support_discord_settings_ticket_mode_check
    CHECK (ticket_mode IN ('channel', 'thread'));

-- A view gains columns only at its end.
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
    s.updated_at,
    s.ticket_mode
FROM support.support_discord_settings s
WHERE s.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- Sets a server's ticket mode ('channel' or 'thread'), making its settings row with the defaults when it has none.
CREATE OR REPLACE FUNCTION support.fn_support_set_discord_ticket_mode(
    p_tenant_id UUID, p_application_id BIGINT, p_guild_id BIGINT, p_mode TEXT)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_tenant_row(p_tenant_id, 'write');
BEGIN
    IF p_mode IS NULL OR p_mode NOT IN ('channel', 'thread') THEN
        PERFORM support_refuse(422, 'ticket_mode_invalid');
    END IF;
    IF p_application_id IS NULL OR p_application_id <= 0 OR p_guild_id IS NULL OR p_guild_id <= 0 THEN
        PERFORM support_refuse(422, 'settings_invalid');
    END IF;
    -- A community's server is its own guild only.
    IF v_t.guild_id IS NOT NULL AND v_t.guild_id <> p_guild_id THEN
        PERFORM support_refuse(404, 'not_found');
    END IF;
    INSERT INTO support_discord_settings (tenant_id, application_id, guild_id, ticket_mode)
    VALUES (v_t.id, p_application_id, p_guild_id, p_mode)
    ON CONFLICT (tenant_id, application_id, guild_id) DO UPDATE SET
        ticket_mode = EXCLUDED.ticket_mode,
        updated_at = NOW()
    WHERE support_discord_settings.ticket_mode IS DISTINCT FROM EXCLUDED.ticket_mode;
END;
$$;

-- ----------------------------------------------------------------------------
-- What the bot last reported about a server: last seen, and its open problems
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_discord_status (
    tenant_id       UUID        NOT NULL REFERENCES support.support_tenants (id),
    application_id  BIGINT      NOT NULL,
    guild_id        BIGINT      NOT NULL,
    problems        JSONB       NOT NULL DEFAULT '[]'::jsonb,
    seen_at         TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (tenant_id, application_id, guild_id),
    CONSTRAINT support_discord_status_ids_positive CHECK (application_id > 0 AND guild_id > 0),
    CONSTRAINT support_discord_status_problems_shape CHECK (jsonb_typeof(problems) = 'array' AND jsonb_array_length(problems) <= 20)
);

-- The bot's report for one server: replaces its problem list (an empty list clears it) and stamps it seen. Each problem
-- is { "code": a-z and _, at most 64, "detail": at most 300 characters, or null }.
CREATE OR REPLACE FUNCTION support.fn_support_report_discord_status(
    p_tenant_id UUID, p_application_id BIGINT, p_guild_id BIGINT, p_problems JSONB)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_tenant_row(p_tenant_id, 'any');
    v_p JSONB;
BEGIN
    IF p_application_id IS NULL OR p_application_id <= 0 OR p_guild_id IS NULL OR p_guild_id <= 0 THEN
        PERFORM support_refuse(422, 'status_invalid');
    END IF;
    IF v_t.guild_id IS NOT NULL AND v_t.guild_id <> p_guild_id THEN
        PERFORM support_refuse(404, 'not_found');
    END IF;
    IF p_problems IS NULL OR jsonb_typeof(p_problems) <> 'array' OR jsonb_array_length(p_problems) > 20 THEN
        PERFORM support_refuse(422, 'status_invalid');
    END IF;
    FOR v_p IN SELECT value FROM jsonb_array_elements(p_problems) LOOP
        IF jsonb_typeof(v_p) <> 'object'
           OR NOT (v_p ? 'code') OR jsonb_typeof(v_p -> 'code') <> 'string' OR (v_p ->> 'code') !~ '^[a-z_]{1,64}$'
           OR (v_p ? 'detail' AND jsonb_typeof(v_p -> 'detail') NOT IN ('string', 'null'))
           OR char_length(COALESCE(v_p ->> 'detail', '')) > 300
           OR EXISTS (SELECT 1 FROM jsonb_object_keys(v_p) k WHERE k NOT IN ('code', 'detail')) THEN
            PERFORM support_refuse(422, 'status_invalid');
        END IF;
    END LOOP;
    INSERT INTO support_discord_status (tenant_id, application_id, guild_id, problems, seen_at, updated_at)
    VALUES (v_t.id, p_application_id, p_guild_id, p_problems, NOW(), NOW())
    ON CONFLICT (tenant_id, application_id, guild_id) DO UPDATE SET
        problems = EXCLUDED.problems, seen_at = NOW(), updated_at = NOW();
END;
$$;

CREATE OR REPLACE VIEW support.vw_support_discord_status AS
SELECT s.tenant_id, s.application_id, s.guild_id, s.problems, s.seen_at, s.updated_at
FROM support.support_discord_status s
WHERE s.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- ----------------------------------------------------------------------------
-- Catch-up: each live binding, with the newest Discord message captured from its channel
-- ----------------------------------------------------------------------------
CREATE OR REPLACE VIEW support.vw_support_discord_catchup AS
SELECT
    b.tenant_id,
    k.number,
    b.application_id,
    b.guild_id,
    b.channel_id,
    k.status,
    (SELECT max(m.discord_message_id) FROM support.support_messages m
     WHERE m.tenant_id = b.tenant_id AND m.ticket_id = b.ticket_id AND m.discord_message_id IS NOT NULL) AS last_discord_message_id,
    -- On a community the requester is an account; its Discord login is who keeps a thread when staff are taken out of it.
    (SELECT l.provider_account_id FROM support.support_account_logins l
     WHERE l.provider = 'discord' AND l.account_id::text = i.subject LIMIT 1) AS requester_discord_user_id
FROM support.support_transport_bindings b
JOIN support.support_tickets k ON k.id = b.ticket_id
JOIN support.support_identities i ON i.id = k.requester_identity_id
WHERE b.unbound_at IS NULL
  AND b.tenant_id = NULLIF(current_setting('support.tenant_id', true), '')::uuid;

-- ----------------------------------------------------------------------------
-- Staff roles changed from Discord: logged as the console's change is (0003's staff_roles_set), with who did it
-- ----------------------------------------------------------------------------
CREATE OR REPLACE FUNCTION support.fn_support_log_discord_staff_roles(
    p_tenant_id UUID, p_actor UUID, p_support_role_id BIGINT, p_admin_role_id BIGINT)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_tenant_row(p_tenant_id, 'any');
BEGIN
    IF v_t.kind <> 'community' OR NOT EXISTS (SELECT 1 FROM support_accounts a WHERE a.id = p_actor) THEN
        PERFORM support_refuse(404, 'not_found');
    END IF;
    PERFORM support_admin_event(v_t.id, 'staff_roles_set', p_actor, NULL, jsonb_build_object(
        'support_role_id', p_support_role_id::text, 'admin_role_id', p_admin_role_id::text, 'via', 'discord'));
END;
$$;

RESET ROLE;
