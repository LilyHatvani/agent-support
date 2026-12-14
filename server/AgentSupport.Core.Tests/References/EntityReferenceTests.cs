using AgentSupport.Core.References;
using Xunit;

namespace AgentSupport.Core.Tests.References;

/// <summary>Typed entity references: the seven kinds, their id shapes, and everything else refused.</summary>
public sealed class EntityReferenceTests
{
    [Theory]
    [InlineData("character:0f8fad5b-d9cb-469f-a165-70867728950e", EntityReferenceKind.Character, "0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("mode:0F8FAD5B-D9CB-469F-A165-70867728950E", EntityReferenceKind.Mode, "0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("lorebook:7c9e6679-7425-40de-944b-e07fc1f90ae7", EntityReferenceKind.Lorebook, "7c9e6679-7425-40de-944b-e07fc1f90ae7")]
    [InlineData("conversation:7c9e6679-7425-40de-944b-e07fc1f90ae7", EntityReferenceKind.Conversation, "7c9e6679-7425-40de-944b-e07fc1f90ae7")]
    [InlineData("package:7c9e6679-7425-40de-944b-e07fc1f90ae7", EntityReferenceKind.Package, "7c9e6679-7425-40de-944b-e07fc1f90ae7")]
    [InlineData("filed_report:147", EntityReferenceKind.FiledReport, "147")]
    [InlineData("billing_record:SUB-ABCDE-12345", EntityReferenceKind.BillingRecord, "SUB-ABCDE-12345")]
    [InlineData("billing_record:CMT-0A1B2-C3D4E", EntityReferenceKind.BillingRecord, "CMT-0A1B2-C3D4E")]
    [InlineData("billing_record:SEC-FFFFF-00000", EntityReferenceKind.BillingRecord, "SEC-FFFFF-00000")]
    [InlineData("billing_record:ORD-12345-ABCDE", EntityReferenceKind.BillingRecord, "ORD-12345-ABCDE")]
    [InlineData("billing_record:PUR-12345-ABCDE", EntityReferenceKind.BillingRecord, "PUR-12345-ABCDE")]
    public void Each_phase_one_kind_parses_to_its_canonical_form(string raw, EntityReferenceKind kind, string id)
    {
        Assert.True(EntityReference.TryParse(raw, out var reference));
        Assert.Equal(new EntityReference(kind, id), reference);
        Assert.Equal($"{raw[..raw.IndexOf(':')]}:{id}", reference!.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("character")]
    [InlineData("character:")]
    [InlineData(":0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("Character:0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("user:42")]
    [InlineData("ticket:147")]
    [InlineData("character:42")]
    [InlineData("character:{0f8fad5b-d9cb-469f-a165-70867728950e}")]
    [InlineData("character:0f8fad5bd9cb469fa16570867728950e")]
    [InlineData("character: 0f8fad5b-d9cb-469f-a165-70867728950e")]
    [InlineData("filed_report:0")]
    [InlineData("filed_report:-3")]
    [InlineData("filed_report:007")]
    [InlineData("filed_report:+7")]
    [InlineData("filed_report:99999999999999999999")]
    [InlineData("billing_record:sub-abcde-12345")]
    [InlineData("billing_record:INV-ABCDE-12345")]
    [InlineData("billing_record:SUB-ABCDE-1234")]
    [InlineData("billing_record:SUB-GHIJK-12345")]
    [InlineData("billing_record:SUB-ABCDE-12345\n")]
    [InlineData("billing_record:ECHO-ABCD1234")]
    public void Anything_else_is_refused(string? raw)
    {
        Assert.False(EntityReference.TryParse(raw, out var reference));
        Assert.Null(reference);
    }

    [Fact]
    public void A_list_folds_duplicates_and_refuses_whole_on_one_bad_entry()
    {
        var parsed = EntityReference.ParseAll(
        [
            "character:0F8FAD5B-D9CB-469F-A165-70867728950E",
            "character:0f8fad5b-d9cb-469f-a165-70867728950e",
            "filed_report:12",
        ]);
        Assert.Equal(["character:0f8fad5b-d9cb-469f-a165-70867728950e", "filed_report:12"], parsed.Select(r => r.ToString()));

        var bad = Assert.Throws<SupportValidationException>(() => EntityReference.ParseAll(["filed_report:12", "user:1"]));
        Assert.Equal(EntityReference.InvalidRefCode, bad.Code);
    }

    [Fact]
    public void A_ticket_carries_at_most_ten_references()
    {
        var eleven = Enumerable.Range(1, 11).Select(i => $"filed_report:{i}").ToArray();

        Assert.Equal(10, EntityReference.ParseAll(eleven[..10]).Count);
        Assert.Equal(EntityReference.TooManyRefsCode, Assert.Throws<SupportValidationException>(() => EntityReference.ParseAll(eleven)).Code);
    }
}
