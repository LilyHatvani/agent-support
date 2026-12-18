-- ============================================================================
-- 0003: the standalone core (docs/ROADMAP.md AS3). What an instance needs to run on its own, with no trusted issuer and
-- no adapter: accounts that sign in with Discord or Google, their sessions, the instance's owner (claimed with the setup
-- token), community tenants (one per Discord server) with their name and their staff, and an append-only log of every
-- such change. Also the integrated tenant, created from its configured key (0002 removed the seed).
--
-- The engine's rules hold here too: every object is support_owner's, support_runtime reaches the tables only through
-- support.fn_* (SECURITY DEFINER, search_path pinned) and support.vw_*, and a refusal is SQLSTATE 'SU' + the HTTP status
-- with a stable code as the message (support_refuse).
--
-- A person in a community tenant is an identity (the tenant's issuer, the account's id): the tenant's issuer is
-- 'community:' and the tenant's id, set when the tenant is made, so the engine's rule "the tenant comes from the issuer"
-- holds for them as it does for the integrated tenant's people.
-- ============================================================================

SET ROLE support_owner;

-- ----------------------------------------------------------------------------
-- Accounts: a person on this instance. Their way in is a provider login, matched by the provider's account id, never
-- by an email. A Discord login may exist before its person ever signs in (the bot meets members first, AS4); the first
-- sign-in with it finds the same account.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_accounts (
    id              UUID        PRIMARY KEY DEFAULT gen_random_uuid(),
    display_name    TEXT        NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_accounts_name_length CHECK (display_name IS NULL OR char_length(display_name) <= 100)
);

CREATE TABLE IF NOT EXISTS support.support_account_logins (
    provider                TEXT        NOT NULL,
    provider_account_id     TEXT        NOT NULL,
    account_id              UUID        NOT NULL REFERENCES support.support_accounts (id),
    display_name            TEXT        NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_signed_in_at       TIMESTAMPTZ NULL,
    PRIMARY KEY (provider, provider_account_id),
    CONSTRAINT support_account_logins_provider_check CHECK (provider IN ('discord', 'google')),
    -- Discord ids are snowflakes; Google's are its 'sub', at most 255 characters.
    CONSTRAINT support_account_logins_id_shape CHECK (
        (provider = 'discord' AND provider_account_id ~ '^[1-9][0-9]{0,19}$')
        OR (provider = 'google' AND char_length(provider_account_id) BETWEEN 1 AND 255 AND btrim(provider_account_id) = provider_account_id)),
    CONSTRAINT support_account_logins_name_length CHECK (display_name IS NULL OR char_length(display_name) <= 100)
);

SELECT support.support_ensure('ix_support_account_logins_account',
    'CREATE INDEX ix_support_account_logins_account ON support.support_account_logins (account_id)');

-- Signed-in browsers: only the SHA-256 of the cookie's value is stored.
CREATE TABLE IF NOT EXISTS support.support_sessions (
    id_hash                 BYTEA       PRIMARY KEY,
    account_id              UUID        NOT NULL REFERENCES support.support_accounts (id),
    provider                TEXT        NOT NULL,
    provider_account_id     TEXT        NOT NULL,
    created_at              TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    last_seen_at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    expires_at              TIMESTAMPTZ NOT NULL,
    CONSTRAINT support_sessions_hash_length CHECK (octet_length(id_hash) = 32)
);

SELECT support.support_ensure('ix_support_sessions_account',
    'CREATE INDEX ix_support_sessions_account ON support.support_sessions (account_id)');

