namespace AgentSupport.Api.Auth;

/// <summary>What a validated <c>support</c> token established: nothing else about the caller is trusted.</summary>
/// <param name="Issuer">The token's <c>iss</c>: the tenant comes from it.</param>
/// <param name="Subject">The token's <c>sub</c>: the platform user id.</param>
/// <param name="SessionId">The token's <c>sid</c>, when the session had one.</param>
/// <param name="IssuedAt">The token's <c>iat</c>: a write needs it within 60 s.</param>
/// <param name="ExpiresAt">The token's <c>exp</c>: the staff stream closes there.</param>
public sealed record SupportTokenClaims(string Issuer, string Subject, string? SessionId, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt);
