using MongoDB.Bson.Serialization.Attributes;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// A possible state of a case. <see cref="IsTerminal"/> marks states from which
/// no further progress is expected (for example "ACCEPTED" or "CANCELLED").
///
/// Embedded verbatim in a frozen <see cref="CaseTemplateSnapshot"/>, so it
/// ignores extra BSON elements: a snapshot persisted under an older template
/// that carried since-removed fields must still deserialise rather than
/// throwing a <see cref="System.FormatException"/> for the whole worklist.
/// </summary>
/// <param name="PublishesCompletionEvent">
/// Whether closing a case into this terminal state publishes its completion
/// event. Defaults to <see langword="true"/>, also when a stored config or
/// snapshot predates the field.
/// </param>
[BsonIgnoreExtraElements]
public sealed record CaseState(
	string Id,
	string DisplayName,
	bool IsTerminal = false,
	[property: BsonDefaultValue(true)] bool PublishesCompletionEvent = true
);