-- The instance: one row. Its owner is whoever completed setup with the configured setup token. A new token reopens
-- setup (a lost owner's way back).
CREATE TABLE IF NOT EXISTS support.support_instance (
    id                  BOOLEAN     PRIMARY KEY DEFAULT TRUE,
    owner_account_id    UUID        NULL REFERENCES support.support_accounts (id),
    claimed_at          TIMESTAMPTZ NULL,
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_instance_one_row CHECK (id),
    CONSTRAINT support_instance_claimed CHECK ((owner_account_id IS NULL) = (claimed_at IS NULL))
);

-- Every setup token ever spent (its SHA-256), not only the last: a configuration rolled back to an older token, which
-- may have leaked since, can't claim the instance again.
CREATE TABLE IF NOT EXISTS support.support_setup_spent (
    token_hash  BYTEA       PRIMARY KEY,
    spent_at    TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_setup_spent_hash_length CHECK (octet_length(token_hash) = 32)
);

INSERT INTO support.support_instance (id) VALUES (TRUE) ON CONFLICT (id) DO NOTHING;

-- ----------------------------------------------------------------------------
-- Communities: a community tenant's own settings, and who its staff are.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_communities (
    tenant_id       UUID        PRIMARY KEY REFERENCES support.support_tenants (id),
    name            TEXT        NOT NULL,
    created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_communities_name_shape CHECK (char_length(btrim(name)) BETWEEN 1 AND 100)
);

-- A person's standing in one community. role: given in the console ('owner' manages the community and its staff,
-- 'staff' works its tickets); NULL when they have none. The discord_* facts are what the community's bot last saw of
-- them in its server (AS4 writes them): staff by the server's rule (Administrator, or the configured support or admin
-- role) without a role given here. A row with neither is never kept.
CREATE TABLE IF NOT EXISTS support.support_community_members (
    tenant_id           UUID        NOT NULL REFERENCES support.support_tenants (id),
    account_id          UUID        NOT NULL REFERENCES support.support_accounts (id),
    role                TEXT        NULL,
    discord_admin       BOOLEAN     NULL,
    discord_role_ids    BIGINT[]    NULL,
    facts_at            TIMESTAMPTZ NULL,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (tenant_id, account_id),
    CONSTRAINT support_community_members_role_check CHECK (role IS NULL OR role IN ('owner', 'staff')),
    CONSTRAINT support_community_members_facts_shape CHECK (
        (facts_at IS NULL) = (discord_admin IS NULL) AND (facts_at IS NULL) = (discord_role_ids IS NULL)),
    CONSTRAINT support_community_members_something CHECK (role IS NOT NULL OR facts_at IS NOT NULL)
);

SELECT support.support_ensure('ix_support_community_members_account',
    'CREATE INDEX ix_support_community_members_account ON support.support_community_members (account_id)');

-- ----------------------------------------------------------------------------
-- The admin log: every change to the instance, a community or its staff. Append-only.
-- ----------------------------------------------------------------------------
CREATE TABLE IF NOT EXISTS support.support_admin_events (
    id                  BIGINT      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    tenant_id           UUID        NULL REFERENCES support.support_tenants (id),
    kind                TEXT        NOT NULL,
    actor_account_id    UUID        NULL REFERENCES support.support_accounts (id),
    subject_account_id  UUID        NULL REFERENCES support.support_accounts (id),
    detail              JSONB       NOT NULL DEFAULT '{}'::jsonb,
    created_at          TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    CONSTRAINT support_admin_events_kind_check CHECK (kind IN (
        'instance_claimed', 'login_bound', 'integrated_tenant_created', 'community_created', 'community_renamed',
        'member_role_set', 'member_role_removed', 'staff_roles_set'))
);

SELECT support.support_ensure('ix_support_admin_events_tenant',
    'CREATE INDEX ix_support_admin_events_tenant ON support.support_admin_events (tenant_id, id) WHERE tenant_id IS NOT NULL');

CREATE OR REPLACE FUNCTION support.tg_support_admin_events_append_only()
RETURNS TRIGGER
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
BEGIN
    RAISE EXCEPTION USING ERRCODE = 'SU500', MESSAGE = 'events_append_only',
        DETAIL = 'support_admin_events is never changed, deleted or truncated.';
END;
$$;

