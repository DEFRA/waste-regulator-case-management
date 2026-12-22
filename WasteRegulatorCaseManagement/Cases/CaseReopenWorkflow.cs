using MongoDB.Bson.Serialization.Attributes;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// A case type's reopen workflow, separate from its main workflow: the closed
/// states a case can be reopened from, the open state it moves to, and the
/// states and actions used only by reopened cases. A case type without one
/// can't be reopened.
///
/// Embedded verbatim in a frozen <see cref="CaseTemplateSnapshot"/>, so it
/// ignores extra BSON elements, like <see cref="CaseState"/>.
/// </summary>
/// <param name="FromStateIds">The closed states a case can be reopened from.</param>
/// <param name="ReopenedStateId">The open state a reopened case moves to; one of <paramref name="States"/>.</param>
/// <param name="States">The states used only by reopened cases.</param>
/// <param name="Transitions">The actions a reopened case offers, between <paramref name="States"/>.</param>
[BsonIgnoreExtraElements]
public sealed record CaseReopenWorkflow(
	IReadOnlyCollection<string> FromStateIds,
	string ReopenedStateId,
	IReadOnlyCollection<CaseState> States,
	IReadOnlyCollection<CaseTransition> Transitions
);
