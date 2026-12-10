using System.ComponentModel;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Request body for unassigning multiple cases in a single call.
/// </summary>
[Description("The cases to unassign and the caseworker unassigning them.")]
internal sealed record BulkUnassignCasesRequest(
	[property: Description("Case ids to unassign (1 to 100 non-blank ids, each at most 128 characters). Duplicates are ignored.")]
	IReadOnlyList<string> CaseIds,

	[property: Description("The name of the caseworker unassigning the cases, recorded on each timeline, at most 256 characters. Leading and trailing whitespace is removed.")]
	string? ActorName = null
);
