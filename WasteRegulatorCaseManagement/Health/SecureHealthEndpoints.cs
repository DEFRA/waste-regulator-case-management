using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;
using WasteRegulatorCaseManagement.Auth;

namespace WasteRegulatorCaseManagement.Health;

/// <summary>Body of a successful <c>/health/secure</c> response.</summary>
/// <param name="Subject">The token's <c>sub</c> claim: the calling AWS principal.</param>
/// <param name="Audience">The audience the token was checked against.</param>
public sealed record SecureHealthResponse(string Subject, string Audience);

/// <summary>
/// <c>/health/secure</c>: confirms the caller holds a valid AWS STS
/// <c>GetWebIdentityToken</c> bearer token. Runs no health checks; those
/// stay on <c>/health</c> and <c>/health/ready</c>.
/// </summary>
/// <remarks>
/// Returns 200 with the token's subject and audience. Without a token returns
/// 401; with a token that is invalid, expired or for another audience returns
/// 403; when the token cannot be checked, because the issuer's signing keys
/// cannot be fetched or the service is not configured, returns 503.
/// </remarks>
public static class SecureHealthEndpoints
{
	public const string Path = "/health/secure";

	[ExcludeFromCodeCoverage]
	public static IEndpointRouteBuilder MapSecureHealthEndpoints(this IEndpointRouteBuilder app)
	{
		app.MapMethods(Path, [HttpMethods.Get, HttpMethods.Head], GetSecureHealth)
			.RequireAuthorization(SecureHealthPolicy.Name)
			.ExcludeFromDescription();

		return app;
	}

	internal static Ok<SecureHealthResponse> GetSecureHealth(
		ClaimsPrincipal user,
		IOptions<AwsWebIdentityOptions> options
	) =>
		TypedResults.Ok(
			new SecureHealthResponse(
				user.FindFirstValue("sub") ?? string.Empty,
				options.Value.Audience ?? string.Empty
			)
		);
}