SELECT support.support_ensure_trigger('support_admin_events', 'trg_support_admin_events_append_only',
    'CREATE TRIGGER trg_support_admin_events_append_only BEFORE UPDATE OR DELETE ON support.support_admin_events '
    || 'FOR EACH ROW EXECUTE FUNCTION support.tg_support_admin_events_append_only()');
SELECT support.support_ensure_trigger('support_admin_events', 'trg_support_admin_events_no_truncate',
    'CREATE TRIGGER trg_support_admin_events_no_truncate BEFORE TRUNCATE ON support.support_admin_events '
    || 'FOR EACH STATEMENT EXECUTE FUNCTION support.tg_support_admin_events_append_only()');

-- ----------------------------------------------------------------------------
-- Helpers (not fn_*: never granted to support_runtime)
-- ----------------------------------------------------------------------------

CREATE OR REPLACE FUNCTION support.support_admin_event(
    p_tenant_id UUID, p_kind TEXT, p_actor UUID, p_subject UUID, p_detail JSONB DEFAULT '{}'::jsonb)
RETURNS VOID
LANGUAGE sql
SET search_path = support, pg_temp
AS $$
    INSERT INTO support_admin_events (tenant_id, kind, actor_account_id, subject_account_id, detail)
    VALUES (p_tenant_id, p_kind, p_actor, p_subject, COALESCE(p_detail, '{}'::jsonb));
$$;

-- The account a provider login belongs to, made (with the login) when the login is new. The display names follow the
-- provider's latest, when one is given.
CREATE OR REPLACE FUNCTION support.support_account_for_login(p_provider TEXT, p_provider_account_id TEXT, p_display_name TEXT)
RETURNS UUID
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_account UUID;
    v_name TEXT := NULLIF(left(btrim(COALESCE(p_display_name, '')), 100), '');
BEGIN
    SELECT l.account_id INTO v_account FROM support_account_logins l
    WHERE l.provider = p_provider AND l.provider_account_id = p_provider_account_id;
    IF FOUND THEN
        IF v_name IS NOT NULL THEN
            UPDATE support_account_logins l SET display_name = v_name
            WHERE l.provider = p_provider AND l.provider_account_id = p_provider_account_id AND l.display_name IS DISTINCT FROM v_name;
            UPDATE support_accounts a SET display_name = v_name, updated_at = NOW()
            WHERE a.id = v_account AND a.display_name IS NULL;
        END IF;
        RETURN v_account;
    END IF;

    INSERT INTO support_accounts (display_name) VALUES (v_name) RETURNING id INTO v_account;
    BEGIN
        INSERT INTO support_account_logins (provider, provider_account_id, account_id, display_name)
        VALUES (p_provider, p_provider_account_id, v_account, v_name);
    EXCEPTION
        WHEN unique_violation THEN
            -- Made at the same moment by another call: that one's account is the person, this one was never seen.
            DELETE FROM support_accounts a WHERE a.id = v_account;
            SELECT l.account_id INTO v_account FROM support_account_logins l
            WHERE l.provider = p_provider AND l.provider_account_id = p_provider_account_id;
        WHEN check_violation THEN
            PERFORM support_refuse(422, 'login_invalid');
    END;
    RETURN v_account;
END;
$$;

-- Whether the account may manage the community: its owner role there, or the instance's owner.
CREATE OR REPLACE FUNCTION support.support_can_manage(p_tenant_id UUID, p_account UUID)
RETURNS BOOLEAN
LANGUAGE sql
STABLE
SET search_path = support, pg_temp
AS $$
    SELECT EXISTS (SELECT 1 FROM support_instance i WHERE i.owner_account_id = p_account)
        OR EXISTS (SELECT 1 FROM support_community_members m
                   WHERE m.tenant_id = p_tenant_id AND m.account_id = p_account AND m.role = 'owner');
$$;

