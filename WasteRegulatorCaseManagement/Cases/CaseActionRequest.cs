using System.ComponentModel;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The body of an action: the caseworker's decision, such as the reason a
/// CSoC submission is cancelled, and the caseworker's name and email.
/// </summary>
[Description("The decision recorded with the action, and the caseworker applying it.")]
internal sealed record CaseActionRequest(
	[property: Description("Decision fields, by name. An action that requires fields, such as CSoC `cancel` and its `reason`, is refused without them.")]
	IReadOnlyDictionary<string, string>? Decision = null,

	[property: Description("The name of the caseworker applying the action, recorded on the timeline and rendered into the completion event, at most 256 characters. Leading and trailing whitespace is removed.")]
	string? ActorName = null,

	[property: Description("The email address of the caseworker applying the action, rendered into the completion event, at most 320 characters. Leading and trailing whitespace is removed.")]
	string? ActorEmail = null
);
