using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace AgentSupport.Api.Http;

/// <summary>A body that isn't what the route takes: 400 <c>bad_request</c>, before anything is decided.</summary>
public sealed class BadBodyException(string message) : Exception(message);

/// <summary>A route's own refusal with its status and stable code (the refusal filter answers it), e.g. a uniform not-found.</summary>
public sealed class ApiRefusalException(int status, string code, string? message = null) : Exception(message ?? code)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Detail { get; } = message;
    public static ApiRefusalException NotFound() => new(404, "not_found");
}

/// <summary>
/// A request body read strictly and by hand (no minimal-API binding, the community <c>StrictJsonBody</c> rule): JSON,
/// one object, each member at most once and each one the route takes (names case-sensitive), every value its type. It
/// keeps "absent" apart from <c>null</c>, which a three-state update needs (omitted = don't change, <c>null</c> /
/// <c>""</c> = clear) and which Core's <c>Optional&lt;T&gt;</c> gives the platform hosts (out of this family's reach).
/// </summary>
public sealed class JsonBody
{
    private readonly Dictionary<string, JsonElement> _members;

    private JsonBody(Dictionary<string, JsonElement> members) => _members = members;

    /// <summary>An empty body (no bytes) reads as <c>{}</c> when <paramref name="emptyAllowed"/>.</summary>
    public static async Task<JsonBody> ReadAsync(HttpRequest request, bool emptyAllowed, params string[] allowed)
    {
        if (emptyAllowed && (request.ContentLength == 0 || (request.ContentLength is null && !request.Headers.ContainsKey("Transfer-Encoding"))))
            return new JsonBody(new Dictionary<string, JsonElement>(StringComparer.Ordinal));
        if (!request.HasJsonContentType()) throw new BadBodyException("The body must be JSON.");

        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(request.Body, new JsonDocumentOptions { MaxDepth = 16 }, request.HttpContext.RequestAborted);
        }
        catch (JsonException)
        {
            throw new BadBodyException("The body isn't valid JSON.");
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            throw new BadBodyException("The body couldn't be read.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new BadBodyException("The body must be a JSON object.");
            var members = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var member in root.EnumerateObject())
            {
                if (!allowed.Contains(member.Name, StringComparer.Ordinal)) throw new BadBodyException($"'{member.Name}' isn't a field this route takes.");
                if (!members.TryAdd(member.Name, member.Value.Clone())) throw new BadBodyException($"'{member.Name}' appears twice.");
            }
            return new JsonBody(members);
        }
    }

    public bool Has(string name) => _members.ContainsKey(name);

    /// <summary>Present and <c>null</c>.</summary>
    public bool IsNull(string name) => _members.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Null;

    public string? String(string name, int maxLength = 20_000)
    {
        if (!_members.TryGetValue(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.String) throw new BadBodyException($"'{name}' must be a string.");
        string text;
        try
        {
            text = v.GetString()!;
        }
        catch (InvalidOperationException)
        {
            throw new BadBodyException($"'{name}' isn't valid text.");
        }
        // PostgreSQL refuses a NUL in a text column (22021): the caller's mistake, refused here, not a 500 at the write.
        if (text.Contains('\0', StringComparison.Ordinal)) throw new BadBodyException($"'{name}' holds a NUL character.");
        if (text.Length > maxLength) throw new BadBodyException($"'{name}' is longer than {maxLength.ToString(CultureInfo.InvariantCulture)} characters.");
        return text;
    }

    public string RequiredString(string name, int maxLength = 20_000) =>
        String(name, maxLength) ?? throw new BadBodyException($"'{name}' is required.");

    public bool? Bool(string name)
    {
        if (!_members.TryGetValue(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new BadBodyException($"'{name}' must be true or false."),
        };
    }

    public long? Long(string name)
    {
        if (!_members.TryGetValue(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : throw new BadBodyException($"'{name}' must be a whole number.");
    }

    public int? Int(string name) =>
        Long(name) is { } n ? n is >= int.MinValue and <= int.MaxValue ? (int)n : throw new BadBodyException($"'{name}' is out of range.") : null;

    public Guid? Guid(string name) =>
        String(name, 64) is { } text
            ? System.Guid.TryParseExact(text, "D", out var id) ? id : throw new BadBodyException($"'{name}' must be an id.")
            : null;

    /// <summary>A snowflake: a string of digits above zero within BIGINT, or (from a .NET caller) a JSON number.</summary>
    public ulong? Snowflake(string name)
    {
        if (!_members.TryGetValue(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out var n) && n is > 0 and <= long.MaxValue) return n;
        if (v.ValueKind == JsonValueKind.String && ulong.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var s)
            && s is > 0 and <= long.MaxValue) return s;
        throw new BadBodyException($"'{name}' must be a Discord id.");
    }

    public IReadOnlyList<string>? Strings(string name, int maxItems, int maxLength = 200)
    {
        try
        {
            return Array(name, maxItems)?.Select(e => e.ValueKind == JsonValueKind.String && e.GetString() is { } s && s.Length <= maxLength && !s.Contains('\0')
                ? s
                : throw new BadBodyException($"'{name}' must be a list of strings.")).ToArray();
        }
        catch (InvalidOperationException)
        {
            throw new BadBodyException($"'{name}' isn't valid text.");
        }
    }

    public IReadOnlyList<Guid>? Guids(string name, int maxItems) =>
        Array(name, maxItems)?.Select(e => e.ValueKind == JsonValueKind.String && System.Guid.TryParseExact(e.GetString(), "D", out var id)
            ? id
            : throw new BadBodyException($"'{name}' must be a list of ids.")).ToArray();

    public IReadOnlyList<long>? Longs(string name, int maxItems) =>
        Array(name, maxItems)?.Select(e => e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var n)
            ? n
            : throw new BadBodyException($"'{name}' must be a list of numbers.")).ToArray();

    /// <summary>A nested object member, read with the same rules.</summary>
    public JsonElement? Element(string name) =>
        _members.TryGetValue(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    private IReadOnlyList<JsonElement>? Array(string name, int maxItems)
    {
        if (!_members.TryGetValue(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Array) throw new BadBodyException($"'{name}' must be a list.");
        if (v.GetArrayLength() > maxItems) throw new BadBodyException($"'{name}' holds more than {maxItems.ToString(CultureInfo.InvariantCulture)} items.");
        return v.EnumerateArray().ToArray();
    }
}
