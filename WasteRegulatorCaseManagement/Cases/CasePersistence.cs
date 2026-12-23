using System.Diagnostics.CodeAnalysis;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Utils.Mongo;
using MongoDB.Bson;
using MongoDB.Driver;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Persistence for <see cref="Case"/>s. Every case type shares a single
/// envelope and index strategy.
///
/// Every create and replace records an audit event for the case's newest
/// <see cref="Case.Timeline"/> entry in the same transaction, so the
/// audit events hold every committed change and nothing else.
/// </summary>
public interface ICasePersistence
{
	/// <summary>Store a new case.</summary>
	Task CreateAsync(Case caseRecord, CancellationToken cancellationToken = default);

	/// <summary>
	/// The case with this id, or <c>null</c> when there is none or it is hidden:
	/// in one of its type's <see cref="CaseSourceSystemWorkflow.States"/>.
	/// </summary>
	Task<Case?> GetByIdAsync(string id, CancellationToken cancellationToken = default);

	/// <summary>
	/// The submission's case, hidden or not, so that intake never creates a
	/// second one.
	/// </summary>
	Task<Case?> FindBySourceSystemIdAsync(
		string caseType,
		string sourceSystemId,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Return a single page of cases matching <paramref name="query"/>,
	/// most-recently-submitted first, together with the total number of
	/// matches across every page. Hidden cases (see
	/// <see cref="GetByIdAsync"/>) are left out of both.
	///
	/// The per-item <see cref="Case.Timeline"/> is excluded server-side.
	/// The returned <see cref="Case"/> instances therefore
	/// carry an empty <c>Timeline</c> regardless of
	/// what is on disk; callers that need the full timeline must
	/// <see cref="GetByIdAsync"/> the item individually. This keeps the
	/// list path's bandwidth bounded by the document envelope rather
	/// than by accumulated assessor activity.
	/// </summary>
	Task<CasePage> QueryAsync(
		CaseQuery query,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Persist updates made by the engine (state transitions, assignment, timeline entries).
	/// Implementations replace the document in its entirety so callers can
	/// mutate any field on the supplied <see cref="Case"/> before saving.
	/// </summary>
	Task ReplaceAsync(
		Case caseRecord,
		CaseCompletionEnvelopeContent? completionContent = null,
		CancellationToken cancellationToken = default
	);
}

public sealed class CasePersistence
	: MongoService<Case>,
		ICasePersistence
{
	private const string AuditEntity = "case";
	private const string OldSourceSystemIdIndex = "sourceSystemId_1";
	private const int IndexNotFoundCode = 27;
	private const string AuditSchemaVersion = "case.v1.0";

	private readonly CaseRegistry _registry;
	private readonly AuditEventService _auditEvents;
	private readonly MongoTransactions _transactions;

	public CasePersistence(
		IMongoDbClientFactory connectionFactory,
		ILoggerFactory loggerFactory,
		CaseRegistry registry,
		AuditEventService auditEvents
	)
		: base(connectionFactory, "cases", loggerFactory)
	{
		_registry = registry;
		_auditEvents = auditEvents;
		_transactions = new MongoTransactions(Client, Logger);
		DropOldSourceSystemIdIndex();
	}

	/// <summary>
	/// Drops the unique index on the source system id alone, so a source
	/// system id can have a case of each case type. Index setup only
	/// creates indexes, so without this the index would stay. Another
	/// instance starting at the same time may drop it first.
	/// </summary>
	private void DropOldSourceSystemIdIndex()
	{
		var exists = Collection.Indexes.List().ToList().Any(index => index["name"].AsString == OldSourceSystemIdIndex);
		if (!exists) return;
		try
		{
			Collection.Indexes.DropOne(OldSourceSystemIdIndex);
		}
		catch (MongoCommandException ex) when (ex.Code == IndexNotFoundCode)
		{
			return;
		}
		if (Logger.IsEnabled(LogLevel.Information))
		{
			Logger.LogInformation("Dropped index {IndexName} from the cases collection", OldSourceSystemIdIndex);
		}
	}

	[ExcludeFromCodeCoverage]
	public async Task CreateAsync(Case caseRecord, CancellationToken cancellationToken = default)
	{
		await _transactions.Execute(
			async (session, transactionCancellationToken) =>
			{
				await Collection.InsertOneAsync(
					session,
					caseRecord,
					cancellationToken: transactionCancellationToken
				);
				await _auditEvents.RecordEvent(
					session,
					AuditEventFor(caseRecord, AuditEventOperation.Insert, before: null),
					transactionCancellationToken
				);
				return true;
			},
			transactionName: "create case",
			cancellationToken
		);
		Logger.LogInformation(
			"Submitted case {CaseId} of type {CaseTypeId} by {SubmittedBy}",
			caseRecord.Id,
			caseRecord.CaseType,
			caseRecord.SubmittedBy ?? "unknown"
		);
	}

	public async Task<Case?> GetByIdAsync(
		string id,
		CancellationToken cancellationToken = default
	)
	{
		return await Collection
			.Find(Builders<Case>.Filter.Eq(w => w.Id, id) & NotHidden())
			.FirstOrDefaultAsync(cancellationToken);
	}

	public async Task<Case?> FindBySourceSystemIdAsync(
		string caseType,
		string sourceSystemId,
		CancellationToken cancellationToken = default
	)
	{
		return await Collection
			.Find(w => w.CaseType == caseType && w.SourceSystemId == sourceSystemId)
			.FirstOrDefaultAsync(cancellationToken);
	}

	[ExcludeFromCodeCoverage]
	public async Task<CasePage> QueryAsync(
		CaseQuery query,
		CancellationToken cancellationToken = default
	)
	{
		ArgumentNullException.ThrowIfNull(query);

		var filter = BuildFilter(query) & NotHidden();

		var totalCount = await Collection.CountDocumentsAsync(
			filter,
			cancellationToken: cancellationToken
		);

		var page = query.NormalisedPage;
		var pageSize = query.NormalisedPageSize;
		var skip = (page - 1) * pageSize;

		var sortStages = CaseSort.BuildStages(
			query.Sort,
			query.SortDescending,
			CaseSort.StatusRank(_registry),
			newestTiesFirst: query.IsTerminal == true
		);

		List<Case> items;
		if (sortStages is not { AddFields: not null })
		{
			// Find path, for the default order and any sort on stored fields
			// only, so the submitted indexes serve it. The default is newest
			// submitted first. The per-item Timeline is projected away: the
			// list endpoint never renders it and it dominates document size on
			// chatty items.
			var projection = Builders<Case>.Projection.Exclude(w => w.Timeline);
			SortDefinition<Case> sort = sortStages is { Sort: var fieldSort }
				? fieldSort
				: Builders<Case>.Sort.Descending(w => w.SubmittedAt);

			items = await Collection
				.Find(filter)
				.Project<Case>(projection)
				.Sort(sort)
				.Skip(skip)
				.Limit(pageSize)
				.ToListAsync(cancellationToken);
		}
		else
		{
			// Computed sort (status, name, assignee): the key can't be
			// expressed as a plain field sort, so an aggregation computes it.
			// Two $unset stages:
			// the first drops the Timeline (the same one the default projection
			// excludes) BEFORE the in-memory $sort so the sort buffers slim
			// documents; the second drops the computed sort field AFTER the
			// $sort that reads it.
			var (addFields, sort) = sortStages.Value;
			var serializer =
				MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry.GetSerializer<Case>();
			var matchDoc = filter.Render(
				new RenderArgs<Case>(
					serializer,
					MongoDB.Bson.Serialization.BsonSerializer.SerializerRegistry
				)
			);

			var stages = new List<BsonDocument>
			{
				new("$match", matchDoc),
				new("$unset", "timeline"),
				new("$addFields", addFields),
				new("$sort", sort),
				new("$unset", new BsonArray(CaseSort.ComputedFields)),
				new("$skip", skip),
				new("$limit", pageSize),
			};

			PipelineDefinition<Case, Case> pipeline = stages;
			using var cursor = await Collection.AggregateAsync(
				pipeline,
				cancellationToken: cancellationToken
			);
			items = await cursor.ToListAsync(cancellationToken);
		}

		return new CasePage(items, totalCount, page, pageSize);
	}

	// Leaves out the cases in a state only their type's source system uses, such
	// as REMOVED. Read from the live case types, like the moves into it.
	private FilterDefinition<Case> NotHidden()
	{
		var builder = Builders<Case>.Filter;
		var hidden = new List<FilterDefinition<Case>>();
		foreach (var type in _registry.Types)
		{
			if (type.SourceSystem is { } sourceSystem)
			{
				hidden.Add(builder.Eq(w => w.CaseType, type.CaseType)
					& builder.In(w => w.StateId, sourceSystem.States.Select(s => s.Id)));
			}
		}
		return hidden.Count == 0 ? builder.Empty : builder.Not(builder.Or(hidden));
	}

	internal static FilterDefinition<Case> BuildFilter(CaseQuery query)
	{
		var builder = Builders<Case>.Filter;
		var clauses = new List<FilterDefinition<Case>>();

		if (query.CaseTypes is { Count: > 0 } caseTypes)
		{
			clauses.Add(builder.In(w => w.CaseType, caseTypes));
		}

		if (query.StateIds is { Count: > 0 } stateIds)
		{
			clauses.Add(builder.In(w => w.StateId, stateIds));
		}

		var organisationSearch = query.NormalisedOrganisationSearch;
		if (!string.IsNullOrEmpty(organisationSearch))
		{
			clauses.Add(OrganisationSearchFilter(organisationSearch));
		}
		else
		{
			var search = query.NormalisedSearch;
			if (!string.IsNullOrEmpty(search))
			{
				var escaped = System.Text.RegularExpressions.Regex.Escape(search);
				clauses.Add(builder.Regex("_id", new MongoDB.Bson.BsonRegularExpression($"^{escaped}", "i")));
			}
		}

		if (query.RelevantYear is { } relevantYear)
		{
			clauses.Add(
				builder.Eq(
					"displayData.obligationYear.value",
					relevantYear.ToString(System.Globalization.CultureInfo.InvariantCulture)
				)
			);
		}

		if (query.AssignedTo is { Count: > 0 } assignedTo)
		{
			clauses.Add(builder.Or(assignedTo.Select(a => AssignedToFilter(a, query.CallerUserId))));
		}

		if (query.Nation is { } nation)
		{
			clauses.Add(builder.Eq(w => w.Nation, nation));
		}

		if (query.NormalisedOrgId is { } orgId)
		{
			clauses.Add(builder.Eq(w => w.OrgId, orgId));
		}

		if (query.ProducerTypes is { Count: > 0 } producerTypes)
		{
			clauses.Add(builder.In(w => w.ProducerType, producerTypes));
		}

		if (query.IsTerminal is { } isTerminal)
		{
			clauses.Add(builder.Eq(w => w.IsTerminal, isTerminal));
		}

		// RA-313: there is deliberately NO terminal-state exclusion here. A
		// regulator looking for a decided item should find it where every
		// other item is.

		return clauses.Count == 0 ? builder.Empty : builder.And(clauses);
	}

	private static FilterDefinition<Case> OrganisationSearchFilter(string search)
	{
		var escaped = System.Text.RegularExpressions.Regex.Escape(search);
		var pattern = new MongoDB.Bson.BsonRegularExpression(escaped, "i");
		var builder = Builders<Case>.Filter;
		return builder.Or(
			builder.Regex("displayData.organisationName.value", pattern),
			builder.Regex("displayData.organisationReference.value", pattern)
		);
	}

	private static FilterDefinition<Case> AssignedToFilter(CaseAssignedTo assignedTo, string? callerUserId) =>
		assignedTo switch
		{
			CaseAssignedTo.Self => Builders<Case>.Filter.Eq(w => w.AssignedToId, RequireCaller(callerUserId)),
			CaseAssignedTo.Others => Builders<Case>.Filter.Nin(w => w.AssignedToId, [null, RequireCaller(callerUserId)]),
			CaseAssignedTo.Nobody => Builders<Case>.Filter.Eq(w => w.AssignedToId, null),
			_ => throw new ArgumentOutOfRangeException(nameof(assignedTo), assignedTo, null),
		};

	private static string RequireCaller(string? callerUserId) =>
		callerUserId
		?? throw new InvalidOperationException("Filtering by assignee relative to the caller needs a caller user id.");

	[ExcludeFromCodeCoverage]
	public async Task ReplaceAsync(
		Case caseRecord,
		CaseCompletionEnvelopeContent? completionContent = null,
		CancellationToken cancellationToken = default
	)
	{
		var expectedVersion = caseRecord.Version;
		caseRecord.Version = expectedVersion + 1;

		try
		{
			await _transactions.Execute(
				async (session, transactionCancellationToken) =>
				{
					var before =
						await Collection.FindOneAndReplaceAsync(
							session,
							w => w.Id == caseRecord.Id && w.Version == expectedVersion,
							caseRecord,
							new FindOneAndReplaceOptions<Case> { ReturnDocument = ReturnDocument.Before },
							transactionCancellationToken
						) ?? throw new CaseConcurrencyException(caseRecord.Id, expectedVersion);
					await _auditEvents.RecordEvent(
						session,
						AuditEventFor(
							caseRecord,
							AuditEventOperation.Update,
							AuditDocument(before),
							completionContent
						),
						transactionCancellationToken
					);
					return true;
				},
				transactionName: "replace case",
				cancellationToken
			);
		}
		catch (CaseConcurrencyException)
		{
			// Roll the in-memory version back so a caller that catches and
			// retries does not double-increment.
			caseRecord.Version = expectedVersion;
			throw;
		}

		Logger.LogInformation(
			"Updated case {CaseId} of type {CaseTypeId} now in state {CaseState} (version {Version})",
			caseRecord.Id,
			caseRecord.CaseType,
			caseRecord.StateId,
			caseRecord.Version
		);
	}

	private static AuditEventRequest AuditEventFor(
		Case caseRecord,
		AuditEventOperation operation,
		BsonDocument? before,
		CaseCompletionEnvelopeContent? completionContent = null
	)
	{
		var entry =
			caseRecord.Timeline.LastOrDefault()
			?? throw new InvalidOperationException(
				$"Case {caseRecord.Id} has no timeline entry to record as an audit event."
			);
		return new AuditEventRequest(
			Actor: AuditActor(entry.PerformedById),
			Entity: AuditEntity,
			Operation: operation,
			EventType: entry.Action,
			EntityId: $"case_{caseRecord.Id}",
			Version: caseRecord.Version,
			Before: before,
			After: AuditDocument(caseRecord),
			SchemaVersion: AuditSchemaVersion,
			OccurredAt: entry.PerformedAt,
			CompletionContent: completionContent
		);
	}

	// The sort keys only repeat the names, so audit events leave them out.
	private static BsonDocument AuditDocument(Case caseRecord)
	{
		var document = caseRecord.ToBsonDocument();
		document.Remove(CaseSort.OrganisationNameKeyPath);
		document.Remove(CaseSort.AssigneeNameKeyPath);
		document.Remove(CaseSort.ClosedByNameKeyPath);
		return document;
	}

	private static string AuditActor(string? performedById) =>
		performedById switch
		{
			null => "system:waste-regulator-case-management",
			_ when performedById.StartsWith("service:", StringComparison.Ordinal) => performedById,
			_ => $"user:{performedById}",
		};

	[ExcludeFromCodeCoverage]
	protected override List<CreateIndexModel<Case>> DefineIndexes(
		IndexKeysDefinitionBuilder<Case> builder
	)
	{
		var typeAndSubmitted = new CreateIndexModel<Case>(
			builder.Combine(
				builder.Ascending(w => w.CaseType),
				builder.Descending(w => w.SubmittedAt)
			)
		);
		var stateAndSubmitted = new CreateIndexModel<Case>(
			builder.Combine(
				builder.Ascending(w => w.StateId),
				builder.Descending(w => w.SubmittedAt)
			)
		);
		var submittedDescending = new CreateIndexModel<Case>(
			builder.Descending(w => w.SubmittedAt)
		);
		var assigneeAndSubmitted = new CreateIndexModel<Case>(
			builder.Combine(
				builder.Ascending(w => w.AssignedToId),
				builder.Descending(w => w.SubmittedAt)
			)
		);
		// Every caseworker list is scoped to one nation, newest first.
		var nationAndSubmitted = new CreateIndexModel<Case>(
			builder.Combine(builder.Ascending(w => w.Nation), builder.Descending(w => w.SubmittedAt))
		);
		var nationOrgAndSubmitted = new CreateIndexModel<Case>(
			builder.Combine(
				builder.Ascending(w => w.Nation),
				builder.Ascending(w => w.OrgId),
				builder.Descending(w => w.SubmittedAt)
			)
		);
		var nationTerminalAndSubmitted = new CreateIndexModel<Case>(
			builder.Combine(
				builder.Ascending(w => w.Nation),
				builder.Ascending(w => w.IsTerminal),
				builder.Descending(w => w.SubmittedAt)
			)
		);
		// One case per case type and source system submission: backs the
		// idempotent intake lookup and arbitrates concurrent submits of the
		// same reference. The same reference may have a case of another type.
		var typeAndSourceSystemId = new CreateIndexModel<Case>(
			builder.Combine(builder.Ascending(w => w.CaseType), builder.Ascending(w => w.SourceSystemId)),
			new CreateIndexOptions { Unique = true }
		);
		return
		[
			typeAndSubmitted,
			stateAndSubmitted,
			submittedDescending,
			assigneeAndSubmitted,
			nationAndSubmitted,
			nationOrgAndSubmitted,
			nationTerminalAndSubmitted,
			typeAndSourceSystemId,
		];
	}
}
