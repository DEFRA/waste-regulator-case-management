using MongoDB.Bson;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Translates the <c>?sort=</c> / <c>?dir=</c> query params into the MongoDB
/// stages that reorder the case list (RA-324). Kept as a pure,
/// side-effect-free helper so the stages can be unit-tested without a
/// database.
///
/// <para>
/// <b>Status</b> cannot be expressed as a plain field sort: it sorts by
/// workflow progression, not alphabetically, so state ids are mapped to a rank
/// via <c>$switch</c>.
/// </para>
/// <para>
/// <b>Name</b> and <b>assignee</b> sort on keys stored with the case that
/// ignore case and accents (see <see cref="CaseSortKey"/>). Cases that have no
/// value come last in either direction, so both still need computed fields.
/// </para>
/// <para>
/// <b>Date</b> is a plain sort on <c>submittedAt</c> and needs no computed
/// field, so it can run as a plain find that uses the submitted indexes.
/// </para>
/// <para>
/// Every other sort breaks ties by submission time, whatever the direction:
/// newest first when listing only concluded cases, otherwise oldest first.
/// Closing a case unassigns it, so <b>assignee</b> first breaks ties by the
/// name of who closed the case, in the same direction as the assignee, with
/// cases that have none last.
/// </para>
/// </summary>
internal static class CaseSort
{
	internal const string StatusToken = "status";
	internal const string NameToken = "name";
	internal const string DateToken = "date";
	internal const string AssigneeToken = "assignee";

	internal const string AscendingDirection = "asc";
	internal const string DescendingDirection = "desc";

	/// <summary>Every value <c>?sort=</c> accepts, ignoring case.</summary>
	internal static readonly IReadOnlyList<string> Tokens =
		[NameToken, DateToken, StatusToken, AssigneeToken];

	/// <summary>Every value <c>?dir=</c> accepts, ignoring case.</summary>
	internal static readonly IReadOnlyList<string> Directions =
		[AscendingDirection, DescendingDirection];

	// The stored fields the text sorts read.
	internal const string OrganisationNamePath = "displayData.organisationName.value";
	internal const string AssigneeNamePath = "assignedToName";
	internal const string ClosedByNamePath = "closedByName";

	// The keys stored from those fields (see CaseSortKey).
	internal const string OrganisationNameKeyPath = "organisationNameSortKey";
	internal const string AssigneeNameKeyPath = "assignedToNameSortKey";
	internal const string ClosedByNameKeyPath = "closedByNameSortKey";

	// Computed fields injected by an $addFields stage, removed ($unset)
	// before the aggregation result is deserialised to Case.
	internal const string RankField = "_sortRank";
	internal const string TextKeyField = "_sortKey";
	internal const string MissingField = "_sortMissing";
	internal const string TieKeyField = "_sortTieKey";
	internal const string TieMissingField = "_sortTieMissing";

	/// <summary>Every computed field name this helper can inject; always $unset before deserialising.</summary>
	internal static readonly IReadOnlyList<string> ComputedFields =
		[RankField, TextKeyField, MissingField, TieKeyField, TieMissingField];

	/// <summary>The trimmed, lower-cased token, or <c>null</c> when blank.</summary>
	internal static string? Normalise(string? value) =>
		string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

	/// <summary>Whether <paramref name="sortToken"/> is blank or one of <see cref="Tokens"/>.</summary>
	internal static bool IsValidToken(string? sortToken) =>
		Normalise(sortToken) is not { } token || Tokens.Contains(token);

	/// <summary>Whether <paramref name="dir"/> is blank or one of <see cref="Directions"/>.</summary>
	internal static bool IsValidDirection(string? dir) =>
		Normalise(dir) is not { } direction || Directions.Contains(direction);

