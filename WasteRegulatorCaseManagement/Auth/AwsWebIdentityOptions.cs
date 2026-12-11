namespace WasteRegulatorCaseManagement.Auth;

/// <summary>
/// Settings for checking AWS STS <c>GetWebIdentityToken</c> tokens, bound
/// from the <c>WebIdentityAuth</c> section and, for the discovery document,
/// from <c>CDP_JWT_OIDC_URL</c>. The discovery document is not required at
/// startup: while it is missing, endpoints using the scheme fail closed with
/// 503 rather than stopping the service from booting. The audience falls
/// back to <see cref="AwsWebIdentityDefaults.DefaultAudience"/>.
/// </summary>
public sealed class AwsWebIdentityOptions
{
	/// <summary>
	/// The issuer's OpenID discovery document URL, from
	/// <see cref="AwsWebIdentityDefaults.OidcUrlVariable"/>, used as is. The
	/// document's <c>issuer</c> is the only <c>iss</c> accepted, and its
	/// <c>jwks_uri</c> names the signing keys.
	/// </summary>
	public string? OidcUrl { get; set; }

	/// <summary>
	/// The audience callers request from <c>GetWebIdentityToken</c>; must
	/// appear in the token's <c>aud</c> claim, compared ordinally. A missing
	/// or blank value becomes <see cref="AwsWebIdentityDefaults.DefaultAudience"/>.
	/// </summary>
	public string Audience { get; set; } = AwsWebIdentityDefaults.DefaultAudience;

	public bool IsConfigured => !string.IsNullOrWhiteSpace(OidcUrl);
}
