namespace WasteRegulatorCaseManagement.Auth;

public static class AwsWebIdentityDefaults
{
	/// <summary>
	/// Authentication scheme for bearer tokens issued by AWS STS
	/// <c>GetWebIdentityToken</c>. Not the default scheme: only endpoints
	/// whose policy names it (see <see cref="SecureHealthPolicy"/>) use it.
	/// </summary>
	public const string AuthenticationScheme = "AwsWebIdentity";

	/// <summary>
	/// Variable CDP sets to the OpenID discovery document URL
	/// (<c>…/.well-known/openid-configuration</c>) of the STS token issuer
	/// whose tokens the service accepts.
	/// </summary>
	public const string OidcUrlVariable = "CDP_JWT_OIDC_URL";

	/// <summary>Configuration section holding <see cref="AwsWebIdentityOptions"/>.</summary>
	public const string SectionName = "WebIdentityAuth";

	/// <summary>
	/// Audience accepted when <c>WebIdentityAuth:Audience</c> is missing or
	/// blank. Whichever value applies is the only one accepted.
	/// </summary>
	public const string DefaultAudience = "waste-packaging-regulators-fe";

	/// <summary>
	/// Signing algorithms STS offers for <c>GetWebIdentityToken</c>. Any
	/// other <c>alg</c>, including <c>none</c> and HMAC, is rejected.
	/// </summary>
	public static readonly string[] SigningAlgorithms = ["RS256", "ES384"];

	/// <summary>
	/// Allowed clock difference when checking <c>exp</c> and <c>nbf</c>.
	/// STS tokens live 60 to 3600 seconds, so the library's five-minute
	/// default would stretch the shortest by a factor of six.
	/// </summary>
	public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);
}
