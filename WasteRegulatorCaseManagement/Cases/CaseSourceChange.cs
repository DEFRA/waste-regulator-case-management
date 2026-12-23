namespace WasteRegulatorCaseManagement.Cases;

/// <summary>A validated change to a submission in the source system.</summary>
public sealed record CaseSourceChange(
	string SourceSystemId,
	string SubmissionState,
	string? Reason = null,
	string? ChangedById = null,
	string? ChangedByName = null,
	DateTime? ChangedAt = null
);
