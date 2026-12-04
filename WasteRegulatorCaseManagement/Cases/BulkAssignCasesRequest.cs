using System.ComponentModel;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Request body for assigning multiple cases to one caseworker in a single call.
/// </summary>
[Description("The cases to assign and the caseworker to assign them to.")]
internal sealed record BulkAssignCasesRequest(
	[property: Description("Case ids to assign (1 to 100 non-blank ids, each at most 128 characters). Duplicates are ignored.")]
	IReadOnlyList<string>? CaseIds,

	[property: Description("The caseworker's user id, at most 128 characters.")]
	string? AssigneeId,

	[property: Description("The caseworker's name, kept on each assigned case for display, at most 256 characters. Leading and trailing whitespace is removed.")]
	string? AssigneeName = null,

	[property: Description("The name of the caseworker making the assignment, recorded on each timeline, at most 256 characters. Leading and trailing whitespace is removed.")]
	string? ActorName = null,

	[property: Description("When true, cases that already have an assignee are left unchanged and reported as `already_assigned` in `failed`.")]
	bool OnlyIfUnassigned = false
);
