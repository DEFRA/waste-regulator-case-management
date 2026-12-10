using System.Diagnostics.CodeAnalysis;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Machine-readable reasons why an individual case could not be unassigned in
/// a bulk unassignment call.
/// </summary>
public static class BulkUnassignFailureReasons
{
	public const string NotFound = "not_found";
	public const string TerminalState = "terminal_state";
	public const string ConcurrencyConflict = "concurrency_conflict";
}

/// <summary>
/// Engine input for unassigning multiple cases in one request.
/// </summary>
public sealed record BulkUnassignCommand(
	IReadOnlyList<string>? CaseIds,
	string? ActorName = null
);

/// <summary>
/// Per-case failure reported by <see cref="ICaseService.UnassignManyAsync"/>.
/// </summary>
public sealed record BulkUnassignCaseFailure(
	string CaseId,
	string Reason,
	string Message
);

/// <summary>
/// Result of a bulk unassignment operation: either request-level validation
/// failed before any case was touched, or every requested case was processed into
/// <see cref="Unassigned"/> or <see cref="Failed"/>.
/// </summary>
public sealed record BulkUnassignResult
{
	private BulkUnassignResult(
		IReadOnlyList<Case> unassigned,
		IReadOnlyList<BulkUnassignCaseFailure> failed,
		CaseActionFailureCode? failureCode,
		string? message
	)
	{
		Unassigned = unassigned;
		Failed = failed;
		FailureCode = failureCode;
		Message = message;
	}

	public IReadOnlyList<Case> Unassigned { get; }
	public IReadOnlyList<BulkUnassignCaseFailure> Failed { get; }
	public CaseActionFailureCode? FailureCode { get; }
	public string? Message { get; }

	[MemberNotNullWhen(false, nameof(FailureCode), nameof(Message))]
	public bool IsSuccess => FailureCode is null;

	public static BulkUnassignResult Success(
		IReadOnlyList<Case> unassigned,
		IReadOnlyList<BulkUnassignCaseFailure> failed
	) => new(unassigned, failed, failureCode: null, message: null);

	public static BulkUnassignResult Failure(CaseActionFailureCode code, string message) =>
		new([], [], code, message);
}
