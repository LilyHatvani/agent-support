using Npgsql;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// The support schema's tenant and identity rules against a real PostgreSQL (the schema migrations;
///): the seeded integrated tenant and what a replay keeps,
/// the issuer set once, the tenant from the issuer, tenant state gating writes, activation's numbering, the reserved
/// tenant's absence from discovery, and support_runtime reaching the schema only through fn_* and vw_*.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportTenantSchemaTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private static readonly Guid Reserved = SupportDatabaseFixture.IntegratedTenantId;

    [Fact]
    public async Task The_reserved_tenant_is_seeded_once_and_a_replay_keeps_what_moved_since()
    {
        var seeded = await db.RuntimeRowAsync("SELECT * FROM support.vw_support_tenants WHERE key = 'main'");
        Assert.NotNull(seeded);
        Assert.Equal(Reserved, seeded["tenant_id"]);
        Assert.Equal("integrated", seeded["kind"]);
        Assert.Equal("provisioning", seeded["state"]);
        Assert.Null(seeded["identity_issuer"]);
        Assert.Null(seeded["guild_id"]);
        Assert.Equal(false, seeded["discoverable"]);
        Assert.Equal("adapter", seeded["capability_source"]);
        Assert.Equal(50L * 1024 * 1024, seeded["attachment_ceiling_bytes"]);

        await db.RuntimeScalarAsync<object>("SELECT * FROM support.fn_set_tenant_issuer('main', 'https://account.test')");
        await db.RuntimeScalarAsync<object>("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", Reserved));

        await db.ReplayAsync();

        var replayed = await db.RuntimeRowAsync("SELECT * FROM support.vw_support_tenants WHERE key = 'main'");
        Assert.Equal("active", replayed!["state"]);
        Assert.Equal("https://account.test", replayed["identity_issuer"]);
        Assert.Equal(1L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_tenants WHERE kind = 'integrated'"));
    }

    [Fact]
    public async Task A_second_reserved_tenant_and_a_discoverable_reserved_tenant_are_both_refused()
    {
        var second = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(
            """
            INSERT INTO support.support_tenants (key, kind, state, capability_source, attachment_ceiling_bytes)
            VALUES ('main2', 'integrated', 'provisioning', 'adapter', 1)
            """));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, second.SqlState);

        var discoverable = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(
            "UPDATE support.support_tenants SET discoverable = TRUE WHERE id = @t", ("t", Reserved)));
        Assert.Equal(PostgresErrorCodes.CheckViolation, discoverable.SqlState);
    }

    [Fact]
    public async Task The_reserved_tenant_is_absent_from_discovery_while_a_discoverable_server_is_listed()
    {
        var (listed, _, _) = await db.NewTenantAsync();
        await db.ExecuteAsync("UPDATE support.support_tenants SET discoverable = TRUE WHERE id = @t", ("t", listed));

        var directory = await db.RuntimeRowsAsync("SELECT tenant_id FROM support.vw_support_tenant_directory");
        Assert.Contains(directory, r => (Guid)r["tenant_id"]! == listed);
        Assert.DoesNotContain(directory, r => (Guid)r["tenant_id"]! == Reserved);

        var counted = await db.RuntimeScalarAsync<long>("SELECT tenant_count FROM support.vw_support_directory_counts");
        Assert.Equal(await db.ScalarAsync<long>("SELECT count(*) FROM support.support_tenants WHERE discoverable"), counted);
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_tenants WHERE discoverable AND kind = 'integrated'"));
    }

    [Fact]
    public async Task The_issuer_is_set_once_accepted_again_unchanged_and_never_replaced()
    {
        var (_, key, _) = await db.NewTenantAsync(state: "provisioning", withIssuer: false);
        var issuer = $"https://first-{SupportDatabaseFixture.Unique()}.test";

        var first = await db.RuntimeRowAsync("SELECT * FROM support.fn_set_tenant_issuer(@k, @i)", ("k", key), ("i", issuer));
        Assert.Equal(true, first!["changed"]);

        // Every the service restart writes it again: the same value is a quiet no-op.
        var again = await db.RuntimeRowAsync("SELECT * FROM support.fn_set_tenant_issuer(@k, @i)", ("k", key), ("i", issuer));
        Assert.Equal(false, again!["changed"]);

        var replaced = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_set_tenant_issuer(@k, 'https://other.test')", ("k", key)));
        Assert.Equal("SU409", replaced.SqlState);
        Assert.Equal("issuer_already_set", replaced.MessageText);
        Assert.Equal(issuer, await db.ScalarAsync<string>(
            "SELECT identity_issuer FROM support.support_tenants WHERE key = @k", ("k", key)));
    }

    [Fact]
    public async Task An_issuer_already_naming_a_tenant_cannot_name_a_second_one()
    {
        var (_, _, taken) = await db.NewTenantAsync();
        var (_, key, _) = await db.NewTenantAsync(state: "provisioning", withIssuer: false);

        var refused = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_set_tenant_issuer(@k, @i)", ("k", key), ("i", taken)));
        Assert.Equal("SU409", refused.SqlState);
        Assert.Equal("issuer_in_use", refused.MessageText);
    }

    [Fact]
    public async Task An_identity_acts_only_in_the_tenant_its_issuer_names()
    {
        var (home, _, homeIssuer) = await db.NewTenantAsync();
        var (other, _, otherIssuer) = await db.NewTenantAsync();

        var foreignIssuer = await SupportDatabaseFixture.RefusedAsync(() =>
            db.IdentityAsync(home, otherIssuer, subject: "42"));
        Assert.Equal("SU404", foreignIssuer.SqlState);
        Assert.Equal("tenant_mismatch", foreignIssuer.MessageText);

        // An identity of the home tenant, named on another tenant's write: the same not-found, nothing written.
        var person = await db.IdentityAsync(home, homeIssuer, subject: "42");
        var crossTenant = await SupportDatabaseFixture.RefusedAsync(() => db.TicketAsync(other, person));
        Assert.Equal("SU404", crossTenant.SqlState);
        Assert.Equal("tenant_mismatch", crossTenant.MessageText);
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_tickets WHERE tenant_id = @t", ("t", other)));
    }

    [Fact]
    public async Task Find_or_create_returns_one_identity_and_keeps_or_clears_its_name_by_the_three_state_rule()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var subject = $"sub-{SupportDatabaseFixture.Unique()}";

        var created = await db.IdentityAsync(tenant, issuer, subject, displayName: "Lyra");
        var kept = await db.IdentityAsync(tenant, issuer, subject, displayName: null);
        Assert.Equal(created, kept);
        Assert.Equal("Lyra", await db.RuntimeScalarAsync<string>(
            "SELECT display_name FROM support.vw_support_identities WHERE identity_id = @i", ("i", created)));

        await db.IdentityAsync(tenant, issuer, subject, displayName: "");
        Assert.Null(await db.RuntimeScalarAsync<string>(
            "SELECT display_name FROM support.vw_support_identities WHERE identity_id = @i", ("i", created)));

        var sentinel = await SupportDatabaseFixture.RefusedAsync(() => db.IdentityAsync(tenant, issuer, "erased:x"));
        Assert.Equal("subject_invalid", sentinel.MessageText);
    }

    [Fact]
    public async Task A_provisioning_tenant_refuses_writes_until_activation_and_new_numbers_follow_the_last_ingested_one()
    {
        var (tenant, key, issuer) = await db.NewTenantAsync(state: "provisioning", withIssuer: false);

        // Activation needs the issuer first (the migrated tickets would be unreachable without it).
        var noIssuer = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant)));
        Assert.Equal("tenant_issuer_unset", noIssuer.MessageText);

        await db.RuntimeExecuteAsync("SELECT * FROM support.fn_set_tenant_issuer(@k, @i)", ("k", key), ("i", issuer));
        var person = await db.IdentityAsync(tenant, issuer); // identities are found or created in any state

        var write = await SupportDatabaseFixture.RefusedAsync(() => db.TicketAsync(tenant, person));
        Assert.Equal("SU409", write.SqlState);
        Assert.Equal("tenant_not_active", write.MessageText);

        // A legacy ticket the migrator ingested while provisioning (number = its legacy id).
        await db.ExecuteAsync(
            """
            INSERT INTO support.support_tickets (tenant_id, number, requester_identity_id, subject, origin, created_via, migrated)
            VALUES (@t, 500, @p, 'Legacy', 'web', 'web', TRUE)
            """, ("t", tenant), ("p", person));

        //  item 5): only the migrator's attestation activates: the platform's store frozen and a final delta of nothing.
        foreach (var (store, changes) in new (string?, int?)[] { ("main", 0), ("support", 1), (null, null), ("support", null), ("SUPPORT", 0) })
        {
            var unattested = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
                "SELECT * FROM support.fn_support_activate_tenant(@t, @s::text, @c::integer)", ("t", tenant), ("s", store), ("c", changes)));
            Assert.Equal(("SU409", "activation_unattested"), (unattested.SqlState, unattested.MessageText));
        }
        Assert.Equal("provisioning", await db.ScalarAsync<string>("SELECT state FROM support.support_tenants WHERE id = @t", ("t", tenant)));

        var activated = await db.RuntimeRowAsync("SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant));
        Assert.Equal("active", activated!["state"]);
        Assert.Equal(501L, activated["next_number"]);

        var (_, number) = await db.TicketAsync(tenant, person);
        Assert.Equal(501L, number);

        var twice = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT * FROM support.fn_support_activate_tenant(@t, 'support', 0)", ("t", tenant)));
        Assert.Equal("tenant_active", twice.MessageText);
    }

    [Fact]
    public async Task The_runtime_reads_only_through_views_and_writes_only_through_functions()
    {
        // No table, in support or in public (the migrator's own table there).
        foreach (var sql in new[]
                 {
                     "SELECT count(*) FROM support.support_tickets",
                     "SELECT count(*) FROM support.support_tenants",
                     "UPDATE support.support_tenants SET state = 'active' WHERE key = 'main'",
                     "SELECT count(*) FROM public.support_schema_migrations",
                 })
        {
            var refused = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(sql));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }

        // No helper: only fn_* are granted.
        var helper = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "SELECT support.support_refuse(409, 'x')"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, helper.SqlState);

        Assert.True(await db.RuntimeScalarAsync<long>("SELECT count(*) FROM support.vw_support_tenants") >= 1);
    }

    [Fact]
    public async Task A_write_privilege_granted_on_a_view_is_taken_back_by_the_next_replay()
    {
        // vw_support_tenants is a single-table view PostgreSQL makes auto-updatable, run with support_owner's rights: a
        // stray grant would let the runtime set a tenant to provisioning and then wipe it.
        await db.ExecuteAsync("GRANT ALL ON support.vw_support_tenants, support.vw_support_categories TO support_runtime");
        await db.ReplayAsync();

        var refused = await SupportDatabaseFixture.RefusedAsync(() => db.RuntimeExecuteAsync(
            "UPDATE support.vw_support_tenants SET state = 'provisioning' WHERE key = 'main'"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);

        var writable = await db.RuntimeRowsAsync(
            """
            SELECT c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'support' AND c.relkind IN ('v', 'm')
              AND has_table_privilege('support_runtime', c.oid, 'INSERT, UPDATE, DELETE, TRUNCATE, REFERENCES, TRIGGER')
            """);
        Assert.Empty(writable);
        Assert.True(await db.RuntimeScalarAsync<long>("SELECT count(*) FROM support.vw_support_tenants") >= 1);
    }

    [Fact]
    public async Task A_tenant_scoped_view_reads_nothing_without_a_tenant_and_only_its_tenant_with_one()
    {
        var (a, _, issuerA) = await db.NewTenantAsync();
        var (b, _, issuerB) = await db.NewTenantAsync();
        await db.TicketAsync(a, await db.IdentityAsync(a, issuerA));
        await db.TicketAsync(b, await db.IdentityAsync(b, issuerB));

        var scoped = new[]
        {
            "vw_support_categories", "vw_support_tickets", "vw_support_requester_unread", "vw_support_ticket_messages",
            "vw_support_ticket_events", "vw_support_ticket_refs", "vw_support_attachments", "vw_support_upload_records",
            "vw_support_transport_bindings", "vw_support_delivery_owners", "vw_support_deliveries",
            "vw_support_discord_settings", "vw_support_jobs", "vw_support_legacy_map", "vw_support_ticket_summary",
            // Requests (0005_requests.sql).
            "vw_support_request_kinds", "vw_support_requests", "vw_support_request_filings", "vw_support_request_files",
            "vw_support_request_events", "vw_support_request_reporter_events", "vw_support_request_links",
            // The MCP door (0006_mcp.sql).
            "vw_support_ticket_tags", "vw_support_agent_connections", "vw_support_agent_settings", "vw_support_agent_approvals",
            "vw_support_agent_replies", "vw_support_agent_actions", "vw_support_person_requests",
        };
        // Every view is either in this list or one of the deliberately global reads, so a new view can't skip it. The
        // standalone core's are global: accounts, logins and sessions belong to the instance, not to a tenant, and its
        // community reads are filtered by tenant in every query that reads them (SupportCommunityStore).
        var all = (await db.RuntimeRowsAsync(
                "SELECT viewname FROM pg_views WHERE schemaname = 'support' ORDER BY viewname"))
            .Select(r => (string)r["viewname"]!).ToArray();
        Assert.Equal(scoped.Concat(new[]
            {
                "vw_support_directory_counts", "vw_support_identities", "vw_support_tenant_directory", "vw_support_tenants",
                "vw_support_accounts", "vw_support_account_logins", "vw_support_sessions", "vw_support_instance",
                "vw_support_communities", "vw_support_community_members", "vw_support_admin_events", "vw_support_setup_spent",
            })
            .Order(StringComparer.Ordinal), all);

        foreach (var view in scoped)
        {
            Assert.Empty(await db.RuntimeRowsAsTenantAsync(null, $"SELECT * FROM support.{view}"));
            var rows = await db.RuntimeRowsAsTenantAsync(a, $"SELECT tenant_id FROM support.{view}");
            Assert.All(rows, r => Assert.Equal(a, r["tenant_id"]));
        }
        Assert.NotEmpty(await db.RuntimeRowsAsTenantAsync(a, "SELECT * FROM support.vw_support_tickets"));
        Assert.NotEmpty(await db.RuntimeRowsAsTenantAsync(b, "SELECT * FROM support.vw_support_tickets"));

        // SET LOCAL: the next transaction on the same pooled session starts unscoped again.
        Assert.Empty(await db.RuntimeRowsAsTenantAsync(null, "SELECT * FROM support.vw_support_tickets"));
    }

    [Fact]
    public async Task The_set_of_support_functions_the_runtime_may_call_is_exactly_the_contract()
    {
        string[] expected =
        [
            "fn_set_tenant_issuer(p_key text, p_issuer text)",
            "fn_support_activate_tenant(p_tenant_id uuid, p_source_store text, p_final_delta_changes integer)",
            "fn_support_add_discord_attachment(p_tenant_id uuid, p_discord_message_id bigint, p_object_key text, p_file_name text, p_size_bytes bigint, p_content_type text, p_discord_attachment_id bigint, p_sha256 text)",
            "fn_support_add_message(p_tenant_id uuid, p_number bigint, p_author_identity_id uuid, p_author_role text, p_visibility text, p_content text, p_origin text, p_client_message_id text, p_staff_masked boolean, p_is_assistant boolean, p_set_waiting boolean, p_discord_message_id bigint, p_attachments jsonb, p_via_caller text)",
            "fn_support_assign(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_assignee_identity_id uuid, p_via_caller text)",
            "fn_support_bind_transport(p_tenant_id uuid, p_number bigint, p_application_id bigint, p_guild_id bigint, p_channel_id bigint, p_actor_identity_id uuid, p_via_caller text)",
            "fn_support_claim_deliveries(p_tenant_id uuid, p_owner_kind text, p_application_id bigint, p_limit integer, p_lease_seconds integer)",
            "fn_support_complete_delivery(p_tenant_id uuid, p_delivery_id uuid, p_owner_kind text, p_application_id bigint, p_delivered_ref text)",
            "fn_support_complete_erasure_target(p_tenant_id uuid, p_job_id uuid, p_object_key text, p_succeeded boolean, p_error text)",
            "fn_support_create_category(p_tenant_id uuid, p_name text, p_description text, p_emoji text, p_sort_order integer, p_default_priority text, p_accepts_intake boolean)",
            "fn_support_create_ticket(p_tenant_id uuid, p_requester_identity_id uuid, p_subject text, p_origin text, p_created_via text, p_actor_identity_id uuid, p_category_id uuid, p_client_request_id text, p_refs jsonb, p_via_caller text)",
            "fn_support_deactivate_category(p_tenant_id uuid, p_category_id uuid)",
            "fn_support_decline_reopen(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_note text, p_via_caller text)",
            "fn_support_defer_delivery(p_tenant_id uuid, p_delivery_id uuid, p_application_id bigint, p_reason text, p_wait text)",
            "fn_support_enqueue_delivery(p_tenant_id uuid, p_number bigint, p_owner_kind text, p_kind text, p_payload jsonb, p_idempotency_key text, p_message_id uuid, p_recipient_identity_id uuid)",
            "fn_support_ensure_identity(p_tenant_id uuid, p_issuer text, p_subject text, p_display_name text)",
            "fn_support_fail_delivery(p_tenant_id uuid, p_delivery_id uuid, p_owner_kind text, p_application_id bigint, p_reason text, p_retryable boolean)",
            "fn_support_ingest_attachment(p_tenant_id uuid, p_legacy_attachment_id bigint, p_message_legacy_id bigint, p_uploader_sub text, p_object_key text, p_file_name text, p_content_type text, p_size_bytes bigint, p_sha256 text, p_reuse boolean)",
            "fn_support_ingest_batch(p_tenant_id uuid, p_checkpoint bigint, p_batch jsonb)",
            "fn_support_ingest_deliveries(p_tenant_id uuid, p_checkpoint bigint, p_deliveries jsonb)",
            "fn_support_merge_identities(p_tenant_id uuid, p_issuer text, p_from_subject text, p_to_subject text)",
            "fn_support_mint_upload(p_tenant_id uuid, p_uploader_identity_id uuid, p_actor_role text, p_file_name text, p_content_type text, p_size_bytes bigint, p_ticket_number bigint)",
            "fn_support_reopen(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_note text, p_via_caller text)",
            "fn_support_request_erasure(p_tenant_id uuid, p_subject text, p_requested_by_caller text)",
            "fn_support_request_reopen(p_tenant_id uuid, p_number bigint, p_requester_identity_id uuid, p_note text, p_via_caller text)",
            "fn_support_run_erasure(p_tenant_id uuid, p_job_id uuid)",
            "fn_support_set_category(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_category_id uuid, p_via_caller text)",
            "fn_support_set_delivery_owner(p_tenant_id uuid, p_transport text, p_application_id bigint)",
            "fn_support_set_priority(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_priority text, p_via_caller text)",
            "fn_support_set_status(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_actor_role text, p_status text, p_via_caller text)",
            "fn_support_sweep_upload_records(p_tenant_id uuid, p_limit integer)",
            "fn_support_unbind_transport(p_tenant_id uuid, p_number bigint, p_reason text, p_actor_identity_id uuid, p_via_caller text)",
            "fn_support_update_category(p_tenant_id uuid, p_category_id uuid, p_name text, p_description text, p_emoji text, p_sort_order integer, p_default_priority text, p_accepts_intake boolean, p_is_active boolean)",
            "fn_support_upsert_discord_settings(p_tenant_id uuid, p_application_id bigint, p_guild_id bigint, p_ticket_channel_category_id bigint, p_log_channel_id bigint, p_admin_role_id bigint, p_support_role_id bigint, p_max_open_per_requester integer, p_welcome_message text)",
            "fn_support_wipe_provisioning_tenant(p_tenant_id uuid)",
            // The standalone core (0003_standalone.sql).
            "fn_support_ensure_integrated_tenant(p_key text)",
            "fn_support_sign_in(p_provider text, p_provider_account_id text, p_display_name text)",
            "fn_support_account_for_discord(p_discord_user_id bigint, p_display_name text)",
            "fn_support_complete_setup(p_token_hash bytea, p_provider text, p_provider_account_id text, p_display_name text)",
            "fn_support_bind_login(p_account_id uuid, p_provider text, p_provider_account_id text, p_display_name text)",
            "fn_support_start_session(p_id_hash bytea, p_account_id uuid, p_provider text, p_provider_account_id text, p_expires_at timestamp with time zone)",
            "fn_support_renew_session(p_id_hash bytea, p_expires_at timestamp with time zone)",
            "fn_support_end_session(p_id_hash bytea)",
            "fn_support_end_account_sessions(p_account_id uuid)",
            "fn_support_create_community(p_actor uuid, p_key text, p_guild_id bigint, p_name text, p_attachment_ceiling_bytes bigint)",
            "fn_support_rename_community(p_tenant_id uuid, p_actor uuid, p_name text)",
            "fn_support_set_member_role(p_tenant_id uuid, p_actor uuid, p_account_id uuid, p_role text)",
            "fn_support_set_member_facts(p_tenant_id uuid, p_account_id uuid, p_discord_admin boolean, p_discord_role_ids bigint[])",
            "fn_support_set_community_staff_roles(p_tenant_id uuid, p_actor uuid, p_application_id bigint, p_support_role_id bigint, p_admin_role_id bigint)",
            // Requests (0005_requests.sql).
            "fn_support_file_request(p_tenant_id uuid, p_reporter_identity_id uuid, p_filing_id uuid, p_kind text, p_title text, p_summary text, p_bug jsonb, p_source text, p_client_request_id text, p_files jsonb, p_via_caller text)",
            "fn_support_set_request_status(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_status text, p_note text, p_staff_note text, p_resolution_note text, p_via_caller text)",
            "fn_support_update_request(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_title text, p_priority text, p_area text, p_assignee_identity_id uuid, p_clear_assignee boolean, p_staff_note text, p_via_caller text)",
            "fn_support_merge_request(p_tenant_id uuid, p_number bigint, p_into_number bigint, p_actor_identity_id uuid, p_note text, p_staff_note text, p_via_caller text)",
            "fn_support_mark_request_shipped(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_ref text, p_note text, p_staff_note text, p_via_caller text)",
            "fn_support_ask_request_reporter(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_question text, p_idempotency_key text, p_filing_id uuid, p_subject text, p_via_caller text)",
            "fn_support_revert_request_event(p_tenant_id uuid, p_number bigint, p_event_id bigint, p_actor_identity_id uuid, p_via_caller text)",
            "fn_support_upsert_request_kind(p_tenant_id uuid, p_kind text, p_label text, p_description text, p_form text, p_is_active boolean, p_sort_order integer)",
            "fn_support_erase_requests(p_tenant_id uuid, p_job_id uuid)",
            // The MCP door (0006_mcp.sql).
            "fn_support_set_ticket_tags(p_tenant_id uuid, p_number bigint, p_actor_identity_id uuid, p_tags text[], p_via_caller text)",
            "fn_support_request_person(p_tenant_id uuid, p_number bigint, p_requester_identity_id uuid)",
            "fn_support_create_agent_connection(p_tenant_id uuid, p_connection_id uuid, p_account_id uuid, p_label text, p_agent_name text, p_client_id text, p_authorization_id text)",
            "fn_support_resolve_agent_connection(p_connection_id uuid, p_authorization_id text)",
            "fn_support_agent_connection_refusal(p_authorization_id text)",
            "fn_support_set_agent_connection(p_tenant_id uuid, p_account_id uuid, p_connection_id uuid, p_level text, p_confirm_full boolean, p_read_notes boolean, p_set_read_notes boolean, p_label text)",
            "fn_support_revoke_agent_connection(p_tenant_id uuid, p_account_id uuid, p_connection_id uuid)",
            "fn_support_set_agent_settings(p_tenant_id uuid, p_account_id uuid, p_send_hold_seconds integer, p_set_categories boolean, p_category_ids uuid[])",
            "fn_support_create_agent_approval(p_tenant_id uuid, p_connection_id uuid, p_action text, p_ticket_number bigint, p_request_number bigint, p_payload jsonb, p_needs text, p_why text, p_read_seq bigint)",
            "fn_support_decide_agent_approval(p_tenant_id uuid, p_number bigint, p_account_id uuid, p_approve boolean, p_seen_seq bigint, p_note text)",
            "fn_support_agent_note(p_tenant_id uuid, p_connection_id uuid, p_approval_id uuid, p_number bigint, p_content text, p_read_seq bigint)",
            "fn_support_agent_ticket_fields(p_tenant_id uuid, p_connection_id uuid, p_approval_id uuid, p_number bigint, p_status text, p_priority text, p_set_category boolean, p_category_id uuid, p_tags text[], p_set_assignee boolean, p_assignee_identity_id uuid, p_read_seq bigint)",
            "fn_support_hold_agent_reply(p_tenant_id uuid, p_connection_id uuid, p_approval_id uuid, p_kind text, p_ticket_number bigint, p_request_number bigint, p_content text, p_set_status text, p_read_seq bigint)",
            "fn_support_stop_agent_reply(p_tenant_id uuid, p_reply_id uuid, p_actor_identity_id uuid, p_account_id uuid)",
            "fn_support_release_agent_reply(p_tenant_id uuid, p_reply_id uuid)",
            "fn_support_due_agent_replies(p_limit integer)",
            "fn_support_mark_agent_reply_fanned_out(p_tenant_id uuid, p_reply_id uuid)",
            "fn_support_agent_file_request(p_tenant_id uuid, p_connection_id uuid, p_approval_id uuid, p_for_ticket_number bigint, p_filing_id uuid, p_kind text, p_title text, p_summary text, p_bug jsonb)",
            "fn_support_agent_triage_request(p_tenant_id uuid, p_connection_id uuid, p_approval_id uuid, p_number bigint, p_status text, p_note text, p_priority text, p_area text, p_set_assignee boolean, p_assignee_identity_id uuid)",
            "fn_support_retract_message(p_tenant_id uuid, p_number bigint, p_message_id uuid, p_actor_identity_id uuid)",
            "fn_support_reverse_agent_action(p_tenant_id uuid, p_action_id bigint, p_actor_identity_id uuid, p_account_id uuid)",
        ];

        var actual = (await db.RuntimeRowsAsync(
                """
                SELECT p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ')' AS sig
                FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
                WHERE n.nspname = 'support' AND has_function_privilege('support_runtime', p.oid, 'EXECUTE')
                """))
            .Select(r => (string)r["sig"]!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual);
    }

    [Fact]
    public async Task Every_support_function_is_owned_by_support_owner_and_every_writer_is_a_pinned_definer_nobody_else_may_call()
    {
        var functions = await db.RuntimeRowsAsync(
            """
            SELECT p.proname, p.prosecdef, pg_get_userbyid(p.proowner) AS owner, p.proconfig::text AS config,
                   has_function_privilege('public', p.oid, 'EXECUTE') AS public_exec,
                   has_function_privilege('support_runtime', p.oid, 'EXECUTE') AS runtime_exec
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname = 'support'
            """);
        Assert.NotEmpty(functions);
        foreach (var f in functions)
        {
            var name = (string)f["proname"]!;
            Assert.Equal("support_owner", f["owner"]);
            Assert.Equal(false, f["public_exec"]);
            Assert.Contains("search_path=support, pg_temp", (string?)f["config"] ?? "");
            Assert.Equal(name.StartsWith("fn_", StringComparison.Ordinal), f["runtime_exec"]);
            if (name.StartsWith("fn_", StringComparison.Ordinal))
                Assert.Equal(true, f["prosecdef"]);
        }

        var relations = await db.RuntimeRowsAsync(
            """
            SELECT c.relname, c.relkind::text AS kind, pg_get_userbyid(c.relowner) AS owner,
                   has_table_privilege('support_runtime', c.oid, 'SELECT') AS runtime_select
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'support' AND c.relkind IN ('r', 'v')
            """);
        foreach (var r in relations)
        {
            Assert.Equal("support_owner", r["owner"]);
            Assert.Equal((string)r["kind"]! == "v", r["runtime_select"]);
        }
    }
}
