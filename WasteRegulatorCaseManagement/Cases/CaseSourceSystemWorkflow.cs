using MongoDB.Bson.Serialization.Attributes;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The moves the source system can make when a submission changes there after
/// its case was created. Always read from the live case type, not from a
/// case's <see cref="CaseTemplateSnapshot"/>. A case type without one ignores
/// changes in the source system.
/// </summary>
/// <param name="States">The states only the source system can move a case into.</param>
/// <param name="Moves">What each source system status does to a case, by the state it is in.</param>
[BsonIgnoreExtraElements]
public sealed record CaseSourceSystemWorkflow(
	IReadOnlyCollection<CaseState> States,
	IReadOnlyCollection<CaseSourceSystemMove> Moves
);

/// <summary>
/// Where a case goes when its submission reaches a status in the source
/// system. A case in a state no move lists for that status stays where it is.
/// </summary>
/// <param name="Status">The submission's status in the source system, such as <c>Accepted</c>.</param>
/// <param name="FromStateIds">The states the case can be in.</param>
/// <param name="ToStateId">The state the case moves to.</param>
[BsonIgnoreExtraElements]
public sealed record CaseSourceSystemMove(
	string Status,
	IReadOnlyCollection<string> FromStateIds,
	string ToStateId
);
