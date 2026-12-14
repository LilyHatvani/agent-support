using AgentSupport.Core.Persistence;
using AgentSupport.Core.Requests;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>
/// Requests (0005_requests.sql) with the service's own rights: filing (numbers of their own, the kinds, the bug form,
/// a repeat), triage (status, fields, a note once), merges that keep every reporter and resolve a merged target, the
/// shipped mark, asking the reporter, every reverse and when it is refused, the append-only history, what a reporter
/// reads after a merge, erasure, and that nothing crosses tenants.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class SupportRequestTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    private SupportRequestStore Requests => new(db.Runtime);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Desk(Guid Tenant, string Issuer, Guid Staff);

    private async Task<Desk> DeskAsync()
    {
        var (tenant, _, issuer) = await db.NewTenantAsync();
        return new Desk(tenant, issuer, await db.IdentityAsync(tenant, issuer, displayName: "Staffer"));
    }

    private async Task<(FiledRequest Filed, Guid Reporter)> FileAsync(Desk desk, string kind = "bug", string title = "The save button does nothing",
        Guid? reporter = null, RequestBugFields? bug = null, string? clientRequestId = null, IReadOnlyList<SealedUpload>? files = null,
        Guid? filingId = null)
    {
        var who = reporter ?? await db.IdentityAsync(desk.Tenant, desk.Issuer, displayName: "Reporter");
        var filed = await Requests.FileAsync(desk.Tenant, new NewRequestFiling
        {
            ReporterIdentityId = who,
            FilingId = filingId ?? Guid.NewGuid(),
            Kind = kind,
            Title = title,
            Summary = "It happens every time.",
            Bug = bug ?? (kind == "bug" ? new RequestBugFields("Editor", "It saves", "Nothing happens", "1. Type 2. Press Save", "Firefox", "Always") : null),
            Source = "web",
            ClientRequestId = clientRequestId,
            Files = files ?? [],
        }, Ct);
        return (filed, who);
    }

    private static async Task<SupportRefusalException> RefusedAsync(Func<Task> call) => await Assert.ThrowsAsync<SupportRefusalException>(call);

    // ===== Filing =====

    [Fact]
    public async Task A_filing_makes_request_one_of_its_tenant_with_the_reporters_words_and_a_filed_event_and_a_repeat_is_the_same_filing()
    {
        var desk = await DeskAsync();
        var ticket = await db.TicketAsync(desk.Tenant, await db.IdentityAsync(desk.Tenant, desk.Issuer));
        var (first, reporter) = await FileAsync(desk, clientRequestId: "k1");
        var again = await Requests.FileAsync(desk.Tenant, new NewRequestFiling
        {
            ReporterIdentityId = reporter, FilingId = Guid.NewGuid(), Kind = "bug", Title = "Something else", Source = "web", ClientRequestId = "k1",
        }, Ct);
        var (second, _) = await FileAsync(desk, "feedback", "Love the new look");

        // Requests are numbered apart from tickets: the tenant's first request is 1 though a ticket exists.
        Assert.Equal(1L, ticket.Number);
        Assert.Equal((1L, true), (first.Number, first.Created));
        Assert.Equal((first.RequestId, first.FilingId, false), (again.RequestId, again.FilingId, again.Created));
        Assert.Equal(2L, second.Number);

        var request = await Requests.GetAsync(desk.Tenant, 1, Ct);
        Assert.Equal(("bug", "new", "normal", "Editor", "The save button does nothing", 1), (request!.Kind, request.Status, request.Priority, request.Area, request.Title, request.FilingCount));
        var filing = Assert.Single(await Requests.FilingsAsync(desk.Tenant, request.Id, Ct));
        Assert.Equal(("Nothing happens", "1. Type 2. Press Save", reporter), (filing.Bug.ActualResult, filing.Bug.Steps, filing.ReporterIdentityId));
        var filed = Assert.Single(await Requests.EventsAsync(desk.Tenant, request.Id, Ct));
        Assert.Equal(("filed", "new", first.FilingId), (filed.Kind, filed.ToStatus, filed.FilingId));
    }

    [Fact]
    public async Task A_filing_needs_an_active_kind_and_only_a_bug_kind_takes_the_bug_fields()
    {
        var desk = await DeskAsync();
        var unknown = await RefusedAsync(() => FileAsync(desk, "not_a_kind", bug: new RequestBugFields()));
        Assert.Equal((422, "request_kind_invalid"), (unknown.Status, unknown.Code));
        var bugOnFeedback = await RefusedAsync(() => FileAsync(desk, "feedback", bug: new RequestBugFields(Steps: "1. 2. 3.")));
        Assert.Equal((422, "request_fields_invalid"), (bugOnFeedback.Status, bugOnFeedback.Code));
        var blank = await RefusedAsync(() => FileAsync(desk, "feedback", title: "   "));
        Assert.Equal((422, "request_title_invalid"), (blank.Status, blank.Code));

        // A tenant turns a default off and adds its own kind: the list follows, and filings follow the list.
        await Requests.UpsertKindAsync(desk.Tenant, "feedback", null, null, null, false, null, Ct);
        await Requests.UpsertKindAsync(desk.Tenant, "question", "Question", "Ask the team", "plain", null, 5, Ct);
        var kinds = await Requests.KindsAsync(desk.Tenant, Ct);
        Assert.Equal(new[] { "question", "bug", "feature_request", "feedback" }, kinds.Select(k => k.Kind));
        Assert.False(kinds.Single(k => k.Kind == "feedback").IsActive);
        Assert.Equal((422, "request_kind_invalid"), await RefusedAsync(() => FileAsync(desk, "feedback")) is var off ? (off.Status, off.Code) : default);
        Assert.True((await FileAsync(desk, "question", "How do I export?")).Filed.Created);

        // Another tenant still has all three defaults, untouched.
        var other = await DeskAsync();
        Assert.All(await Requests.KindsAsync(other.Tenant, Ct), k => Assert.True(k.IsActive));
    }

    [Fact]
    public async Task A_filings_files_are_sealed_from_the_reporters_own_ticketless_uploads_which_are_used_up()
    {
        var desk = await DeskAsync();
        var reporter = await db.IdentityAsync(desk.Tenant, desk.Issuer);
        var stranger = await db.IdentityAsync(desk.Tenant, desk.Issuer);
        var mine = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'log.txt', 'text/plain', 10)",
            ("t", desk.Tenant), ("u", reporter)))!["upload_id"]!;
        var theirs = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'x.txt', 'text/plain', 10)",
            ("t", desk.Tenant), ("u", stranger)))!["upload_id"]!;
        var filingId = Guid.NewGuid();
        SealedUpload Sealed(Guid upload) => new(upload, $"t/{desk.Tenant:D}/f/{filingId:D}/{Guid.NewGuid():N}", 10, new string('a', 64));

        // Someone else's upload is "not found", and nothing is filed.
        var refused = await RefusedAsync(() => FileAsync(desk, reporter: reporter, filingId: filingId, files: [Sealed(theirs)]));
        Assert.Equal((404, "upload_not_found"), (refused.Status, refused.DatabaseCode));
        Assert.Empty(await Requests.ReporterListAsync(desk.Tenant, reporter, 10, Ct));

        var (filed, _) = await FileAsync(desk, reporter: reporter, filingId: filingId, files: [Sealed(mine)]);
        var file = Assert.Single(await Requests.FilesAsync(desk.Tenant, [filed.FilingId], Ct));
        Assert.Equal(("log.txt", "text/plain", reporter), (file.FileName, file.ContentType, file.UploaderIdentityId));
        Assert.Equal(0L, await db.ScalarAsync<long>("SELECT count(*) FROM support.support_upload_records WHERE id = @id", ("id", mine)));
        // A key of another filing's shape is refused by the table itself.
        var wrongKey = await RefusedAsync(async () =>
        {
            var upload = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'y.txt', 'text/plain', 10)",
                ("t", desk.Tenant), ("u", reporter)))!["upload_id"]!;
            await FileAsync(desk, reporter: reporter, files: [new SealedUpload(upload, $"t/{desk.Tenant:D}/k/{Guid.NewGuid():D}/abcdefghijklmnopqrst", 10, new string('a', 64))]);
        });
        Assert.Equal((422, "attachments_invalid"), (wrongKey.Status, wrongKey.Code));
    }

    // ===== Triage =====

    [Fact]
    public async Task Staff_move_a_status_and_a_same_status_note_reaches_reporters_once_and_duplicate_is_only_a_merge()
    {
        var desk = await DeskAsync();
        var (filed, _) = await FileAsync(desk);
        var moved = await Requests.SetStatusAsync(desk.Tenant, filed.Number, desk.Staff, "accepted", "We can see it too.", "Repro on staging", null, null, Ct);
        Assert.Equal(("new", "accepted", true), (moved.FromStatus, moved.ToStatus, moved.Changed));

        var noted = await Requests.SetStatusAsync(desk.Tenant, filed.Number, desk.Staff, "accepted", "Looking at it this week.", null, null, null, Ct);
        var repeat = await Requests.SetStatusAsync(desk.Tenant, filed.Number, desk.Staff, "accepted", "Looking at it this week.", null, null, null, Ct);
        Assert.True(noted.Changed);
        Assert.False(repeat.Changed);

        var dup = await RefusedAsync(() => Requests.SetStatusAsync(desk.Tenant, filed.Number, desk.Staff, "duplicate", null, null, null, null, Ct));
        Assert.Equal((422, "request_status_invalid"), (dup.Status, dup.Code));
        var events = await Requests.EventsAsync(desk.Tenant, filed.RequestId, Ct);
        Assert.Equal(new[] { "filed", "status", "status" }, events.Select(e => e.Kind));
        Assert.Equal("Repro on staging", events[1].StaffNote);
    }

    [Fact]
    public async Task The_triage_fields_change_surgically_with_one_event_and_a_revert_puts_them_back_unless_they_moved_since()
    {
        var desk = await DeskAsync();
        var (filed, _) = await FileAsync(desk);
        Assert.True(await Requests.UpdateAsync(desk.Tenant, filed.Number, desk.Staff, null, "high", "", desk.Staff, false, "Triaged", null, Ct));
        var request = await Requests.GetAsync(desk.Tenant, filed.Number, Ct);
        Assert.Equal(("high", (string?)null, desk.Staff, "The save button does nothing"), (request!.Priority, request.Area, request.AssigneeIdentityId, request.Title));
        Assert.False(await Requests.UpdateAsync(desk.Tenant, filed.Number, desk.Staff, null, "high", null, null, false, null, null, Ct));

        var change = (await Requests.EventsAsync(desk.Tenant, filed.RequestId, Ct)).Single(e => e.Kind == "fields");
        Assert.True(change.IsRevertible);
        await Requests.RevertAsync(desk.Tenant, filed.Number, change.Id, desk.Staff, null, Ct);
        request = await Requests.GetAsync(desk.Tenant, filed.Number, Ct);
        Assert.Equal(("normal", "Editor", (Guid?)null), (request!.Priority, request.Area, request.AssigneeIdentityId));
        Assert.Equal((409, "already_reverted"), await RefusedAsync(() => Requests.RevertAsync(desk.Tenant, filed.Number, change.Id, desk.Staff, null, Ct))
            is var again ? (again.Status, again.Code) : default);

        // A change whose field moved since can't be reverted: the revert would undo someone else's change.
        await Requests.UpdateAsync(desk.Tenant, filed.Number, desk.Staff, null, "urgent", null, null, false, null, null, Ct);
        await Requests.UpdateAsync(desk.Tenant, filed.Number, desk.Staff, null, "low", null, null, false, null, null, Ct);
        var urgent = (await Requests.EventsAsync(desk.Tenant, filed.RequestId, Ct)).Where(e => e.Kind == "fields").Reverse().Skip(1).First();
        var stale = await RefusedAsync(() => Requests.RevertAsync(desk.Tenant, filed.Number, urgent.Id, desk.Staff, null, Ct));
        Assert.Equal((409, "request_changed_since"), (stale.Status, stale.Code));
    }

    [Fact]
    public async Task A_status_change_reverts_back_and_the_revert_itself_reverts_but_a_stale_one_is_refused()
    {
        var desk = await DeskAsync();
        var (filed, _) = await FileAsync(desk);
        var planned = await Requests.SetStatusAsync(desk.Tenant, filed.Number, desk.Staff, "planned", null, null, null, null, Ct);
        await Requests.RevertAsync(desk.Tenant, filed.Number, planned.EventId!.Value, desk.Staff, null, Ct);
        Assert.Equal("new", (await Requests.GetAsync(desk.Tenant, filed.Number, Ct))!.Status);

        var revert = (await Requests.EventsAsync(desk.Tenant, filed.RequestId, Ct)).Last();
        Assert.Equal((planned.EventId, "planned", "new"), (revert.RevertsEventId, revert.FromStatus, revert.ToStatus));
        await Requests.RevertAsync(desk.Tenant, filed.Number, revert.Id, desk.Staff, null, Ct);
        Assert.Equal("planned", (await Requests.GetAsync(desk.Tenant, filed.Number, Ct))!.Status);

        var declined = await Requests.SetStatusAsync(desk.Tenant, filed.Number, desk.Staff, "declined", null, null, "Out of scope.", null, Ct);
        await Requests.SetStatusAsync(desk.Tenant, filed.Number, desk.Staff, "accepted", null, null, null, null, Ct);
        var stale = await RefusedAsync(() => Requests.RevertAsync(desk.Tenant, filed.Number, declined.EventId!.Value, desk.Staff, null, Ct));
        Assert.Equal((409, "request_changed_since"), (stale.Status, stale.Code));
        var filedEvent = (await Requests.EventsAsync(desk.Tenant, filed.RequestId, Ct)).First();
        Assert.Equal((422, "not_revertible"), await RefusedAsync(() => Requests.RevertAsync(desk.Tenant, filed.Number, filedEvent.Id, desk.Staff, null, Ct))
            is var r ? (r.Status, r.Code) : default);
    }

    // ===== Merges =====

    [Fact]
    public async Task A_merge_moves_every_filing_to_the_request_that_stays_so_both_reporters_follow_it()
    {
        var desk = await DeskAsync();
        var (keep, alice) = await FileAsync(desk, title: "Save does nothing");
        var (dup, bob) = await FileAsync(desk, title: "Can't save my draft");

        var merge = await Requests.MergeAsync(desk.Tenant, dup.Number, keep.Number, desk.Staff, "Same problem as another report.", "dup of #1", null, Ct);
        Assert.Equal((dup.Number, keep.Number, 1), (merge.Number, merge.IntoNumber, merge.MovedFilings));

        var kept = await Requests.GetAsync(desk.Tenant, keep.Number, Ct);
        var gone = await Requests.GetAsync(desk.Tenant, dup.Number, Ct);
        Assert.Equal((2, 2), (kept!.FilingCount, kept.ReporterCount));
        Assert.Equal(("duplicate", keep.Number, 0), (gone!.Status, gone.DuplicateOfNumber, gone.FilingCount));
        var filings = await Requests.FilingsAsync(desk.Tenant, keep.RequestId, Ct);
        Assert.Equal(new[] { alice, bob }, filings.Select(f => f.ReporterIdentityId));
        Assert.Equal(dup.Number, filings.Single(f => f.ReporterIdentityId == bob).OriginNumber);

        // Both reporters list it as theirs, each under the title they filed; a link to the old number reaches Bob's.
        Assert.Equal(("Save does nothing", keep.Number), (await Requests.ReporterListAsync(desk.Tenant, alice, 10, Ct)) is [var a] ? (a.MyTitle, a.Number) : default);
        Assert.Equal(("Can't save my draft", keep.Number), (await Requests.ReporterListAsync(desk.Tenant, bob, 10, Ct)) is [var b] ? (b.MyTitle, b.Number) : default);
        Assert.Equal(keep.Number, await Requests.ReporterResolveAsync(desk.Tenant, bob, dup.Number, Ct));
        Assert.Null(await Requests.ReporterResolveAsync(desk.Tenant, alice, dup.Number, Ct));

        // A merged request takes no further change.
        var changed = await RefusedAsync(() => Requests.SetStatusAsync(desk.Tenant, dup.Number, desk.Staff, "accepted", null, null, null, null, Ct));
        Assert.Equal((409, "request_merged"), (changed.Status, changed.Code));
        Assert.Equal((422, "merge_into_self"), await RefusedAsync(() => Requests.MergeAsync(desk.Tenant, keep.Number, keep.Number, desk.Staff, null, null, null, Ct))
            is var self ? (self.Status, self.Code) : default);
    }

    [Fact]
    public async Task Merging_into_a_request_that_was_itself_merged_resolves_to_the_one_it_became_and_never_loses_a_reporter()
    {
        var desk = await DeskAsync();
        var (a, ra) = await FileAsync(desk, title: "A");
        var (b, rb) = await FileAsync(desk, title: "B");
        var (c, rc) = await FileAsync(desk, title: "C");
        await Requests.MergeAsync(desk.Tenant, a.Number, b.Number, desk.Staff, null, null, null, Ct);
        await Requests.MergeAsync(desk.Tenant, b.Number, c.Number, desk.Staff, null, null, null, Ct);

        // A re-pointed at C (one hop), and every reporter is on C.
        Assert.Equal(c.Number, (await Requests.GetAsync(desk.Tenant, a.Number, Ct))!.DuplicateOfNumber);
        Assert.Equal(new[] { ra, rb, rc }.Order(), (await Requests.FilingsAsync(desk.Tenant, c.RequestId, Ct)).Select(f => f.ReporterIdentityId).Order());

        // D merged "into A" lands on C.
        var (d, _) = await FileAsync(desk, title: "D");
        var merged = await Requests.MergeAsync(desk.Tenant, d.Number, a.Number, desk.Staff, null, null, null, Ct);
        Assert.Equal(c.Number, merged.IntoNumber);
        Assert.Equal(4, (await Requests.GetAsync(desk.Tenant, c.Number, Ct))!.FilingCount);
    }

    [Fact]
    public async Task A_merge_reverts_from_either_side_putting_back_its_filings_and_the_requests_it_re_pointed()
    {
        var desk = await DeskAsync();
        var (a, ra) = await FileAsync(desk, title: "A");
        var (b, rb) = await FileAsync(desk, title: "B");
        var (c, _) = await FileAsync(desk, title: "C");
        await Requests.SetStatusAsync(desk.Tenant, b.Number, desk.Staff, "accepted", null, null, null, null, Ct);
        await Requests.MergeAsync(desk.Tenant, a.Number, b.Number, desk.Staff, null, null, null, Ct);
        await Requests.MergeAsync(desk.Tenant, b.Number, c.Number, desk.Staff, null, null, null, Ct);

        // Undo B→C from C's side: B is accepted again, with its own filing and A's, and A points at B again.
        var mergedIn = (await Requests.EventsAsync(desk.Tenant, c.RequestId, Ct)).Single(e => e.Kind == "merged_in");
        var restored = await Requests.RevertAsync(desk.Tenant, c.Number, mergedIn.Id, desk.Staff, null, Ct);
        Assert.Equal(b.Number, restored);
        var bAfter = await Requests.GetAsync(desk.Tenant, b.Number, Ct);
        Assert.Equal(("accepted", 2), (bAfter!.Status, bAfter.FilingCount));
        Assert.Equal(new[] { ra, rb }.Order(), (await Requests.FilingsAsync(desk.Tenant, b.RequestId, Ct)).Select(f => f.ReporterIdentityId).Order());
        Assert.Equal(b.Number, (await Requests.GetAsync(desk.Tenant, a.Number, Ct))!.DuplicateOfNumber);
        Assert.Equal(1, (await Requests.GetAsync(desk.Tenant, c.Number, Ct))!.FilingCount);

        // A→B can't be undone while B is itself merged away again; once B stands alone, it can.
        await Requests.MergeAsync(desk.Tenant, b.Number, c.Number, desk.Staff, null, null, null, Ct);
        var aIntoB = (await Requests.EventsAsync(desk.Tenant, a.RequestId, Ct)).Single(e => e.Kind == "merged_into");
        var stale = await RefusedAsync(() => Requests.RevertAsync(desk.Tenant, a.Number, aIntoB.Id, desk.Staff, null, Ct));
        Assert.Equal((409, "request_changed_since"), (stale.Status, stale.Code));
    }

    // ===== Shipped =====

    [Fact]
    public async Task Marking_shipped_records_the_reference_and_done_and_its_revert_puts_both_back()
    {
        var desk = await DeskAsync();
        var (filed, _) = await FileAsync(desk);
        await Requests.SetStatusAsync(desk.Tenant, filed.Number, desk.Staff, "in_progress", null, null, null, null, Ct);
        var bad = await RefusedAsync(() => Requests.MarkShippedAsync(desk.Tenant, filed.Number, desk.Staff, "v1.2\n", null, null, null, Ct));
        Assert.Equal((422, "shipped_ref_invalid"), (bad.Status, bad.Code));

        var shipped = await Requests.MarkShippedAsync(desk.Tenant, filed.Number, desk.Staff, "v1.2.0", "Fixed in today's release.", null, null, Ct);
        var request = await Requests.GetAsync(desk.Tenant, filed.Number, Ct);
        Assert.Equal(("done", "v1.2.0"), (request!.Status, request.ShippedRef));

        await Requests.RevertAsync(desk.Tenant, filed.Number, shipped, desk.Staff, null, Ct);
        request = await Requests.GetAsync(desk.Tenant, filed.Number, Ct);
        Assert.Equal(("in_progress", (string?)null), (request!.Status, request.ShippedRef));
        // The un-shipping isn't itself a status to flip back: it is marked shipped again.
        var unship = (await Requests.EventsAsync(desk.Tenant, filed.RequestId, Ct)).Last();
        Assert.False(unship.IsRevertible);
        Assert.Equal((422, "not_revertible"), await RefusedAsync(() => Requests.RevertAsync(desk.Tenant, filed.Number, unship.Id, desk.Staff, null, Ct))
            is var r ? (r.Status, r.Code) : default);
    }

    // ===== Ask the reporter =====

    [Fact]
    public async Task Asking_the_reporter_opens_one_ticket_waiting_on_them_with_the_question_links_it_and_needs_info()
    {
        var desk = await DeskAsync();
        var (filed, reporter) = await FileAsync(desk);
        var asked = await Requests.AskReporterAsync(desk.Tenant, filed.Number, desk.Staff, "Which browser version?", "ask-1", null, null, null, Ct);
        var repeat = await Requests.AskReporterAsync(desk.Tenant, filed.Number, desk.Staff, "Which browser version?", "ask-1", null, null, null, Ct);
        Assert.True(asked.Created);
        Assert.Equal((asked.TicketNumber, false, reporter), (repeat.TicketNumber, repeat.Created, repeat.ReporterIdentityId));

        Assert.Equal("waiting", await db.StatusAsync(desk.Tenant, asked.TicketNumber));
        var ticket = await db.RuntimeRowAsync(
            "SELECT requester_identity_id, created_via, subject FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", desk.Tenant), ("n", asked.TicketNumber));
        Assert.Equal((reporter, "staff", "About your request: The save button does nothing"),
            ((Guid)ticket!["requester_identity_id"]!, (string)ticket["created_via"]!, (string)ticket["subject"]!));
        Assert.Equal("needs_info", (await Requests.GetAsync(desk.Tenant, filed.Number, Ct))!.Status);
        var link = Assert.Single(await Requests.LinksAsync(desk.Tenant, filed.RequestId, Ct));
        Assert.Equal((asked.TicketNumber, "waiting", false), (link.TicketNumber, link.TicketStatus, link.Answered));

        // The reporter answers in the ticket: it is no longer waiting on them, and the request shows it answered.
        await db.MessageAsync(desk.Tenant, asked.TicketNumber, reporter, "requester", content: "Firefox 140.");
        link = Assert.Single(await Requests.LinksAsync(desk.Tenant, filed.RequestId, Ct));
        Assert.Equal(("open", true), (link.TicketStatus, link.Answered));
    }

    // ===== What a reporter reads =====

    [Fact]
    public async Task After_a_merge_each_reporter_reads_only_their_own_words_files_and_merge_and_only_the_asked_one_is_asked()
    {
        var desk = await DeskAsync();
        var (keep, alice) = await FileAsync(desk, title: "Alice's words");
        var (dup, bob) = await FileAsync(desk, title: "Bob's words");
        await Requests.SetStatusAsync(desk.Tenant, keep.Number, desk.Staff, "accepted", "We see it.", "secret staff note", null, null, Ct);
        await Requests.MergeAsync(desk.Tenant, dup.Number, keep.Number, desk.Staff, "Merged with an earlier report.", "staff-only merge note", null, Ct);
        await Requests.AskReporterAsync(desk.Tenant, keep.Number, desk.Staff, "Alice, which device?", "ask-alice", null, null, null, Ct);

        async Task<ReporterRequestView> ViewAsync(Guid who)
        {
            var request = (await Requests.GetAsync(desk.Tenant, keep.Number, Ct))!;
            var filings = await Requests.FilingsAsync(desk.Tenant, request.Id, Ct);
            var ids = filings.Where(f => f.ReporterIdentityId == who).Select(f => f.Id).ToArray();
            return RequestAudience.ForReporter(who, request, filings, await Requests.FilesAsync(desk.Tenant, ids, Ct),
                await Requests.ReporterEventsAsync(desk.Tenant, request.Id, ids, Ct), await Requests.LinksAsync(desk.Tenant, request.Id, Ct))!;
        }

        var forAlice = await ViewAsync(alice);
        var forBob = await ViewAsync(bob);
        Assert.Equal(new[] { "Alice's words" }, forAlice.MyFilings.Select(f => f.Title));
        Assert.Equal(new[] { "Bob's words" }, forBob.MyFilings.Select(f => f.Title));
        Assert.Equal("We need more from you", forAlice.StatusLabel);
        Assert.NotNull(forAlice.AskTicketNumber);
        Assert.Equal(("Being looked at", (long?)null), (forBob.StatusLabel, forBob.AskTicketNumber));

        // Alice's timeline: her filing and the status changes, not Bob's filing or his merge. Bob's: his filing (made on the
        // other request), the merge that brought it here (its reporter-facing note) and what happened since, never the note
        // staff wrote to Alice before he arrived.
        Assert.Equal(new[] { "filed", "status", "status" }, forAlice.Timeline.Select(t => t.Kind));
        Assert.Equal(new[] { "filed", "merged", "status" }, forBob.Timeline.Select(t => t.Kind));
        Assert.DoesNotContain(forBob.Timeline, t => t.Note == "We see it.");
        Assert.Equal("Merged with an earlier report.", forBob.Timeline.Single(t => t.Kind == "merged").Note);
        Assert.Null(RequestAudience.ForReporter(await db.IdentityAsync(desk.Tenant, desk.Issuer), (await Requests.GetAsync(desk.Tenant, keep.Number, Ct))!,
            await Requests.FilingsAsync(desk.Tenant, keep.RequestId, Ct), [], [], []));

        // The reporters' view has no column that could carry a staff note or an actor.
        var columns = (await db.RuntimeRowsAsync(
                "SELECT column_name FROM information_schema.columns WHERE table_schema = 'support' AND table_name = 'vw_support_request_reporter_events'"))
            .Select(r => (string)r["column_name"]!).ToArray();
        Assert.DoesNotContain("staff_note", columns);
        Assert.DoesNotContain(columns, c => c.StartsWith("actor", StringComparison.Ordinal));
        Assert.DoesNotContain("detail", columns);
        var texts = (await Requests.ReporterEventsAsync(desk.Tenant, keep.RequestId, [], Ct)).Select(e => e.Note).ToArray();
        Assert.DoesNotContain("secret staff note", texts);
        Assert.DoesNotContain("staff-only merge note", texts);
    }

    // ===== Tenants, history, erasure =====

    [Fact]
    public async Task Another_tenants_request_is_not_found_for_every_write_and_a_merge_cannot_reach_across()
    {
        var mine = await DeskAsync();
        var theirs = await DeskAsync();
        var (their, _) = await FileAsync(theirs);
        var (own, _) = await FileAsync(mine);
        Assert.Equal(own.Number, their.Number);

        // My staff in my tenant, naming numbers that exist only over there, or my number over there.
        var status = await RefusedAsync(() => Requests.SetStatusAsync(mine.Tenant, 99, mine.Staff, "accepted", null, null, null, null, Ct));
        Assert.Equal(404, status.Status);
        var actorElsewhere = await RefusedAsync(() => Requests.SetStatusAsync(theirs.Tenant, their.Number, mine.Staff, "accepted", null, null, null, null, Ct));
        Assert.Equal((404, "not_found"), (actorElsewhere.Status, actorElsewhere.Code));
        var merge = await RefusedAsync(() => Requests.MergeAsync(mine.Tenant, own.Number, 99, mine.Staff, null, null, null, Ct));
        Assert.Equal(404, merge.Status);
        Assert.Null(await Requests.GetAsync(mine.Tenant, 99, Ct));
        Assert.Equal("new", (await Requests.GetAsync(theirs.Tenant, their.Number, Ct))!.Status);
        // Ids of theirs named in my tenant: an event to revert, a filing to ask, an upload to file with.
        var theirEvent = (await Requests.EventsAsync(theirs.Tenant, their.RequestId, Ct)).First().Id;
        Assert.Equal((404, "event_not_found"), await RefusedAsync(() => Requests.RevertAsync(mine.Tenant, own.Number, theirEvent, mine.Staff, null, Ct))
            is var ev ? (ev.Status, ev.DatabaseCode) : default);
        Assert.Equal((404, "filing_not_found"), await RefusedAsync(() =>
            Requests.AskReporterAsync(mine.Tenant, own.Number, mine.Staff, "?", "x-ask", their.FilingId, null, null, Ct)) is var fi ? (fi.Status, fi.DatabaseCode) : default);
        var theirReporter = await db.IdentityAsync(theirs.Tenant, theirs.Issuer);
        var theirUpload = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'x.txt', 'text/plain', 10)",
            ("t", theirs.Tenant), ("u", theirReporter)))!["upload_id"]!;
        var filingId = Guid.NewGuid();
        Assert.Equal((404, "upload_not_found"), await RefusedAsync(() => FileAsync(mine, filingId: filingId,
            files: [new SealedUpload(theirUpload, $"t/{mine.Tenant:D}/f/{filingId:D}/abcdefghijklmnopqrstuv", 10, new string('a', 64))]))
            is var up ? (up.Status, up.DatabaseCode) : default);
        // A reporter of mine reaches nothing of theirs through the reporter reads either.
        Assert.Empty(await Requests.ReporterEventsAsync(mine.Tenant, their.RequestId, [their.FilingId], Ct));
        Assert.Empty(await Requests.FilingsAsync(mine.Tenant, their.RequestId, Ct));
    }

    [Fact]
    public async Task The_history_is_append_only()
    {
        var desk = await DeskAsync();
        var (filed, _) = await FileAsync(desk);
        var update = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(
            "UPDATE support.support_request_events SET kind = 'status' WHERE request_id = @r", ("r", filed.RequestId)));
        Assert.Equal("SU500", update.SqlState);
        var delete = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(
            "DELETE FROM support.support_request_events WHERE request_id = @r", ("r", filed.RequestId)));
        Assert.Equal("SU500", delete.SqlState);
        var words = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(
            "UPDATE support.support_request_filings SET title = 'changed' WHERE request_id = @r", ("r", filed.RequestId)));
        Assert.Equal("SU500", words.SqlState);
    }

    [Fact]
    public async Task Erasing_a_reporter_takes_their_words_files_and_notes_and_keeps_everyone_elses()
    {
        var desk = await DeskAsync();
        var subject = $"gone-{SupportDatabaseFixture.Unique()}";
        var gone = await db.IdentityAsync(desk.Tenant, desk.Issuer, subject, "Gone");
        var upload = (Guid)(await db.RuntimeRowAsync("SELECT * FROM support.fn_support_mint_upload(@t, @u, 'requester', 'log.txt', 'text/plain', 10)",
            ("t", desk.Tenant), ("u", gone)))!["upload_id"]!;
        var filingId = Guid.NewGuid();
        var key = $"t/{desk.Tenant:D}/f/{filingId:D}/{Guid.NewGuid():N}";
        var (theirs, _) = await FileAsync(desk, title: "My private words", reporter: gone, filingId: filingId, files: [new SealedUpload(upload, key, 10, new string('b', 64))]);
        var (other, stays) = await FileAsync(desk, title: "Someone else's words");
        await Requests.MergeAsync(desk.Tenant, other.Number, theirs.Number, desk.Staff, null, null, null, Ct);

        var job = await db.RuntimeScalarAsync<Guid>("SELECT job_id FROM support.fn_support_request_erasure(@t, @s)", ("t", desk.Tenant), ("s", subject));
        var run = await new SupportJobStore(db.Runtime).RunErasureAsync(desk.Tenant, job, Ct);

        Assert.Contains(key, run.PendingObjectKeys);
        Assert.Empty(await Requests.FilesAsync(desk.Tenant, [filingId], Ct));
        var filings = await Requests.FilingsAsync(desk.Tenant, theirs.RequestId, Ct);
        var redacted = filings.Single(f => f.Id == filingId);
        Assert.Equal(("[Removed]", (string?)null, (string?)null, true), (redacted.Title, redacted.Summary, redacted.Bug.Steps, redacted.RedactedAt is not null));
        Assert.Equal("Someone else's words", filings.Single(f => f.ReporterIdentityId == stays).Title);
        // The request no longer carries their words as its title.
        Assert.Equal($"Request #{theirs.Number}", (await Requests.GetAsync(desk.Tenant, theirs.Number, Ct))!.Title);
    }

    [Fact]
    public async Task Erasure_also_takes_the_area_their_filing_gave_and_a_staff_changes_record_of_their_words_which_no_undo_puts_back()
    {
        var desk = await DeskAsync();
        var subject = $"gone-{SupportDatabaseFixture.Unique()}";
        var gone = await db.IdentityAsync(desk.Tenant, desk.Issuer, subject, "Gone");
        var (renamed, _) = await FileAsync(desk, title: "Alice secret title", reporter: gone,
            bug: new RequestBugFields(AffectedArea: "Alice private area words"));
        var (kept, _) = await FileAsync(desk, title: "Untouched words", reporter: gone, bug: new RequestBugFields(AffectedArea: "Home address 12 Elm St"));
        await Requests.UpdateAsync(desk.Tenant, renamed.Number, desk.Staff, "Crash on save", null, "Editor", null, false, null, null, Ct);

        var job = await db.RuntimeScalarAsync<Guid>("SELECT job_id FROM support.fn_support_request_erasure(@t, @s)", ("t", desk.Tenant), ("s", subject));
        await new SupportJobStore(db.Runtime).RunErasureAsync(desk.Tenant, job, Ct);

        // The area a filing gave the request goes with the filing's words.
        var keptAfter = await Requests.GetAsync(desk.Tenant, kept.Number, Ct);
        Assert.Equal(($"Request #{kept.Number}", (string?)null), (keptAfter!.Title, keptAfter.Area));
        // Staff's own words stay; the record of the change no longer carries theirs, and its Undo is refused.
        var renamedAfter = await Requests.GetAsync(desk.Tenant, renamed.Number, Ct);
        Assert.Equal(("Crash on save", "Editor"), (renamedAfter!.Title, renamedAfter.Area));
        var change = (await Requests.EventsAsync(desk.Tenant, renamed.RequestId, Ct)).Single(e => e.Kind == "fields");
        Assert.DoesNotContain("Alice secret title", change.DetailJson);
        Assert.DoesNotContain("Alice private area words", change.DetailJson);
        Assert.False(change.IsRevertible);
        var undo = await RefusedAsync(() => Requests.RevertAsync(desk.Tenant, renamed.Number, change.Id, desk.Staff, null, Ct));
        Assert.Equal((422, "not_revertible"), (undo.Status, undo.Code));
        Assert.Equal("Crash on save", (await Requests.GetAsync(desk.Tenant, renamed.Number, Ct))!.Title);
        // Nothing but that redaction may change an event's detail.
        var tamper = await SupportDatabaseFixture.RefusedAsync(() => db.ExecuteAsync(
            "UPDATE support.support_request_events SET detail = jsonb_set(detail, '{before,title}', '\"other words\"') WHERE id = @id", ("id", change.Id)));
        Assert.Equal("SU500", tamper.SqlState);
    }

    private async Task<ReporterRequestView> ViewAsync(Desk desk, long number, Guid who)
    {
        var request = (await Requests.GetAsync(desk.Tenant, number, Ct))!;
        var filings = await Requests.FilingsAsync(desk.Tenant, request.Id, Ct);
        var ids = filings.Where(f => f.ReporterIdentityId == who).Select(f => f.Id).ToArray();
        return RequestAudience.ForReporter(who, request, filings, await Requests.FilesAsync(desk.Tenant, ids, Ct),
            await Requests.ReporterEventsAsync(desk.Tenant, request.Id, ids, Ct), await Requests.LinksAsync(desk.Tenant, request.Id, Ct))!;
    }

    [Fact]
    public async Task A_question_prompts_only_while_it_waits_and_a_later_one_to_another_reporter_prompts_only_them()
    {
        var desk = await DeskAsync();
        var (keep, alice) = await FileAsync(desk, title: "Alice's");
        var (dup, bob) = await FileAsync(desk, title: "Bob's");
        await Requests.MergeAsync(desk.Tenant, dup.Number, keep.Number, desk.Staff, null, null, null, Ct);

        var toAlice = await Requests.AskReporterAsync(desk.Tenant, keep.Number, desk.Staff, "Alice?", "ask-a", null, null, null, Ct);
        Assert.Equal(("We need more from you", (long?)toAlice.TicketNumber), (await ViewAsync(desk, keep.Number, alice)) is var v1 ? (v1.StatusLabel, v1.AskTicketNumber) : default);
        await db.MessageAsync(desk.Tenant, toAlice.TicketNumber, alice, "requester", content: "Here you go.");
        // Answered: nothing waits on her.
        Assert.Equal(("Being looked at", (long?)null), (await ViewAsync(desk, keep.Number, alice)) is var v2 ? (v2.StatusLabel, v2.AskTicketNumber) : default);

        var bobsFiling = (await Requests.FilingsAsync(desk.Tenant, keep.RequestId, Ct)).Single(f => f.ReporterIdentityId == bob).Id;
        var toBob = await Requests.AskReporterAsync(desk.Tenant, keep.Number, desk.Staff, "Bob?", "ask-b", bobsFiling, null, null, Ct);
        Assert.Equal(bob, toBob.ReporterIdentityId);
        Assert.Equal(("Being looked at", (long?)null), (await ViewAsync(desk, keep.Number, alice)) is var v3 ? (v3.StatusLabel, v3.AskTicketNumber) : default);
        Assert.Equal(("We need more from you", (long?)toBob.TicketNumber), (await ViewAsync(desk, keep.Number, bob)) is var v4 ? (v4.StatusLabel, v4.AskTicketNumber) : default);
        Assert.Equal(new[] { "Being looked at" }, (await Requests.ReporterListAsync(desk.Tenant, alice, 10, Ct)).Select(r => r.StatusLabel));
        Assert.Equal(new[] { "We need more from you" }, (await Requests.ReporterListAsync(desk.Tenant, bob, 10, Ct)).Select(r => r.StatusLabel));
    }

    [Fact]
    public async Task An_outcome_written_before_a_reporter_was_merged_in_is_not_theirs_to_read_until_the_status_moves()
    {
        var desk = await DeskAsync();
        var (keep, alice) = await FileAsync(desk, title: "Alice's");
        var (dup, bob) = await FileAsync(desk, title: "Bob's");
        await Requests.SetStatusAsync(desk.Tenant, keep.Number, desk.Staff, "declined", null, null, "Not for now: Alice's case is special.", null, Ct);
        await Requests.MergeAsync(desk.Tenant, dup.Number, keep.Number, desk.Staff, null, null, null, Ct);

        Assert.Equal("Not for now: Alice's case is special.", (await ViewAsync(desk, keep.Number, alice)).ResolutionNote);
        Assert.Null((await ViewAsync(desk, keep.Number, bob)).ResolutionNote);
        // Rewritten for everyone on the same status: Bob reads it.
        await Requests.SetStatusAsync(desk.Tenant, keep.Number, desk.Staff, "declined", null, null, "Not for now, for any of you.", null, Ct);
        Assert.Equal("Not for now, for any of you.", (await ViewAsync(desk, keep.Number, bob)).ResolutionNote);
        await Requests.SetStatusAsync(desk.Tenant, keep.Number, desk.Staff, "planned", null, null, "Planned for spring.", null, Ct);
        Assert.Equal("Planned for spring.", (await ViewAsync(desk, keep.Number, bob)).ResolutionNote);
    }
}
