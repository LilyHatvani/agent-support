-- Re-asserted after every boot migration (SupportSchema.MigrateAsync): what support_runtime may reach, and nothing else.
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
