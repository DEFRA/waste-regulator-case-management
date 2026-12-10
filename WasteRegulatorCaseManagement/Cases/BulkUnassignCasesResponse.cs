using System.ComponentModel;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// API response for <c>POST /cases/unassign</c>, reporting which cases were
/// unassigned and which could not be unassigned.
/// </summary>
[Description("The outcome of a bulk case unassignment request.")]
public sealed record BulkUnassignCasesResponse(
	[property: Description("Cases that were unassigned (including cases that were already unassigned).")]
	IReadOnlyList<CaseListItemResponse> Unassigned,

	[property: Description("Cases that could not be unassigned, with the reason for each.")]
	IReadOnlyList<BulkUnassignCaseFailureResponse> Failed
);

/// <summary>
/// A single case that could not be unassigned during a bulk unassignment request.
/// </summary>
[Description("A case that could not be unassigned, with the reason.")]
public sealed record BulkUnassignCaseFailureResponse(
	[property: Description("Id of the case that was not unassigned.")]
	string CaseId,

	[property: Description("Machine-readable reason: `not_found`, `terminal_state`, or `concurrency_conflict`.")]
	string Reason,

	[property: Description("Human-readable explanation of why the case could not be unassigned.")]
	string Message
);
