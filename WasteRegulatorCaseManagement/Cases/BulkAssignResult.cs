namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Machine-readable reasons why an individual case could not be assigned in a
/// bulk assignment call.
/// </summary>
public static class BulkAssignFailureReasons
{
	public const string AlreadyAssigned = "already_assigned";
	public const string NotFound = "not_found";
	public const string TerminalState = "terminal_state";
	public const string ConcurrencyConflict = "concurrency_conflict";
}

/// <summary>
/// Engine input for assigning multiple cases in one request.
/// </summary>
public sealed record BulkAssignCommand(
	IReadOnlyList<string>? CaseIds,
	string? AssigneeId,
	string? AssigneeName = null,
	string? ActorName = null,
	bool OnlyIfUnassigned = false
);

/// <summary>
/// Per-case failure reported by <see cref="ICaseService.AssignManyAsync"/>.
/// </summary>
public sealed record BulkAssignCaseFailure(
	string CaseId,
	string Reason,
	string Message
);

/// <summary>
/// Result of a bulk assignment operation: either request-level validation failed
/// before any case was touched, or every requested case was processed into
/// <see cref="Assigned"/> or <see cref="Failed"/>.
/// </summary>
public sealed record BulkAssignResult
{
	private BulkAssignResult(
		IReadOnlyList<Case> assigned,
		IReadOnlyList<BulkAssignCaseFailure> failed,
		CaseActionFailureCode? failureCode,
		string? message
	)
	{
		Assigned = assigned;
		Failed = failed;
		FailureCode = failureCode;
		Message = message;
	}

	public IReadOnlyList<Case> Assigned { get; }
	public IReadOnlyList<BulkAssignCaseFailure> Failed { get; }
	public CaseActionFailureCode? FailureCode { get; }
	public string? Message { get; }

	public bool IsSuccess => FailureCode is null;

	public static BulkAssignResult Success(
		IReadOnlyList<Case> assigned,
		IReadOnlyList<BulkAssignCaseFailure> failed
	) => new(assigned, failed, failureCode: null, message: null);

	public static BulkAssignResult Failure(CaseActionFailureCode code, string message) =>
		new([], [], code, message);
}
