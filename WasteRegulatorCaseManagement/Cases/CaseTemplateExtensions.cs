namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// A template's main and reopen workflows read as one: the engine treats the
/// reopen states and actions as states and actions of the case type
/// everywhere, after the main ones.
/// </summary>
internal static class CaseTemplateExtensions
{
	/// <summary>The main states, then the reopen states.</summary>
	internal static IEnumerable<CaseState> AllStates(this ICaseTemplate template) =>
		template.Reopen is { } reopen ? template.States.Concat(reopen.States) : template.States;

	/// <summary>The main transitions, then the reopen transitions.</summary>
	internal static IEnumerable<CaseTransition> AllTransitions(this ICaseTemplate template) =>
		template.Reopen is { } reopen ? template.Transitions.Concat(reopen.Transitions) : template.Transitions;
}
