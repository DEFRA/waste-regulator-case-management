using System.Diagnostics.CodeAnalysis;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Validates a <see cref="CaseSourceChangeRequest"/> against its case type
/// and turns it into a <see cref="CaseSourceChange"/>.
/// </summary>
internal static class CaseSourceChangeBinding
{
	/// <summary>
	/// Sets <paramref name="type"/> and <paramref name="change"/> when the
	/// request is valid; otherwise sets <paramref name="error"/> to a message
	/// describing the first problem.
	/// </summary>
	public static bool TryRead(
		CaseSourceChangeRequest request,
		CaseRegistry registry,
		[NotNullWhen(true)] out CaseModuleConfig? type,
		[NotNullWhen(true)] out CaseSourceChange? change,
		[NotNullWhen(false)] out string? error
	)
	{
		type = null;
		change = null;

		var changedById = request.ChangedById;
		var changedByName = request.ChangedByName;
		error = CaseIntakeBinding.RequireValue(request.CaseType, "caseType")
			?? CaseIntakeBinding.RequireValue(request.SourceSystemId, "sourceSystemId")
			?? CaseIntakeBinding.RequireValue(request.SubmissionState, "submissionState")
			?? CaseIntakeBinding.NormaliseOptional(ref changedById, "changedById", CaseService.MaxAssigneeIdLength)
			?? CaseIntakeBinding.NormaliseOptional(ref changedByName, "changedByName", CaseService.MaxActorNameLength);
		if (error is not null)
		{
			return false;
		}

		var caseType = request.CaseType.Trim();
		var submissionState = request.SubmissionState.Trim();
		type = registry.Find(caseType);
		if (type is null)
		{
			error = $"No case type is registered with id '{caseType}'.";
			return false;
		}
		if (type.SourceSystem?.Moves.Any(move => string.Equals(move.SubmissionState, submissionState, StringComparison.Ordinal)) != true)
		{
			error = $"Case type '{caseType}' has no source system move for submission state '{submissionState}'.";
			return false;
		}

		change = new CaseSourceChange(
			request.SourceSystemId.Trim(),
			submissionState,
			string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
			changedById,
			changedByName,
			request.ChangedAt is { } changedAt ? CaseIntakeBinding.AsUtc(changedAt) : null
		);
		return true;
	}
}
