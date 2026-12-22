using System.ComponentModel;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The body of a reopen: why the closed case is reopened, and the
/// caseworker's name and email.
/// </summary>
[Description("Why the case is reopened, and the caseworker reopening it.")]
internal sealed record ReopenCaseRequest(
	[property: Description("Why the case is being reopened, recorded on the timeline. Required and not blank. Leading and trailing whitespace is removed.")]
	string? Reason = null,

	[property: Description("The name of the caseworker reopening the case, recorded on the timeline and as the case's assignee name, at most 256 characters. Leading and trailing whitespace is removed.")]
	string? ActorName = null,

	[property: Description("The email address of the caseworker reopening the case, at most 320 characters. Leading and trailing whitespace is removed. It is checked but not stored.")]
	string? ActorEmail = null
);
