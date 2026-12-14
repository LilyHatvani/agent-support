using System.Globalization;
using System.Text.RegularExpressions;

namespace AgentSupport.Core.References;

/// <summary>The phase-1 reference kinds.</summary>
public enum EntityReferenceKind
{
    Character,
    Mode,
    Lorebook,
    Conversation,
    Package,
    FiledReport,
    BillingRecord,
}

/// <summary>
/// A typed reference to a platform entity, <c>&lt;kind&gt;:&lt;id&gt;</c>. Parsed here, validated by the adapter
/// as the actor at create time (<c>entity-refs/resolve</c>; an invalid or invisible one is 422 <c>ref_not_allowed</c>),
/// stored as the opaque canonical text, and looked up at view time by the staff console from the platform.
///
/// <para>The id shapes: the five content kinds
/// (<c>character</c>, <c>mode</c>, <c>lorebook</c>, <c>conversation</c>, <c>package</c>) are the entity's public UUID, the
/// handle every platform route and link uses for them, canonicalized to lowercase hyphenated form; <c>filed_report</c> is the
/// report's positive integer id (<c>filed_reports.id</c>); <c>billing_record</c> is a
/// journal reference exactly as the platform's billing support link shape-checks it,
/// <c>^(SUB|SEC|ORD|PUR|CMT)-[0-9A-F]{5}-[0-9A-F]{5}$</c>. The kind is
/// exact lowercase; nothing else is case-folded or trimmed, because a reference is something the platform minted.</para>
/// </summary>
public sealed partial record EntityReference(EntityReferenceKind Kind, string Id)
{
    /// <summary>A ticket carries at most this many references (misuse prevention; names no cap).</summary>
    public const int MaxPerTicket = 10;

    /// <summary>Longest accepted raw reference: <c>conversation:</c> plus a UUID is 49; room to spare, no more.</summary>
    public const int MaxLength = 64;

    public const string InvalidRefCode = "ref_invalid";
    public const string TooManyRefsCode = "too_many_refs";

    private static readonly IReadOnlyDictionary<string, EntityReferenceKind> Kinds = new Dictionary<string, EntityReferenceKind>(StringComparer.Ordinal)
    {
        ["character"] = EntityReferenceKind.Character,
        ["mode"] = EntityReferenceKind.Mode,
        ["lorebook"] = EntityReferenceKind.Lorebook,
        ["conversation"] = EntityReferenceKind.Conversation,
        ["package"] = EntityReferenceKind.Package,
        ["filed_report"] = EntityReferenceKind.FiledReport,
        ["billing_record"] = EntityReferenceKind.BillingRecord,
    };

    public static string KindName(EntityReferenceKind kind) => kind switch
    {
        EntityReferenceKind.Character => "character",
        EntityReferenceKind.Mode => "mode",
        EntityReferenceKind.Lorebook => "lorebook",
        EntityReferenceKind.Conversation => "conversation",
        EntityReferenceKind.Package => "package",
        EntityReferenceKind.FiledReport => "filed_report",
        EntityReferenceKind.BillingRecord => "billing_record",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>The canonical stored form, <c>kind:id</c>.</summary>
    public override string ToString() => $"{KindName(Kind)}:{Id}";

    public static bool TryParse(string? raw, out EntityReference? reference)
    {
        reference = null;
        if (string.IsNullOrEmpty(raw) || raw.Length > MaxLength) return false;

        var colon = raw.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == raw.Length - 1) return false;
        if (!Kinds.TryGetValue(raw[..colon], out var kind)) return false;

        var id = raw[(colon + 1)..];
        var canonical = kind switch
        {
            EntityReferenceKind.FiledReport => CanonicalPositiveInteger(id),
            EntityReferenceKind.BillingRecord => BillingRecordPattern().IsMatch(id) ? id : null,
            _ => CanonicalUuid(id),
        };
        if (canonical is null) return false;

        reference = new EntityReference(kind, canonical);
        return true;
    }

    /// <summary>
    /// A filing's references: each parsed, duplicates (by canonical form) folded, at most <see cref="MaxPerTicket"/>.
    /// Any unparseable one refuses the whole list (422 <see cref="InvalidRefCode"/>), so a ticket is never filed with
    /// part of what the person attached.
    /// </summary>
    public static IReadOnlyList<EntityReference> ParseAll(IEnumerable<string>? raw)
    {
        if (raw is null) return [];
        var parsed = new List<EntityReference>();
        foreach (var item in raw)
        {
            if (!TryParse(item, out var reference))
                throw new SupportValidationException(InvalidRefCode, "A reference isn't one Support accepts.");
            if (!parsed.Contains(reference!)) parsed.Add(reference!);
        }
        if (parsed.Count > MaxPerTicket)
            throw new SupportValidationException(TooManyRefsCode, $"A ticket carries at most {MaxPerTicket} references.");
        return parsed;
    }

    private static string? CanonicalUuid(string id)
    {
        // Exactly the 36-character hyphenated form ("D"); braces, no-hyphen and other spellings aren't the platform's.
        if (id.Length != 36 || !Guid.TryParseExact(id, "D", out var guid)) return null;
        return guid.ToString("D", CultureInfo.InvariantCulture);
    }

    private static string? CanonicalPositiveInteger(string id)
    {
        // Digits only, no sign, no leading zero, fits a BIGINT.
        if (id.Length is 0 or > 19 || id[0] == '0' || !id.All(char.IsAsciiDigit)) return null;
        return long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    // \z, not $: .NET's $ also matches before a trailing newline.
    [GeneratedRegex(@"^(SUB|SEC|ORD|PUR|CMT)-[0-9A-F]{5}-[0-9A-F]{5}\z", RegexOptions.CultureInvariant)]
    private static partial Regex BillingRecordPattern();
}
