using MongoDB.Bson;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Translates the <c>?sort=</c> / <c>?dir=</c> query params into the MongoDB
/// aggregation stages that reorder the case list (RA-324). Kept as a
/// pure, side-effect-free helper so the tricky bit — the status workflow
/// ranking — can be unit-tested without a database.
///
/// <para>
/// <b>Status</b> cannot be expressed as a plain field sort: it sorts by
/// workflow progression, not alphabetically, so state ids are mapped to a rank
/// via <c>$switch</c>.
/// </para>
/// </summary>
internal static class CaseSort
{
	internal const string StatusToken = "status";

	internal const string DateSubmittedToken = "datesubmitted";

	internal static bool IsSearchSortToken(string? sortToken) =>
		sortToken?.Trim().ToLowerInvariant() == DateSubmittedToken;

	// Computed fields injected by an $addFields stage, removed ($unset)
	// before the aggregation result is deserialised to Case.
	internal const string RankField = "_sortRank";

	internal const string DateSubmittedSortField = "_sortDateSubmitted";

	/// <summary>Every computed field name this helper can inject; always $unset before deserialising.</summary>
	internal static readonly IReadOnlyList<string> ComputedFields =
		[RankField, DateSubmittedSortField];

	// Rank assigned to any state id the registry does not know about, so
	// unexpected states sort last under a Status sort rather than colliding
	// with rank 0.
	internal const int UnknownStateRank = int.MaxValue;

	/// <summary>
	/// Map each state id to a workflow rank derived from the order states are
	/// declared in on their <see cref="CaseModuleConfig"/>: data-driven from the
	/// registry rather than hardcoded, so a case type's declared state order IS
	/// its sort order. Reopen states come after the main states.
	/// First declaration wins when types share an id, with types taken in
	/// case type order so the ranks do not depend on the order they loaded in.
	/// </summary>
	internal static IReadOnlyDictionary<string, int> StatusRank(CaseRegistry registry)
	{
		ArgumentNullException.ThrowIfNull(registry);

		var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		var next = 0;
		foreach (var type in registry.Types.OrderBy(type => type.CaseType, StringComparer.Ordinal))
		{
			foreach (var state in type.AllStates().Where(state => !rank.ContainsKey(state.Id)))
			{
				rank[state.Id] = next++;
			}
		}
		return rank;
	}

	/// <summary>
	/// Build the <c>$addFields</c> (may be <c>null</c>) and <c>$sort</c> stages
	/// for the requested <c>sort</c> token, or <c>null</c> when the token is
	/// blank or unrecognised — in which case the caller keeps the default
	/// newest-submitted-first Find path, so the default ordering can never
	/// regress. <paramref name="descendingOverride"/> is the optional
	/// <c>?dir=</c> value; when <c>null</c> each column applies its natural
	/// default direction.
	/// </summary>
	internal static (BsonDocument? AddFields, BsonDocument Sort)? BuildStages(
		string? sortToken,
		bool? descendingOverride,
		IReadOnlyDictionary<string, int> statusRank)
	{
		ArgumentNullException.ThrowIfNull(statusRank);

		return sortToken?.Trim().ToLowerInvariant() switch
		{
			StatusToken => BuildStatusStages(descendingOverride, statusRank),
			DateSubmittedToken => BuildDateSubmittedStages(descendingOverride),
			_ => null
		};
	}

	private static (BsonDocument, BsonDocument) BuildDateSubmittedStages(bool? descendingOverride)
	{
		// Default newest declaration date first (matches CSoC search DateSubmitted desc).
		var dir = descendingOverride == false ? 1 : -1;
		var addFields = new BsonDocument(
			DateSubmittedSortField,
			new BsonDocument(
				"$convert",
				new BsonDocument
				{
					{ "input", "$displayData.dateSubmitted.value" },
					{ "to", "date" },
					{ "onError", "$submittedAt" },
					{ "onNull", "$submittedAt" },
				}
			)
		);
		var sort = StableSort(DateSubmittedSortField, dir);
		return (addFields, sort);
	}

	private static (BsonDocument?, BsonDocument) BuildStatusStages(
		bool? descendingOverride, IReadOnlyDictionary<string, int> statusRank)
	{
		// Default = workflow order (ascending rank).
		var dir = descendingOverride == true ? -1 : 1;
		var branches = new BsonArray(statusRank
			.OrderBy(kv => kv.Value)
			.Select(kv => new BsonDocument
			{
				{ "case", new BsonDocument("$eq", new BsonArray { "$stateId", kv.Key }) },
				{ "then", kv.Value }
			}));
		// $switch rejects an empty branches array, so with no registered
		// states every item simply takes the unknown-state rank.
		BsonValue rank = branches.Count == 0
			? UnknownStateRank
			: new BsonDocument("$switch", new BsonDocument
			{
				{ "branches", branches },
				{ "default", UnknownStateRank }
			});
		var addFields = new BsonDocument(RankField, rank);
		var sort = StableSort(RankField, dir);
		return (addFields, sort);
	}

	/// <summary>
	/// A sort on <paramref name="primaryField"/> made deterministic by breaking
	/// ties on newest-submitted then <c>_id</c>, so paging is stable.
	/// </summary>
	private static BsonDocument StableSort(string primaryField, int direction) => new()
	{
		{ primaryField, direction },
		{ "submittedAt", -1 },
		{ "_id", 1 }
	};
}
