namespace WasteRegulatorCaseManagement.Auth;

/// <summary>
/// Authorisation policy for creating cases and applying source system changes:
/// only the Case Intake Processor, identified by its API-key-verified client
/// id, may call <c>POST /cases</c> and <c>POST /cases/source-changes</c>.
/// </summary>
public static class CaseIntakePolicy
{
	public const string Name = "CaseIntake";

	/// <summary>Configuration key overriding <see cref="DefaultClientId"/>.</summary>
	public const string ClientIdKey = "Auth:CaseIntakeClientId";

	public const string DefaultClientId = "case-intake-processor";
}
