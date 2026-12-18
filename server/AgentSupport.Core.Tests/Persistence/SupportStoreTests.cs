using AgentSupport.Core.Lifecycle;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using AgentSupport.Core.References;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Core.Tickets;
using Npgsql;
using Xunit;

namespace AgentSupport.Core.Tests.Persistence;

/// <summary>
/// The support stores against a scratch community database, connected as <c>support_runtime</c> (what the service's login
/// holds): tenant-scoped reads, refusals mapped to their codes, the projector over what the stores return, and the C#
/// status machine held equal to the schema's.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportStoreTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private SupportTicketStore Tickets => new(db.Runtime);

    private async Task<(Guid Tenant, Guid Requester, Guid Staff)> ArrangeAsync()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var requester = await db.IdentityAsync(tenant, issuer, displayName: "Rae Requester");
        var staff = await db.IdentityAsync(tenant, issuer, displayName: "Sam Staff");
        return (tenant, requester, staff);
    }

    private static NewSupportMessage Requester(Guid id, string content, string? clientMessageId = null) => new()
    {
        AuthorIdentityId = id, AuthorRole = MessageAuthorRole.Requester, Visibility = MessageVisibility.Public,
        Content = content, Origin = "web", ClientMessageId = clientMessageId,
    };

    private Task<CreatedTicket> FileAsync(Guid tenant, Guid requester, string clientRequestId, params EntityReference[] refs) =>
        Tickets.CreateAsync(tenant, new NewSupportTicket
        {
            RequesterIdentityId = requester,
            Subject = "Can't sign in",
            Origin = "web",
            CreatedVia = "web",
            ClientRequestId = clientRequestId,
            Messages = [Requester(requester, "It says my password is wrong.", clientRequestId + ":m1")],
            Refs = refs,
        });

    [Fact]
    public async Task A_view_read_without_the_tenant_setting_returns_nothing()
    {
        var (tenant, requester, _) = await ArrangeAsync();
        var created = await FileAsync(tenant, requester, "no-setting");

        // The runtime login, no support.tenant_id: the views fail closed.
        await using (var connection = await db.Runtime.OpenConnectionAsync())
        await using (var command = new NpgsqlCommand(
                         "SELECT count(*) FROM support.vw_support_tickets WHERE tenant_id = @t", connection))
        {
            command.Parameters.AddWithValue("t", tenant);
            Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        }

        // The store scopes its transaction, so the same ticket is there.
        Assert.Equal(created.Number, (await Tickets.GetAsync(tenant, created.Number))!.Number);
    }

    [Fact]
    public async Task A_stores_reads_see_only_the_scoped_tenants_rows()
    {
        var (tenant, requester, _) = await ArrangeAsync();
        var (other, otherRequester, _) = await ArrangeAsync();
        var mine = await FileAsync(tenant, requester, "scope-mine");
        var theirs = await FileAsync(other, otherRequester, "scope-theirs");

        // Numbers are per tenant (both start at 1): the same number in the other tenant is the other tenant's ticket.
        Assert.Equal(mine.Number, theirs.Number);
        var otherTicket = await Tickets.GetAsync(other, mine.Number);
        Assert.NotNull(otherTicket);
        Assert.Equal((other, theirs.TicketId), (otherTicket.TenantId, otherTicket.Id));
        Assert.Empty((await Tickets.ListForRequesterAsync(tenant, otherRequester, null, null, 50)).Items);
        Assert.Null(await Tickets.GetTranscriptAsync(tenant, mine.Number + 1));

        var page = await Tickets.ListForStaffAsync(tenant, new StaffTicketQuery());
        Assert.Equal([mine.TicketId], page.Items.Select(row => row.Ticket.Id));
    }

    [Fact]
    public async Task A_ticket_round_trips_and_the_projector_keeps_internal_notes_from_the_requester()
    {
        var (tenant, requester, staff) = await ArrangeAsync();
        var created = await FileAsync(tenant, requester, "round-trip", new EntityReference(EntityReferenceKind.FiledReport, "12"));

        await Tickets.AddMessageAsync(tenant, created.Number, new NewSupportMessage
        {
            AuthorIdentityId = staff, AuthorRole = MessageAuthorRole.Staff, Visibility = MessageVisibility.Internal,
            Content = "INTERNAL-NOTE: reset via admin", Origin = "web",
        });
        var reply = await Tickets.AddMessageAsync(tenant, created.Number, new NewSupportMessage
        {
            AuthorIdentityId = staff, AuthorRole = MessageAuthorRole.Staff, Visibility = MessageVisibility.Public,
            StaffMasked = true, Content = "We reset it for you.", Origin = "web", SetWaiting = true, ClientMessageId = "reply-1",
        });
        Assert.Equal((TicketStatus.Waiting, true), (reply.Status, reply.StatusChanged));

        var again = await Tickets.AddMessageAsync(tenant, created.Number, new NewSupportMessage
        {
            AuthorIdentityId = staff, AuthorRole = MessageAuthorRole.Staff, Visibility = MessageVisibility.Public,
            StaffMasked = true, Content = "We reset it for you.", Origin = "web", SetWaiting = true, ClientMessageId = "reply-1",
        });
        Assert.True(again.Duplicate);
        Assert.Equal(reply.MessageId, again.MessageId);

        var transcript = await Tickets.GetTranscriptAsync(tenant, created.Number);
        Assert.NotNull(transcript);
        Assert.Equal(["filed_report:12"], transcript.Refs.Select(r => r.Ref));
        Assert.Contains(transcript.Events, e => e.Kind == TicketEventKind.Created);

        var requesterPage = await Tickets.GetMessagesAsync(tenant, created.Number, publicOnly: true, beforeSeq: null, limit: 50);
        var allPage = await Tickets.GetMessagesAsync(tenant, created.Number, publicOnly: false, beforeSeq: null, limit: 50);
        Assert.Equal(2, requesterPage.Messages.Count);
        Assert.Equal(3, allPage.Messages.Count);

        var projected = Assert.IsType<ProjectedTicket.ForRequester>(Audience.Project(
            transcript with { Messages = allPage.Messages, Attachments = allPage.Attachments },
            SupportViewer.Requester(requester)));
        Assert.DoesNotContain(projected.Messages, m => m.Content.Contains("INTERNAL-NOTE", StringComparison.Ordinal));
        Assert.Equal(Audience.SupportTeamName, projected.Messages[^1].Author.DisplayName);
        Assert.Equal(TicketStatus.Waiting.ToWire(), projected.Ticket.Status);
    }

    [Fact]
    public async Task A_repeated_request_id_answers_the_first_ticket_without_a_second_message()
    {
        var (tenant, requester, _) = await ArrangeAsync();

        var first = await FileAsync(tenant, requester, "dup-req");
        var second = await FileAsync(tenant, requester, "dup-req");

        Assert.True(first.Created);
        Assert.False(second.Created);
        Assert.Equal(first.Number, second.Number);
        Assert.Single((await Tickets.GetMessagesAsync(tenant, first.Number, false, null, 50)).Messages);
    }

    [Fact]
    public async Task Refusals_carry_their_code_and_every_404_reads_as_not_found()
    {
        var (tenant, requester, staff) = await ArrangeAsync();
        var created = await FileAsync(tenant, requester, "refusals");

        var reopen = await Assert.ThrowsAsync<SupportRefusalException>(() => Tickets.ReopenAsync(tenant, created.Number, staff, "why"));
        Assert.Equal((409, LifecycleCodes.TicketNotClosed), (reopen.Status, reopen.Code));

        var noNote = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            Tickets.DeclineReopenAsync(tenant, created.Number, staff, " "));
        Assert.Equal((422, LifecycleCodes.NoteRequired), (noNote.Status, noNote.Code));

        var missing = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            Tickets.SetStatusAsync(tenant, created.Number + 999, staff, StatusActor.Staff, TicketStatus.Resolved));
        Assert.Equal((404, SupportRefusalException.NotFoundCode, "ticket_not_found"), (missing.Status, missing.Code, missing.DatabaseCode));

        var (other, _, _) = await ArrangeAsync();
        var crossTenant = await Assert.ThrowsAsync<SupportRefusalException>(() =>
            Tickets.SetStatusAsync(other, created.Number, staff, StatusActor.Staff, TicketStatus.Resolved));
        Assert.Equal((404, SupportRefusalException.NotFoundCode), (crossTenant.Status, crossTenant.Code));
    }

    [Fact]
    public async Task The_requester_list_pages_by_cursor_and_unread_follows_the_latest_public_message()
    {
        var (tenant, requester, staff) = await ArrangeAsync();
        var numbers = new List<long>();
        for (var i = 0; i < 3; i++) numbers.Add((await FileAsync(tenant, requester, $"page-{i}")).Number);

        var first = await Tickets.ListForRequesterAsync(tenant, requester, null, null, 2);
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.NextCursor);
        var second = await Tickets.ListForRequesterAsync(tenant, requester, null, first.NextCursor, 2);
        Assert.Single(second.Items);
        Assert.Equal(numbers.Order(), first.Items.Concat(second.Items).Select(r => r.Ticket.Number).Order());

        Assert.False(await Tickets.HasUnreadAsync(tenant, requester));
        await Tickets.AddMessageAsync(tenant, numbers[0], new NewSupportMessage
        {
            AuthorIdentityId = staff, AuthorRole = MessageAuthorRole.Staff, Visibility = MessageVisibility.Public,
            Content = "Which browser?", Origin = "web",
        });
        Assert.True(await Tickets.HasUnreadAsync(tenant, requester));
    }

    /// <summary>A requester's list as they read it: its rows in order, and the cursor of a one-row page.</summary>
    private async Task<(string List, string? Cursor)> RequesterListAsync(Guid tenant, Guid requester)
    {
        var page = await Tickets.ListForRequesterAsync(tenant, requester, null, null, 50);
        var first = await Tickets.ListForRequesterAsync(tenant, requester, null, null, 1);
        return (string.Join('|', page.Items.Select(r => Audience.RequesterSummary(r, requester))), first.NextCursor);
    }

    [Fact]
    public async Task Staffs_internal_work_moves_neither_the_requesters_time_nor_their_lists_order_nor_its_cursor()
    {
        var (tenant, requester, staff) = await ArrangeAsync();
        var older = (await FileAsync(tenant, requester, "quiet-1")).Number;
        var newer = (await FileAsync(tenant, requester, "quiet-2")).Number;
        // In progress first: assigning an open ticket changes its status, which is the requester's to read.
        foreach (var number in new[] { older, newer })
            await Tickets.SetStatusAsync(tenant, number, staff, StatusActor.Staff, TicketStatus.InProgress);
        var before = await RequesterListAsync(tenant, requester);
        var own = (await Tickets.GetAsync(tenant, older))!;

        await Tickets.AddMessageAsync(tenant, older, new NewSupportMessage
        {
            AuthorIdentityId = staff, AuthorRole = MessageAuthorRole.Staff, Visibility = MessageVisibility.Internal, Content = "Between us.", Origin = "web",
        });
        Assert.Equal(before, await RequesterListAsync(tenant, requester));
        Assert.True(await Tickets.SetPriorityAsync(tenant, older, staff, "urgent"));
        Assert.Equal(before, await RequesterListAsync(tenant, requester));
        Assert.True((await Tickets.AssignAsync(tenant, older, staff, staff)).Changed);
        Assert.Equal(before, await RequesterListAsync(tenant, requester));
        await db.ExecuteAsync("UPDATE support.support_tickets SET legal_hold_until = NOW() + INTERVAL '1 day', updated_at = NOW() WHERE tenant_id = @t AND number = @n",
            ("t", tenant), ("n", older));
        Assert.Equal(before, await RequesterListAsync(tenant, requester));

        var after = (await Tickets.GetAsync(tenant, older))!;
        Assert.Equal(own.RequesterUpdatedAt, after.RequesterUpdatedAt);
        Assert.True(after.UpdatedAt > own.UpdatedAt);   // staff still read the real time, and their inbox leads with it
        Assert.Equal(older, (await Tickets.ListForStaffAsync(tenant, new StaffTicketQuery { Limit = 50 })).Items[0].Ticket.Number);
    }

    [Fact]
    public async Task What_the_requester_can_read_moves_their_time_and_the_ticket_to_the_top()
    {
        var (tenant, requester, staff) = await ArrangeAsync();
        var number = (await FileAsync(tenant, requester, "moves-1")).Number;
        await FileAsync(tenant, requester, "moves-2");

        async Task Moves(Func<Task> write)
        {
            var before = (await Tickets.GetAsync(tenant, number))!.RequesterUpdatedAt;
            await write();
            var after = (await Tickets.GetAsync(tenant, number))!.RequesterUpdatedAt;
            Assert.True(after > before, $"{after:O} is not after {before:O}");
            var top = (await Tickets.ListForRequesterAsync(tenant, requester, null, null, 50)).Items[0].Ticket;
            Assert.Equal((number, after), (top.Number, top.RequesterUpdatedAt));
        }

        await Moves(() => Tickets.SetStatusAsync(tenant, number, staff, StatusActor.Staff, TicketStatus.InProgress));
        await Moves(() => Tickets.AddMessageAsync(tenant, number, new NewSupportMessage
        {
            AuthorIdentityId = staff, AuthorRole = MessageAuthorRole.Staff, Visibility = MessageVisibility.Public, Content = "Try again now.", Origin = "web",
        }));
        await Moves(() => Tickets.AddMessageAsync(tenant, number, Requester(requester, "It works.")));
        await Moves(() => Tickets.SetStatusAsync(tenant, number, staff, StatusActor.Staff, TicketStatus.Closed));
        await Moves(() => Tickets.RequestReopenAsync(tenant, number, requester, "It broke again."));
        await Moves(() => Tickets.DeclineReopenAsync(tenant, number, staff, "Please open a new one."));
        await Moves(() => Tickets.ReopenAsync(tenant, number, staff, "Our mistake."));

        // A category is staff's to set, but the requester reads it, so its move is a change they can see.
        var category = await new SupportCategoryStore(db.Runtime).CreateAsync(tenant, new SupportCategoryChange { Name = "Moves" });
        await Moves(() => Tickets.SetCategoryAsync(tenant, number, staff, category));
        await Moves(() => Tickets.SetCategoryAsync(tenant, number, staff, null));
    }

    [Fact]
    public async Task The_requesters_list_pages_in_their_own_order_without_a_gap_or_a_repeat()
    {
        var (tenant, requester, staff) = await ArrangeAsync();
        var numbers = new List<long>();
        for (var i = 0; i < 5; i++) numbers.Add((await FileAsync(tenant, requester, $"order-{i}")).Number);
        foreach (var number in numbers.Take(3)) await Tickets.SetPriorityAsync(tenant, number, staff, "high");

        var seen = new List<long>();
        string? cursor = null;
        do
        {
            var page = await Tickets.ListForRequesterAsync(tenant, requester, null, cursor, 2);
            seen.AddRange(page.Items.Select(r => r.Ticket.Number));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        Assert.Equal(numbers.AsEnumerable().Reverse(), seen);

        // A cursor from a host without the requester's own order (a deploy under way) starts the list again, never an error.
        var old = (await Tickets.ListForStaffAsync(tenant, new StaffTicketQuery { Limit = 1 })).NextCursor;
        Assert.NotNull(old);
        Assert.Equal(numbers[^1], (await Tickets.ListForRequesterAsync(tenant, requester, null, old, 2)).Items[0].Ticket.Number);
    }

    public static TheoryData<TicketStatus, TicketStatus> EveryPair()
    {
        var data = new TheoryData<TicketStatus, TicketStatus>();
        foreach (var from in Enum.GetValues<TicketStatus>())
            foreach (var to in Enum.GetValues<TicketStatus>())
                data.Add(from, to);
        return data;
    }

    /// <summary>
    /// The machine and the schema judge every staff status change alike. One recorded divergence: the schema answers a
    /// change to the status the ticket already has as a no-op (changed = false), where /  read it as a
    /// refused transition; the director decides which side moves ('s report).
    /// </summary>
    [Theory]
    [MemberData(nameof(EveryPair))]
    public async Task The_csharp_machine_and_the_schema_agree_on_every_staff_status_change(TicketStatus from, TicketStatus to)
    {
        var (tenant, requester, staff) = await ArrangeAsync();
        var created = await FileAsync(tenant, requester, $"drift-{from}-{to}");
        await db.ExecuteAsync("UPDATE support.support_tickets SET status = @s WHERE tenant_id = @t AND number = @n",
            ("s", from.ToWire()), ("t", tenant), ("n", created.Number));

        var machine = TicketStateMachine.Apply(new TicketLifecycle(from, null), new LifecycleAction.SetStatus(to));

        StatusResult? applied = null;
        SupportRefusalException? refused = null;
        try
        {
            applied = await Tickets.SetStatusAsync(tenant, created.Number, staff, StatusActor.Staff, to);
        }
        catch (SupportRefusalException ex)
        {
            refused = ex;
        }

        if (from == to)
        {
            Assert.IsType<LifecycleOutcome.Refused>(machine);
            Assert.Equal(false, applied?.Changed); // the recorded divergence
            return;
        }

        switch (machine)
        {
            case LifecycleOutcome.Applied:
                Assert.Null(refused);
                Assert.Equal((to, true), (applied!.Status, applied.Changed));
                break;
            case LifecycleOutcome.Refused r:
                Assert.NotNull(refused);
                Assert.Equal((r.HttpStatus, r.Code), (refused.Status, refused.Code));
                break;
        }
    }

    [Fact]
    public async Task Categories_round_trip_and_a_deactivated_one_leaves_the_active_list()
    {
        var (tenant, _, _) = await ArrangeAsync();
        var categories = new SupportCategoryStore(db.Runtime);

        var id = await categories.CreateAsync(tenant, new SupportCategoryChange { Name = "Account", Emoji = "🔑", DefaultPriority = "high", SortOrder = 2 });
        var taken = await Assert.ThrowsAsync<SupportRefusalException>(() => categories.CreateAsync(tenant, new SupportCategoryChange { Name = "Account" }));
        Assert.Equal((409, "category_name_taken"), (taken.Status, taken.Code));

        // An update naming nothing changes nothing; one member changes only that member.
        await categories.UpdateAsync(tenant, id, new SupportCategoryChange());
        await categories.UpdateAsync(tenant, id, new SupportCategoryChange { Description = "Sign-in and security" });
        var read = await categories.GetAsync(tenant, id);
        Assert.Equal(("Account", "🔑", "high", 2, "Sign-in and security"), (read!.Name, read.Emoji, read.DefaultPriority, read.SortOrder, read.Description));

        Assert.True(await categories.DeactivateAsync(tenant, id));
        Assert.DoesNotContain(await categories.ListAsync(tenant, includeInactive: false), c => c.Id == id);
        Assert.False(Assert.Single(await categories.ListAsync(tenant, includeInactive: true), c => c.Id == id).IsActive);

        var (other, _, _) = await ArrangeAsync();
        Assert.Null(await categories.GetAsync(other, id));
    }

    [Fact]
    public async Task An_identity_is_ensured_once_per_issuer_and_subject_and_carries_its_name()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        var identities = new SupportIdentityStore(db.Runtime);

        var id = await identities.EnsureAsync(tenant, issuer, "user-77", "Rae");
        Assert.Equal(id, await identities.EnsureAsync(tenant, issuer, "user-77"));
        Assert.Equal(id, await identities.FindAsync(issuer, "user-77"));
        Assert.Null(await identities.FindAsync(issuer, "user-78"));
        Assert.Equal("Rae", (await identities.GetNamesAsync([id]))[id].DisplayName);

        await identities.EnsureAsync(tenant, issuer, "user-77", "Rae R.");
        Assert.Equal("Rae R.", (await identities.GetNamesAsync([id]))[id].DisplayName);

        // An issuer the tenant isn't bound to is the uniform not-found.
        var wrong = await Assert.ThrowsAsync<SupportRefusalException>(() => identities.EnsureAsync(tenant, "https://elsewhere.test", "user-77"));
        Assert.Equal((404, SupportRefusalException.NotFoundCode, "tenant_mismatch"), (wrong.Status, wrong.Code, wrong.DatabaseCode));
    }

    [Fact]
    public async Task The_issuer_is_set_once_and_never_changed()
    {
        var (tenant, key, issuer) = await db.NewTenantAsync(withIssuer: false);
        var tenants = new SupportTenantStore(db.Runtime);

        Assert.Equal(SetIssuerResult.Set, await tenants.SetIssuerAsync(key, issuer));
        Assert.Equal(SetIssuerResult.AlreadySet, await tenants.SetIssuerAsync(key, issuer));
        Assert.Equal(SetIssuerResult.Conflict, await tenants.SetIssuerAsync(key, issuer + "/other"));
        Assert.Equal(SetIssuerResult.NotFound, await tenants.SetIssuerAsync("no-such-tenant-key", issuer));

        var found = await tenants.GetByIssuerAsync(issuer);
        Assert.Equal((tenant, key), (found!.Id, found.Key));
        Assert.Equal(Tenants.SupportTenantKind.Community, found.Kind);
    }
}
