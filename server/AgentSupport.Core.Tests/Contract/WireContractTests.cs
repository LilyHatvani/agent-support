using System.Reflection;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Lifecycle;
using AgentSupport.Core.Projection;
using AgentSupport.Core.References;
using Xunit;

namespace AgentSupport.Core.Tests.Contract;

/// <summary>
/// The client references nothing of the engine, so a few values exist on both sides of the wire: the relay
/// payload the engine writes and the bot reads, the error codes, the caller ids. These hold each pair equal.
/// </summary>
public sealed class WireContractTests
{
    [Fact]
    public void A_relay_payload_written_by_the_engine_reads_back_whole_on_the_bots_side()
    {
        var written = new RelayMessagePayload
        {
            TicketNumber = 147,
            MessageSeq = 9,
            AuthorRole = "staff",
            AuthorName = Audience.SupportTeamName,
            IsAssistant = false,
            Content = "We reset it for you.",
            AttachmentIds = [Guid.Parse("20000000-0000-0000-0000-000000000001")],
        };

        // Stored as JSONB with no particular naming policy, read with the client's options.
        var json = JsonSerializer.Serialize(written);
        var read = JsonSerializer.Deserialize<RelayChannelMessage>(json, SupportJson.Options);

        Assert.NotNull(read);
        Assert.Equal(
            (written.TicketNumber, written.MessageSeq, written.AuthorRole, written.AuthorName, written.IsAssistant, written.Content),
            (read.TicketNumber, read.MessageSeq, read.AuthorRole, read.AuthorName, read.IsAssistant, read.Content));
        Assert.Equal(written.AttachmentIds, read.AttachmentIds);
        Assert.Equal(JsonNames(typeof(RelayMessagePayload)), JsonNames(typeof(RelayChannelMessage)));
    }

    [Fact]
    public void A_requester_event_payload_uses_the_adapters_names()
    {
        // The service forwards the payload to the adapter's user-events route with the recipient's sub beside it.
        using var payload = JsonDocument.Parse(JsonSerializer.Serialize(new RequesterEventPayload { Kind = "ticket_status", Number = 3, Status = "waiting" }));
        var adapterNames = JsonSerializer.SerializeToDocument(new UserEventRequest("42", "x", 1, "y"), SupportJson.Options)
            .RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();

        Assert.All(payload.RootElement.EnumerateObject(), member => Assert.Contains(member.Name, adapterNames));
        Assert.Equal(["kind", "number", "status"], payload.RootElement.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Every_code_the_engine_answers_is_a_client_error_code()
    {
        var clientCodes = Constants(typeof(SupportErrorCodes)).ToHashSet();
        var engineCodes = Constants(typeof(AuthorizationCodes))
            .Concat(Constants(typeof(LifecycleCodes)))
            .Append(EntityReference.InvalidRefCode)
            .Append(EntityReference.TooManyRefsCode);

        Assert.All(engineCodes, code => Assert.Contains(code, clientCodes));
    }

    [Fact]
    public void The_engine_and_the_client_name_the_same_three_callers()
    {
        Assert.Equal(
            new[] { SupportServiceCallers.Bot, SupportServiceCallers.Importer, SupportServiceCallers.Platform },
            ServiceCallers.All.Order(StringComparer.Ordinal));
    }

    private static string[] Constants(Type type) =>
        type.GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToArray();

    private static string[] JsonNames(Type type) =>
        type.GetProperties()
            .Select(p => p.GetCustomAttribute<System.Text.Json.Serialization.JsonPropertyNameAttribute>()?.Name ?? $"<unnamed {p.Name}>")
            .Order(StringComparer.Ordinal)
            .ToArray();
}
