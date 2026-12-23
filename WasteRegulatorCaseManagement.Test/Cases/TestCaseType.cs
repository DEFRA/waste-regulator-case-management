using WasteRegulatorCaseManagement.Cases;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Builds a minimal in-test case type used to exercise the engine.
/// </summary>
internal static class TestCaseType
{
	public static CaseModuleConfig Create(
		string caseType,
		string displayName,
		CaseState? initialState = null,
		IReadOnlyCollection<CaseState>? states = null,
		IReadOnlyCollection<CaseTransition>? transitions = null,
		CaseReopenWorkflow? reopen = null)
	{
		var initial = initialState ?? new CaseState("submitted", "Submitted");
		return new CaseModuleConfig
		{
			CaseType = caseType,
			DisplayName = displayName,
			TemplateVersion = "v1",
			InitialStateId = initial.Id,
			States = states ?? [initial],
			Transitions = transitions ?? [],
			Reopen = reopen,
		};
	}

	/// <summary>The main states of <see cref="Reopenable"/>.</summary>
	public static IReadOnlyCollection<CaseState> ReopenableStates { get; } =
	[
		new CaseState("submitted", "Submitted"),
		new CaseState("accepted", "Accepted", IsTerminal: true),
		new CaseState("cancelled", "Cancelled", IsTerminal: true),
	];

	/// <summary>The main transitions of <see cref="Reopenable"/>.</summary>
	public static IReadOnlyCollection<CaseTransition> ReopenableTransitions { get; } =
	[
		new CaseTransition("accept", "Accept", "submitted", "accepted"),
		new CaseTransition("cancel", "Cancel", "submitted", "cancelled", ["reason"]),
	];

	/// <summary>
	/// A reopen workflow shaped like CSoC's: accepted and closed-no-change
	/// cases can be reopened, then cancelled or closed with no change, which
	/// publishes no completion event.
	/// </summary>
	public static CaseReopenWorkflow ReopenWorkflow(
		IReadOnlyCollection<string>? fromStateIds = null,
		string reopenedStateId = "reopened",
		IReadOnlyCollection<CaseState>? states = null,
		IReadOnlyCollection<CaseTransition>? transitions = null) =>
		new(
			fromStateIds ?? ["accepted", "closed-no-change"],
			reopenedStateId,
			states ??
			[
				new CaseState("reopened", "Reopened"),
				new CaseState("cancelled-after-reopen", "Cancelled", IsTerminal: true),
				new CaseState("closed-no-change", "Closed with no change", IsTerminal: true, PublishesCompletionEvent: false),
			],
			transitions ??
			[
				new CaseTransition("cancel", "Cancel", "reopened", "cancelled-after-reopen", ["reason"]),
				new CaseTransition("close-no-change", "Close with no change", "reopened", "closed-no-change", ["reason"]),
			]);

	/// <summary>A case type with a main workflow and a reopen workflow.</summary>
	public static CaseModuleConfig Reopenable(
		string caseType = "reopenable",
		string templateVersion = "v1",
		CaseReopenWorkflow? reopen = null,
		CaseSourceSystemWorkflow? sourceSystem = null) =>
		new()
		{
			CaseType = caseType,
			DisplayName = "Reopenable",
			TemplateVersion = templateVersion,
			InitialStateId = "submitted",
			States = ReopenableStates,
			Transitions = ReopenableTransitions,
			Reopen = reopen ?? ReopenWorkflow(),
			SourceSystem = sourceSystem,
		};

	/// <summary>
	/// A source-system workflow shaped like CSoC's, for
	/// <see cref="Reopenable"/>: the source system can accept, cancel or
	/// remove a submission.
	/// </summary>
	public static CaseSourceSystemWorkflow SourceSystemWorkflow(
		IReadOnlyCollection<CaseState>? states = null,
		IReadOnlyCollection<CaseSourceSystemMove>? moves = null) =>
		new(
			states ?? [new CaseState("removed", "Removed", IsTerminal: true, PublishesCompletionEvent: false)],
			moves ??
			[
				new CaseSourceSystemMove("Accepted", ["submitted"], "accepted"),
				new CaseSourceSystemMove("Cancelled", ["submitted"], "cancelled"),
				new CaseSourceSystemMove("Cancelled", ["accepted", "reopened", "closed-no-change"], "cancelled-after-reopen"),
				new CaseSourceSystemMove(
					"Removed",
					["submitted", "accepted", "cancelled", "reopened", "cancelled-after-reopen", "closed-no-change"],
					"removed"),
			]);
}
