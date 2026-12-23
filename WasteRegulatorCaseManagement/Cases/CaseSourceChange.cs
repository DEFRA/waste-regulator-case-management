namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// A change made to a submission in the source system after its case was
/// created, as validated at the endpoint. <see cref="SubmissionState"/>
/// is the submission's new state, as one of its case type's states. Who made
/// the change and when are absent when the source system does not say.
/// </summary>
public sealed record CaseSourceChange(
	string SourceSystemId,
	string SubmissionState,
	string? Reason = null,
	string? ChangedById = null,
	string? ChangedByName = null,
	DateTime? ChangedAt = null
);
