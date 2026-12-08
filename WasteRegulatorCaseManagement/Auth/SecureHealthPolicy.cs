namespace WasteRegulatorCaseManagement.Auth;

/// <summary>
/// Authorisation policy for <c>/health/secure</c>: the caller must present a
/// valid AWS STS <c>GetWebIdentityToken</c> bearer token, checked by the
/// <see cref="AwsWebIdentityDefaults.AuthenticationScheme"/> scheme only.
/// </summary>
public static class SecureHealthPolicy
{
	public const string Name = "SecureHealth";
}
