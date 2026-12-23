using System.ComponentModel;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The body of a source system change: which submission changed, its
/// new state, and who changed it.
/// </summary>
[Description("A change made to a submission in the source system after its case was created.")]
internal sealed record CaseSourceChangeRequest(
	[property: Description("Case type of the submission's case, such as `CSoC`.")]
	string CaseType,

	[property: Description("The submission's id in the source system, as sent when its case was created.")]
	string SourceSystemId,

	[property: Description("The submission's new state, as one of the case type's states rather than the source system's own status. For CSoC, `ACCEPTED`, `CANCELLED` or `REMOVED`. The case can move to a different state: a cancelled submission moves an accepted CSoC case to `CANCELLED_AFTER_REOPEN`.")]
	string SubmissionState,

	[property: Description("Why the submission changed, recorded on the timeline and as the case's decision.")]
	string? Reason = null,

	[property: Description("User id of the person who made the change, at most 128 characters. Without it the change is recorded as made by the calling service.")]
	string? ChangedById = null,

	[property: Description("Name of the person who made the change, at most 256 characters.")]
	string? ChangedByName = null,

	[property: Description("When the change was made in the source system; now if missing. A time without an offset is taken as UTC.")]
	DateTime? ChangedAt = null
);
