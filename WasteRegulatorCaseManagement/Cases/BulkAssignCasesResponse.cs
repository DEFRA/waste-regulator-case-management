using System.ComponentModel;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// API response for <c>POST /cases/assign</c>, reporting which cases were
/// assigned and which could not be assigned.
/// </summary>
[Description("The outcome of a bulk case assignment request.")]
public sealed record BulkAssignCasesResponse(
	[property: Description("Cases that were assigned (or already assigned to the same user when `onlyIfUnassigned` is false).")]
	IReadOnlyList<CaseListItemResponse> Assigned,

	[property: Description("Cases that could not be assigned, with the reason for each.")]
	IReadOnlyList<BulkAssignCaseFailureResponse> Failed
);

/// <summary>
/// A single case that could not be assigned during a bulk assignment request.
/// </summary>
[Description("A case that could not be assigned, with the reason.")]
public sealed record BulkAssignCaseFailureResponse(
	[property: Description("Id of the case that was not assigned.")]
	string CaseId,

	[property: Description("Machine-readable reason: `already_assigned`, `not_found`, `terminal_state`, or `concurrency_conflict`.")]
	string Reason,

	[property: Description("Human-readable explanation of why the case could not be assigned.")]
	string Message
);
