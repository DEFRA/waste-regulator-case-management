using MongoDB.Bson.Serialization.Attributes;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The moves the source system can make when a submission changes there after
/// its case was created. Always read from the live case type, not from a
/// case's <see cref="CaseTemplateSnapshot"/>. A case type without one ignores
/// changes in the source system.
/// </summary>
/// <param name="States">The states only the source system can move a case into, such as <c>REMOVED</c>. A case in one is hidden from caseworkers.</param>
/// <param name="Moves">What each new submission state does to a case, by the state the case is in.</param>
[BsonIgnoreExtraElements]
public sealed record CaseSourceSystemWorkflow(
	IReadOnlyCollection<CaseState> States,
	IReadOnlyCollection<CaseSourceSystemMove> Moves
);

/// <summary>
/// Where a case goes when its submission reaches a state in the source
/// system. A case in a state no move lists for it stays where it is.
/// </summary>
/// <param name="SubmissionState">The submission's new state, as one of the case type's own states rather than the source system's status, such as <c>ACCEPTED</c>. The case can move to a different one.</param>
/// <param name="FromStateIds">The states the case can be in.</param>
/// <param name="ToStateId">The state the case moves to.</param>
[BsonIgnoreExtraElements]
public sealed record CaseSourceSystemMove(
	string SubmissionState,
	IReadOnlyCollection<string> FromStateIds,
	string ToStateId
);