-- The community tenant, for a change by its managers: exists, is a community, and the actor manages it. Anything else is
-- the uniform not-found (no existence oracle across communities).
CREATE OR REPLACE FUNCTION support.support_managed_community(p_tenant_id UUID, p_actor UUID)
RETURNS support.support_tenants
LANGUAGE plpgsql
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants;
BEGIN
    SELECT * INTO v_t FROM support_tenants t WHERE t.id = p_tenant_id FOR UPDATE;
    IF NOT FOUND OR v_t.kind <> 'community' OR p_actor IS NULL OR NOT support_can_manage(v_t.id, p_actor) THEN
        PERFORM support_refuse(404, 'not_found');
    END IF;
    RETURN v_t;
END;
$$;

-- ----------------------------------------------------------------------------
-- The integrated tenant
-- ----------------------------------------------------------------------------

-- Creates the integrated tenant under its configured key when it doesn't exist yet: provisioning, as the import's seed
-- was, so an importer can still fill it before it activates (fn_support_activate_tenant). The same key again changes
-- nothing; another integrated tenant already here, or a community under the key, is SU409.
CREATE OR REPLACE FUNCTION support.fn_support_ensure_integrated_tenant(p_key TEXT)
RETURNS TABLE (tenant_id UUID, created BOOLEAN)
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
#variable_conflict use_column
DECLARE
    v_t support_tenants;
    v_id UUID;
BEGIN
    IF p_key IS NULL OR p_key !~ '^[a-z0-9][a-z0-9-]{0,31}$' THEN
        PERFORM support_refuse(422, 'tenant_key_invalid');
    END IF;
    SELECT * INTO v_t FROM support_tenants t WHERE t.key = p_key;
    IF FOUND THEN
        IF v_t.kind <> 'integrated' THEN
            PERFORM support_refuse(409, 'tenant_key_taken', 'A community tenant has this key.');
        END IF;
        RETURN QUERY SELECT v_t.id, FALSE;
        RETURN;
    END IF;
    IF EXISTS (SELECT 1 FROM support_tenants t WHERE t.kind = 'integrated') THEN
        PERFORM support_refuse(409, 'integrated_tenant_exists', 'This instance already has an integrated tenant under another key.');
    END IF;

    BEGIN
        INSERT INTO support_tenants (key, kind, guild_id, state, discoverable, identity_issuer, capability_source,
                                     attachment_ceiling_bytes)
        VALUES (p_key, 'integrated', NULL, 'provisioning', FALSE, NULL, 'adapter', 50 * 1024 * 1024)
        RETURNING id INTO v_id;
    EXCEPTION WHEN unique_violation THEN
        -- Made at the same moment by another start: theirs is the one.
        SELECT t.id INTO v_id FROM support_tenants t WHERE t.key = p_key AND t.kind = 'integrated';
        IF v_id IS NULL THEN
            PERFORM support_refuse(409, 'integrated_tenant_exists');
        END IF;
        RETURN QUERY SELECT v_id, FALSE;
        RETURN;
    END;
    PERFORM support_admin_event(v_id, 'integrated_tenant_created', NULL, NULL, jsonb_build_object('key', p_key));
    RETURN QUERY SELECT v_id, TRUE;
END;
$$;

-- ----------------------------------------------------------------------------
-- Accounts, sign-in and sessions
-- ----------------------------------------------------------------------------

-- A provider sign-in: the account its login belongs to, made on the first sign-in. Anyone with a Discord or Google
-- account may sign in to open tickets; what they may do beyond their own tickets is their standing in each community.
CREATE OR REPLACE FUNCTION support.fn_support_sign_in(p_provider TEXT, p_provider_account_id TEXT, p_display_name TEXT DEFAULT NULL)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_account UUID := support_account_for_login(p_provider, p_provider_account_id, p_display_name);
BEGIN
    UPDATE support_account_logins l SET last_signed_in_at = NOW()
    WHERE l.provider = p_provider AND l.provider_account_id = p_provider_account_id;
    RETURN v_account;
END;
$$;

