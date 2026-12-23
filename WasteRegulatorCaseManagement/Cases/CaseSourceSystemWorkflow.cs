using MongoDB.Bson.Serialization.Attributes;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>What source system changes do to a case; always read from the live case type.</summary>
/// <param name="States">The states only the source system uses, such as <c>REMOVED</c>. They hide the case from caseworkers.</param>
/// <param name="Moves">Where the case goes, by the submission's new state and the case's own.</param>
[BsonIgnoreExtraElements]
public sealed record CaseSourceSystemWorkflow(
	IReadOnlyCollection<CaseState> States,
	IReadOnlyCollection<CaseSourceSystemMove> Moves
);

/// <summary>One move. A case in a state no move lists stays where it is.</summary>
/// <param name="SubmissionState">The submission's new state, as one of the case type's states.</param>
/// <param name="FromStateIds">The states the case can be in.</param>
/// <param name="ToStateId">The state the case moves to.</param>
[BsonIgnoreExtraElements]
public sealed record CaseSourceSystemMove(
	string SubmissionState,
	IReadOnlyCollection<string> FromStateIds,
	string ToStateId
);
