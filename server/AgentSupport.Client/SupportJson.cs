using System.Text.Json;

namespace AgentSupport.Client;

/// <summary>
/// The one JSON shape of Support's service and adapter wire, used by the service, the platform's adapter, the platform callers and
/// the tests: web defaults (camelCase), a non-nullable member sent as <c>null</c> is refused, and a constructor
/// parameter with no default must be present (the GitService.Client precedent).
/// </summary>
public static class SupportJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            MaxDepth = 32,
        };
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }
}