-- The account a Discord member is, made when the member is new (the bot meets members before they sign in, AS4).
CREATE OR REPLACE FUNCTION support.fn_support_account_for_discord(p_discord_user_id BIGINT, p_display_name TEXT DEFAULT NULL)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
BEGIN
    IF p_discord_user_id IS NULL OR p_discord_user_id <= 0 THEN
        PERFORM support_refuse(422, 'login_invalid');
    END IF;
    RETURN support_account_for_login('discord', p_discord_user_id::text, p_display_name);
END;
$$;

-- Claims the instance with the setup token: whoever completes setup becomes its owner, and the token is spent for
-- good. Open while the configured token (its SHA-256, p_token_hash) has never been spent: a new token reopens it, and
-- the sign-in that completes it becomes the owner (the lost owner's way back; every community and ticket stays).
CREATE OR REPLACE FUNCTION support.fn_support_complete_setup(
    p_token_hash BYTEA, p_provider TEXT, p_provider_account_id TEXT, p_display_name TEXT DEFAULT NULL)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_i support_instance;
    v_account UUID;
BEGIN
    IF p_token_hash IS NULL OR octet_length(p_token_hash) <> 32 THEN
        PERFORM support_refuse(422, 'setup_token_invalid');
    END IF;
    SELECT * INTO v_i FROM support_instance WHERE id FOR UPDATE;
    IF EXISTS (SELECT 1 FROM support_setup_spent s WHERE s.token_hash = p_token_hash) THEN
        PERFORM support_refuse(409, 'setup_done');
    END IF;
    v_account := support_account_for_login(p_provider, p_provider_account_id, p_display_name);
    INSERT INTO support_setup_spent (token_hash) VALUES (p_token_hash);
    UPDATE support_instance SET owner_account_id = v_account, claimed_at = NOW(), updated_at = NOW()
    WHERE id;
    PERFORM support_admin_event(NULL, 'instance_claimed', v_account, v_account,
        jsonb_build_object('previous_owner', v_i.owner_account_id, 'provider', p_provider));
    RETURN v_account;
END;
$$;

-- Adds another way in to a signed-in account. A login that is already someone else's is SU409 login_taken.
CREATE OR REPLACE FUNCTION support.fn_support_bind_login(
    p_account_id UUID, p_provider TEXT, p_provider_account_id TEXT, p_display_name TEXT DEFAULT NULL)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_owner UUID;
BEGIN
    IF NOT EXISTS (SELECT 1 FROM support_accounts a WHERE a.id = p_account_id) THEN
        PERFORM support_refuse(404, 'not_found');
    END IF;
    SELECT l.account_id INTO v_owner FROM support_account_logins l
    WHERE l.provider = p_provider AND l.provider_account_id = p_provider_account_id;
    IF FOUND THEN
        IF v_owner <> p_account_id THEN
            PERFORM support_refuse(409, 'login_taken');
        END IF;
        RETURN;
    END IF;
    BEGIN
        INSERT INTO support_account_logins (provider, provider_account_id, account_id, display_name)
        VALUES (p_provider, p_provider_account_id, p_account_id, NULLIF(left(btrim(COALESCE(p_display_name, '')), 100), ''));
    EXCEPTION
        WHEN unique_violation THEN PERFORM support_refuse(409, 'login_taken');
        WHEN check_violation THEN PERFORM support_refuse(422, 'login_invalid');
    END;
    PERFORM support_admin_event(NULL, 'login_bound', p_account_id, p_account_id, jsonb_build_object('provider', p_provider));
END;
$$;

CREATE OR REPLACE FUNCTION support.fn_support_start_session(
    p_id_hash BYTEA, p_account_id UUID, p_provider TEXT, p_provider_account_id TEXT, p_expires_at TIMESTAMPTZ)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
BEGIN
    DELETE FROM support_sessions s WHERE s.expires_at <= NOW();
    INSERT INTO support_sessions (id_hash, account_id, provider, provider_account_id, expires_at)
    VALUES (p_id_hash, p_account_id, p_provider, p_provider_account_id, p_expires_at);
END;
$$;

CREATE OR REPLACE FUNCTION support.fn_support_renew_session(p_id_hash BYTEA, p_expires_at TIMESTAMPTZ)
RETURNS VOID
LANGUAGE sql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
    UPDATE support_sessions s SET last_seen_at = NOW(), expires_at = p_expires_at
    WHERE s.id_hash = p_id_hash AND s.expires_at > NOW();
$$;

CREATE OR REPLACE FUNCTION support.fn_support_end_session(p_id_hash BYTEA)
RETURNS VOID
LANGUAGE sql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
    DELETE FROM support_sessions s WHERE s.id_hash = p_id_hash;
$$;

CREATE OR REPLACE FUNCTION support.fn_support_end_account_sessions(p_account_id UUID)
RETURNS INTEGER
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_n INTEGER;
BEGIN
    DELETE FROM support_sessions s WHERE s.account_id = p_account_id;
    GET DIAGNOSTICS v_n = ROW_COUNT;
    RETURN v_n;
END;
$$;

-- ----------------------------------------------------------------------------
-- Communities
-- ----------------------------------------------------------------------------

-- A community tenant for one Discord server, made by the instance's owner, active at once, its maker its first owner.
-- The server id is what the community's bot will serve (AS4); typing it grants nothing by itself: staff come from the
-- roles given here and from what the bot sees in that server.
CREATE OR REPLACE FUNCTION support.fn_support_create_community(
    p_actor UUID, p_key TEXT, p_guild_id BIGINT, p_name TEXT, p_attachment_ceiling_bytes BIGINT DEFAULT NULL)
RETURNS UUID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_id UUID := gen_random_uuid();
    v_name TEXT := btrim(COALESCE(p_name, ''));
BEGIN
    IF p_actor IS NULL OR NOT EXISTS (SELECT 1 FROM support_instance i WHERE i.owner_account_id = p_actor) THEN
        PERFORM support_refuse(403, 'not_instance_owner');
    END IF;
    IF p_key IS NULL OR p_key !~ '^[a-z0-9][a-z0-9-]{0,31}$' THEN
        PERFORM support_refuse(422, 'community_key_invalid');
    END IF;
    IF p_guild_id IS NULL OR p_guild_id <= 0 THEN
        PERFORM support_refuse(422, 'guild_id_invalid');
    END IF;
    IF char_length(v_name) NOT BETWEEN 1 AND 100 THEN
        PERFORM support_refuse(422, 'community_name_invalid');
    END IF;

    BEGIN
        INSERT INTO support_tenants (id, key, kind, guild_id, state, discoverable, identity_issuer, capability_source,
                                     attachment_ceiling_bytes, activated_at)
        VALUES (v_id, p_key, 'community', p_guild_id, 'active', FALSE, 'community:' || v_id::text, 'members',
                COALESCE(p_attachment_ceiling_bytes, 25 * 1024 * 1024), NOW());
    EXCEPTION
        WHEN unique_violation THEN
            IF EXISTS (SELECT 1 FROM support_tenants t WHERE t.key = p_key) THEN
                PERFORM support_refuse(409, 'community_key_taken');
            END IF;
            PERFORM support_refuse(409, 'guild_taken');
        WHEN check_violation THEN
            PERFORM support_refuse(422, 'community_invalid');
    END;
    INSERT INTO support_communities (tenant_id, name) VALUES (v_id, v_name);
    INSERT INTO support_community_members (tenant_id, account_id, role) VALUES (v_id, p_actor, 'owner');
    PERFORM support_admin_event(v_id, 'community_created', p_actor, p_actor,
        jsonb_build_object('key', p_key, 'guild_id', p_guild_id::text, 'name', v_name));
    RETURN v_id;
END;
$$;

-- One community per Discord server.
SELECT support.support_ensure('ux_support_tenants_community_guild',
    'CREATE UNIQUE INDEX ux_support_tenants_community_guild ON support.support_tenants (guild_id) WHERE kind = ''community''');

CREATE OR REPLACE FUNCTION support.fn_support_rename_community(p_tenant_id UUID, p_actor UUID, p_name TEXT)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_managed_community(p_tenant_id, p_actor);
    v_name TEXT := btrim(COALESCE(p_name, ''));
    v_old TEXT;
BEGIN
    IF char_length(v_name) NOT BETWEEN 1 AND 100 THEN
        PERFORM support_refuse(422, 'community_name_invalid');
    END IF;
    SELECT c.name INTO v_old FROM support_communities c WHERE c.tenant_id = v_t.id FOR UPDATE;
    IF v_old = v_name THEN
        RETURN;
    END IF;
    UPDATE support_communities c SET name = v_name, updated_at = NOW() WHERE c.tenant_id = v_t.id;
    PERFORM support_admin_event(v_t.id, 'community_renamed', p_actor, NULL, jsonb_build_object('from', v_old, 'to', v_name));
END;
$$;

-- Gives a person a role in the community ('owner' or 'staff'), or takes it (NULL). Only the community's managers may;
-- the last owner can't be taken away or made staff, so a community always has someone to manage it.
CREATE OR REPLACE FUNCTION support.fn_support_set_member_role(p_tenant_id UUID, p_actor UUID, p_account_id UUID, p_role TEXT)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_managed_community(p_tenant_id, p_actor);
    v_m support_community_members;
BEGIN
    IF p_role IS NOT NULL AND p_role NOT IN ('owner', 'staff') THEN
        PERFORM support_refuse(422, 'role_invalid');
    END IF;
    IF NOT EXISTS (SELECT 1 FROM support_accounts a WHERE a.id = p_account_id) THEN
        PERFORM support_refuse(404, 'not_found');
    END IF;
    SELECT * INTO v_m FROM support_community_members m WHERE m.tenant_id = v_t.id AND m.account_id = p_account_id FOR UPDATE;
    IF v_m.role IS NOT DISTINCT FROM p_role THEN
        RETURN;
    END IF;
    IF v_m.role = 'owner' AND NOT EXISTS (SELECT 1 FROM support_community_members m
               WHERE m.tenant_id = v_t.id AND m.role = 'owner' AND m.account_id <> p_account_id) THEN
        PERFORM support_refuse(409, 'last_owner', 'A community keeps at least one owner. Make someone else owner first.');
    END IF;

    IF v_m.account_id IS NULL THEN
        IF p_role IS NULL THEN
            RETURN;
        END IF;
        INSERT INTO support_community_members (tenant_id, account_id, role) VALUES (v_t.id, p_account_id, p_role);
    ELSIF p_role IS NULL AND v_m.facts_at IS NULL THEN
        DELETE FROM support_community_members m WHERE m.tenant_id = v_t.id AND m.account_id = p_account_id;
    ELSE
        UPDATE support_community_members m SET role = p_role, updated_at = NOW()
        WHERE m.tenant_id = v_t.id AND m.account_id = p_account_id;
    END IF;
    PERFORM support_admin_event(v_t.id, CASE WHEN p_role IS NULL THEN 'member_role_removed' ELSE 'member_role_set' END,
        p_actor, p_account_id, jsonb_build_object('from', v_m.role, 'to', p_role));
END;
$$;

-- The server's staff roles (its support and admin role ids, in the bot's settings for that server): whoever holds one
-- is staff here as on Discord, so only the community's managers set them, and each change is logged. NULL keeps a role,
-- 0 clears it (fn_support_upsert_discord_settings's rule).
CREATE OR REPLACE FUNCTION support.fn_support_set_community_staff_roles(
    p_tenant_id UUID, p_actor UUID, p_application_id BIGINT, p_support_role_id BIGINT, p_admin_role_id BIGINT)
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_managed_community(p_tenant_id, p_actor);
BEGIN
    IF p_application_id IS NULL OR p_application_id <= 0 THEN
        PERFORM support_refuse(422, 'application_invalid');
    END IF;
    PERFORM fn_support_upsert_discord_settings(v_t.id, p_application_id, v_t.guild_id, NULL, NULL, p_admin_role_id, p_support_role_id, NULL, NULL);
    PERFORM support_admin_event(v_t.id, 'staff_roles_set', p_actor, NULL,
        jsonb_build_object('support_role_id', p_support_role_id::text, 'admin_role_id', p_admin_role_id::text));
END;
$$;

-- What the community's bot saw of a member in its server (AS4): the Administrator permission and their role ids. The
-- web reads them with the server's configured roles (support_discord_settings) to decide staff, as the bot does.
CREATE OR REPLACE FUNCTION support.fn_support_set_member_facts(
    p_tenant_id UUID, p_account_id UUID, p_discord_admin BOOLEAN, p_discord_role_ids BIGINT[])
RETURNS VOID
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = support, pg_temp
AS $$
DECLARE
    v_t support_tenants := support_tenant_row(p_tenant_id, 'any');
BEGIN
    IF v_t.kind <> 'community' THEN
        PERFORM support_refuse(404, 'not_found');
    END IF;
    IF p_discord_admin IS NULL OR p_discord_role_ids IS NULL OR array_position(p_discord_role_ids, NULL) IS NOT NULL
       OR cardinality(p_discord_role_ids) > 250 THEN
        PERFORM support_refuse(422, 'facts_invalid');
    END IF;
    INSERT INTO support_community_members (tenant_id, account_id, discord_admin, discord_role_ids, facts_at)
    VALUES (v_t.id, p_account_id, p_discord_admin, p_discord_role_ids, NOW())
    ON CONFLICT (tenant_id, account_id) DO UPDATE SET
        discord_admin = EXCLUDED.discord_admin, discord_role_ids = EXCLUDED.discord_role_ids,
        facts_at = EXCLUDED.facts_at, updated_at = NOW();
END;
$$;

-- ----------------------------------------------------------------------------
-- Reads
-- ----------------------------------------------------------------------------

CREATE OR REPLACE VIEW support.vw_support_accounts AS
SELECT a.id AS account_id, a.display_name, a.created_at
FROM support.support_accounts a;

CREATE OR REPLACE VIEW support.vw_support_account_logins AS
SELECT l.account_id, l.provider, l.provider_account_id, l.display_name, l.created_at, l.last_signed_in_at
FROM support.support_account_logins l;

CREATE OR REPLACE VIEW support.vw_support_sessions AS
SELECT s.id_hash, s.account_id, s.provider, s.provider_account_id, s.created_at, s.last_seen_at, s.expires_at
FROM support.support_sessions s;

CREATE OR REPLACE VIEW support.vw_support_instance AS
SELECT i.owner_account_id, i.claimed_at
FROM support.support_instance i;

CREATE OR REPLACE VIEW support.vw_support_setup_spent AS
SELECT s.token_hash, s.spent_at
FROM support.support_setup_spent s;

CREATE OR REPLACE VIEW support.vw_support_communities AS
SELECT t.id AS tenant_id, t.key, t.guild_id, t.state, c.name, c.created_at
FROM support.support_tenants t
JOIN support.support_communities c ON c.tenant_id = t.id
WHERE t.kind = 'community';

CREATE OR REPLACE VIEW support.vw_support_community_members AS
SELECT m.tenant_id, m.account_id, m.role, m.discord_admin, m.discord_role_ids, m.facts_at,
       a.display_name, m.created_at, m.updated_at
FROM support.support_community_members m
JOIN support.support_accounts a ON a.id = m.account_id;

CREATE OR REPLACE VIEW support.vw_support_admin_events AS
SELECT e.id AS event_id, e.tenant_id, e.kind, e.actor_account_id, e.subject_account_id, e.detail, e.created_at
FROM support.support_admin_events e;

RESET ROLE;