	/// <summary>
	/// <c>desc</c> → <c>true</c>, <c>asc</c> → <c>false</c>, blank or anything
	/// else → <c>null</c>, so the sort applies its own default direction.
	/// </summary>
	internal static bool? Descending(string? dir) =>
		Normalise(dir) switch
		{
			DescendingDirection => true,
			AscendingDirection => false,
			_ => null,
		};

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
	/// regress. A <c>null</c> <c>$addFields</c> means the <c>$sort</c> reads
	/// only stored fields. <paramref name="descendingOverride"/> is the optional
	/// <c>?dir=</c> value; when <c>null</c> each column applies its natural
	/// default direction: ascending for name, status and assignee, newest
	/// first for date. Ties under every sort but date are broken by submission
	/// time, whatever the direction: newest first when
	/// <paramref name="newestTiesFirst"/>, otherwise oldest first. Assignee
	/// breaks them by who closed the case before that, in the direction of the
	/// sort.
	/// </summary>
	internal static (BsonDocument? AddFields, BsonDocument Sort)? BuildStages(
		string? sortToken,
		bool? descendingOverride,
		IReadOnlyDictionary<string, int> statusRank,
		bool newestTiesFirst = false)
	{
		ArgumentNullException.ThrowIfNull(statusRank);

		return Normalise(sortToken) switch
		{
			StatusToken => BuildStatusStages(descendingOverride, statusRank, newestTiesFirst),
			NameToken => BuildTextStages(OrganisationNameKeyPath, OrganisationNamePath, descendingOverride, newestTiesFirst),
			AssigneeToken => BuildAssigneeStages(descendingOverride, newestTiesFirst),
			DateToken => BuildDateStages(descendingOverride),
			_ => null
		};
	}

	private static (BsonDocument?, BsonDocument) BuildDateStages(bool? descendingOverride)
	{
		// Default = newest first, matching the unsorted list.
		var dir = descendingOverride == false ? 1 : -1;
		var sort = new BsonDocument
		{
			{ "submittedAt", dir },
			{ "_id", 1 }
		};
		return (null, sort);
	}

	private static (BsonDocument?, BsonDocument) BuildTextStages(
		string keyPath, string path, bool? descendingOverride, bool newestTiesFirst)
	{
		// Default = A to Z.
		var dir = descendingOverride == true ? -1 : 1;
		var addFields = TextKeyFields(keyPath, path, TextKeyField, MissingField);
		var sort = new BsonDocument { { MissingField, 1 } }.AddRange(StableSort(TextKeyField, dir, newestTiesFirst));
		return (addFields, sort);
	}

	private static (BsonDocument?, BsonDocument) BuildAssigneeStages(bool? descendingOverride, bool newestTiesFirst)
	{
		// Default = A to Z. The closed-by tie-break follows the same direction.
		var dir = descendingOverride == true ? -1 : 1;
		var addFields = TextKeyFields(AssigneeNameKeyPath, AssigneeNamePath, TextKeyField, MissingField)
			.AddRange(TextKeyFields(ClosedByNameKeyPath, ClosedByNamePath, TieKeyField, TieMissingField));
		var sort = new BsonDocument
		{
			{ MissingField, 1 },
			{ TextKeyField, dir },
			{ TieMissingField, 1 }
		}.AddRange(StableSort(TieKeyField, dir, newestTiesFirst));
		return (addFields, sort);
	}

	/// <summary>
	/// The computed fields a sort on a name reads: its key in
	/// <paramref name="keyField"/>, and 1 in <paramref name="missingField"/>
	/// when there is no name, otherwise 0.
	/// </summary>
	private static BsonDocument TextKeyFields(string keyPath, string path, string keyField, string missingField)
	{
		// A case written before the keys were stored has none until the
		// backfill reaches it, so it sorts on the lower-cased name meanwhile.
		// $toLower of a missing value is "", so a case with no name ends up
		// with "" either way and is flagged 1 to sort last in both directions.
		var key = new BsonDocument("$ifNull", new BsonArray
		{
			"$" + keyPath,
			new BsonDocument("$toLower", "$" + path)
		});
		return new BsonDocument
		{
			{
				missingField,
				new BsonDocument("$cond", new BsonArray
				{
					new BsonDocument("$eq", new BsonArray { key, "" }),
					1,
					0
				})
			},
			{ keyField, key }
		};
	}

	private static (BsonDocument?, BsonDocument) BuildStatusStages(
		bool? descendingOverride, IReadOnlyDictionary<string, int> statusRank, bool newestTiesFirst)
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
		var sort = StableSort(RankField, dir, newestTiesFirst);
		return (addFields, sort);
	}

	/// <summary>
	/// A sort on <paramref name="primaryField"/> made deterministic by breaking
	/// ties on submission time then <c>_id</c>, so paging is stable. The
	/// tie-break ignores <paramref name="direction"/>: only
	/// <paramref name="newestTiesFirst"/> decides which way it runs.
	/// </summary>
	private static BsonDocument StableSort(string primaryField, int direction, bool newestTiesFirst) => new()
	{
		{ primaryField, direction },
		{ "submittedAt", newestTiesFirst ? -1 : 1 },
		{ "_id", 1 }
	};
}
