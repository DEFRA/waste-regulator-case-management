using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;

namespace WasteRegulatorCaseManagement.Auth;

/// <summary>
/// JwtBearer events that give the AWS WebIdentity scheme its status codes.
/// JwtBearer answers every failure with 401; this scheme separates three
/// cases:
/// <list type="bullet">
/// <item>no bearer token: 401 with <c>WWW-Authenticate: Bearer</c> (JwtBearer's default);</item>
/// <item>a token that fails validation (signature, issuer, audience, expiry, algorithm, or malformed): 403;</item>
/// <item>the token cannot be checked, because the scheme is not configured or the issuer's signing keys cannot be fetched: 503.</item>
/// </list>
/// The token itself is never logged.
/// </summary>
public sealed class AwsWebIdentityEvents(
	IOptionsMonitor<AwsWebIdentityOptions> settings,
	ILogger<AwsWebIdentityEvents> logger
) : JwtBearerEvents
{
	private const string BearerPrefix = "Bearer ";
	private static readonly object s_outcomeKey = new();

	private enum Outcome
	{
		InvalidToken,
		Unavailable,
	}

	public override async Task MessageReceived(MessageReceivedContext context)
	{
		var token = ReadBearerToken(context.Request);
		if (token is null)
		{
			context.NoResult();
			return;
		}

		context.Token = token;

		if (!settings.CurrentValue.IsConfigured)
		{
			logger.LogCritical(
				"AWS WebIdentity authentication is not configured: set {Section}:Issuer and {Section}:Audience. Rejecting request to {Path} with 503.",
				AwsWebIdentityDefaults.SectionName,
				AwsWebIdentityDefaults.SectionName,
				context.Request.Path
			);
			Fail(context, Outcome.Unavailable, "AWS WebIdentity authentication is not configured");
			return;
		}

		// Fetch the issuer's signing keys up front. JsonWebTokenHandler
		// swallows a fetch failure and reports the token as signed by an
		// unknown key, which would turn an outage into a 403. The
		// ConfigurationManager caches the keys, and once it has fetched
		// them keeps serving them if a later refresh fails, so this only
		// throws when no keys have ever been fetched.
		var configurationManager = context.Options.ConfigurationManager;
		if (configurationManager is null)
		{
			Fail(context, Outcome.Unavailable, "AWS WebIdentity signing keys are not available");
			return;
		}

		try
		{
			await configurationManager.GetConfigurationAsync(context.HttpContext.RequestAborted);
		}
		catch (Exception ex) when (ex is not OperationCanceledException)
		{
			logger.LogError(
				ex,
				"AWS WebIdentity signing keys could not be fetched for issuer {Issuer}. Rejecting request to {Path} with 503.",
				settings.CurrentValue.Issuer,
				context.Request.Path
			);
			Fail(context, Outcome.Unavailable, "AWS WebIdentity signing keys are not available");
		}
	}

	public override Task AuthenticationFailed(AuthenticationFailedContext context)
	{
		context.HttpContext.Items.TryAdd(s_outcomeKey, Outcome.InvalidToken);
		logger.LogWarning(
			"AWS WebIdentity token rejected on {Method} {Path}: {FailureType}: {FailureReason}",
			context.Request.Method,
			context.Request.Path,
			context.Exception.GetType().Name,
			context.Exception.Message
		);
		return Task.CompletedTask;
	}

	public override Task Challenge(JwtBearerChallengeContext context)
	{
		if (context.AuthenticateFailure is null)
		{
			// No token: keep JwtBearer's 401 and WWW-Authenticate: Bearer.
			return Task.CompletedTask;
		}

		context.HandleResponse();
		context.Response.StatusCode =
			context.HttpContext.Items.TryGetValue(s_outcomeKey, out var outcome)
			&& outcome is Outcome.Unavailable
				? StatusCodes.Status503ServiceUnavailable
				: StatusCodes.Status403Forbidden;
		return Task.CompletedTask;
	}

	private static void Fail(MessageReceivedContext context, Outcome outcome, string reason)
	{
		context.HttpContext.Items[s_outcomeKey] = outcome;
		context.Fail(reason);
	}

	/// <summary>
	/// Reads <c>Authorization: Bearer &lt;token&gt;</c> the way JwtBearer
	/// does: case-insensitive scheme, surrounding whitespace trimmed. Returns
	/// <c>null</c> when there is no header, another scheme, or an empty token.
	/// </summary>
	private static string? ReadBearerToken(HttpRequest request)
	{
		string? authorization = request.Headers.Authorization;
		if (
			string.IsNullOrEmpty(authorization)
			|| !authorization.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase)
		)
		{
			return null;
		}

		var token = authorization[BearerPrefix.Length..].Trim();
		return token.Length == 0 ? null : token;
	}
}
