namespace WasteRegulatorCaseManagement.Auth;

/// <summary>
/// Settings for checking AWS STS <c>GetWebIdentityToken</c> tokens, bound
/// from the <c>WebIdentityAuth</c> section. Neither value is required at
/// startup: while either is missing, endpoints using the scheme fail closed
/// with 503 rather than stopping the service from booting.
/// </summary>
public sealed class AwsWebIdentityOptions
{
	/// <summary>
	/// The calling account's token issuer URL, for example
	/// <c>https://&lt;id&gt;.tokens.sts.global.api.aws</c>. Must match the
	/// token's <c>iss</c> claim exactly. Its OpenID discovery document names
	/// the JWKS endpoint holding the signing keys.
	/// </summary>
	public string? Issuer { get; set; }

	/// <summary>
	/// The audience callers request from <c>GetWebIdentityToken</c>; must
	/// appear in the token's <c>aud</c> claim.
	/// </summary>
	public string? Audience { get; set; }

	public bool IsConfigured =>
		!string.IsNullOrWhiteSpace(Issuer) && !string.IsNullOrWhiteSpace(Audience);
}
