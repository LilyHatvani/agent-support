using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Core;
using AgentSupport.Core.Lifecycle;
using AgentSupport.Core.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace AgentSupport.Api.Http;

/// <summary>The host's own refusal codes, beside the shared ones in <see cref="SupportErrorCodes"/>.</summary>
public static class HostCodes
{
    /// <summary>401 on a person route: no bearer, or one that isn't a valid <c>support</c> token. The console re-mints once on it.</summary>
    public const string Unauthenticated = "unauthenticated";

    public const string RateLimited = "rate_limited";
    public const string RequestTooLarge = "request_too_large";

    /// <summary>A body or query that isn't what the route takes.</summary>
    public const string BadRequest = "bad_request";

    /// <summary>409: an upload record that lapsed (24 h) or was already used: "Attach the file again".</summary>
    public const string UploadExpired = "upload_expired";

    /// <summary>422: a file type the tenant takes no uploads of.</summary>
    public const string ContentTypeNotAllowed = "content_type_not_allowed";

    /// <summary>422: the sealed copy isn't what the record allowed (size over the ceiling, another type, empty).</summary>
    public const string UploadRejected = "upload_rejected";

    /// <summary>503: the bucket isn't configured or didn't answer; nothing was written.</summary>
    public const string StorageUnavailable = "storage_unavailable";

    /// <summary>409: assigning to someone who can't act on tickets now.</summary>
    public const string AssigneeNotStaff = "assignee_not_staff";

    /// <summary>503: the adapter didn't answer a check this write needs (a reference, a member list); nothing was written.</summary>
    public const string AdapterUnavailable = "adapter_unavailable";

    public const string InternalError = "internal_error";

    /// <summary>The instance has no database configured (<c>DATABASE_URL</c>): the engine's routes can't serve.</summary>
    public const string DatabaseUnavailable = "database_unavailable";
}

/// <summary>Typed JSON answers (the declared type pinned, so a body is never <c>{}</c>) and the one error shape.</summary>
public static class ApiResults
{
    /// <summary>The browser and service wire: web defaults (camelCase), nulls written.</summary>
    public static JsonSerializerOptions Json { get; } = SupportJson.Options;

    public static IResult Ok<T>(T value, int status = StatusCodes.Status200OK) => new TypedJson<T>(value, status);

    public static IResult Error(int status, string code, string? message = null, string? currentStatus = null) =>
        new TypedJson<SupportErrorBody>(new SupportErrorBody { Code = code, Message = message, CurrentStatus = currentStatus }, status);

    public static IResult NotFound() => Error(StatusCodes.Status404NotFound, SupportErrorCodes.NotFound);

    public static IResult BadRequest(string? message = null) => Error(StatusCodes.Status400BadRequest, HostCodes.BadRequest, message);

    public static IResult Refused(LifecycleOutcome.Refused refused) =>
        Error(refused.HttpStatus, refused.Code, currentStatus: refused.CurrentStatus.ToWireStatus());

    /// <summary>
    /// The refusal filter every route group carries: a support schema refusal (SQLSTATE SU4xx) answers its status and code
    /// (every 404 the uniform <c>not_found</c>); a validation refusal answers 422 with its code. Anything else is a 500.
    /// </summary>
    public static async ValueTask<object?> RefusalFilter(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (SupportRefusalException refusal)
        {
            // The schema's own sentence for a person (a refusal's DETAIL), never on a not-found: that one says nothing more.
            return Error(refusal.Status, refusal.Code, refusal.Status == StatusCodes.Status404NotFound ? null : refusal.Detail);
        }
        catch (SupportValidationException invalid)
        {
            return Error(StatusCodes.Status422UnprocessableEntity, invalid.Code, invalid.Message);
        }
        catch (BadBodyException bad)
        {
            return BadRequest(bad.Message);
        }
        catch (Storage.AttachmentRefusedException refused)
        {
            return Error(refused.Status, refused.Code, refused.Message);
        }
        catch (Storage.SupportStorageException)
        {
            return Error(StatusCodes.Status503ServiceUnavailable, HostCodes.StorageUnavailable, "Attachments aren't available right now.");
        }
        catch (Adapter.TenantAdapterUnavailableException)
        {
            return Error(StatusCodes.Status503ServiceUnavailable, HostCodes.AdapterUnavailable, "the platform didn't answer; try again in a moment.");
        }
    }

    private static string ToWireStatus(this AgentSupport.Core.Tickets.TicketStatus status) =>
        AgentSupport.Core.Tickets.SupportVocabulary.ToWire(status);
}

/// <summary><c>WriteAsJsonAsync&lt;T&gt;</c> with the status: the repo's canonical pattern, as an <see cref="IResult"/>.</summary>
public sealed class TypedJson<T>(T value, int status) : IResult, IStatusCodeHttpResult
{
    public int? StatusCode => status;

    public T Value => value;

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = status;
        httpContext.Response.Headers.CacheControl = "no-store";
        await httpContext.Response.WriteAsJsonAsync<T>(value, ApiResults.Json, httpContext.RequestAborted);
    }
}
