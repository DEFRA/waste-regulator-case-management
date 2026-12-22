using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Mongo;
using WasteRegulatorCaseManagement.Cases;
using AwesomeAssertions.Execution;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;
using NUlid;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Real Mongo end-to-end coverage for <see cref="CasePersistence"/>.
/// Uses Ephemeral MongoDB (real <c>mongod</c> on a random port, in a
/// temp data directory, torn down with the fixture) so the BSON
/// serializers registered by <see cref="MongoConventions"/>, the index definitions in
/// <see cref="CasePersistence.DefineIndexes"/>, the projection that
/// strips <see cref="Case.Timeline"/>
/// from <see cref="CasePersistence.QueryAsync"/>, and the
/// optimistic-concurrency path in <see cref="CasePersistence.ReplaceAsync"/>
/// are exercised against the real driver — not faked. None of these
/// were previously covered by a Mongo-driven test (the suite mocked
/// <see cref="ICasePersistence"/> wholesale), which let any
/// regression in BSON conventions, indexes or projections pass CI.
/// </summary>
public sealed class CasePersistenceMongoIntegrationTests : IAsyncDisposable, IDisposable
{
	private static readonly string[] s_expectedFirstPage = ["a", "b"];
	private static readonly string[] s_expectedNewestSubmittedFirst = ["newer", "older"];
	private static readonly string[] s_expectedSecondPage = ["c", "d"];
	private static readonly string[] s_expectedStatusRankAscending =
	[
		"submitted",
		"duly-made",
		"assessment-in-progress",
		"awaiting-decision",
		"queried",
	];
	private static readonly string[] s_expectedStatusRankDescending = ["q", "a", "s-old", "s-new"];
	private static readonly string[] s_expectedOldestFirstFirstPage = ["e", "d"];
	private static readonly string[] s_expectedOldestFirstSecondPage = ["c", "b"];
	private static readonly string[] s_expectedOldestFirstThirdPage = ["a"];
	private static readonly string[] s_expectedOldestOfTheTiedFirst = ["old", "new"];
	private static readonly string[] s_expectedThirdPage = ["e"];
	private static readonly string[] s_expectedTextAscending = ["alpha", "beta", "gamma", "none-old", "empty", "none-new"];
	private static readonly string[] s_expectedTextDescending = ["gamma", "beta", "alpha", "none-old", "empty", "none-new"];
	private static readonly string[] s_expectedOldestSubmittedFirst = ["older", "middle", "newer"];
	private static readonly string[] s_expectedNewestSubmittedFirstOfThree = ["newer", "middle", "older"];

	/// <summary>
	/// Deterministic timestamp seed used for every <see cref="Case"/>
	/// constructed in this fixture. Inlined values were
	/// previously <c>DateTime.UtcNow</c>, which is wallclock-coupled
	/// and obscures which value the contract under test actually
	/// cares about.
	/// </summary>
	private static readonly DateTimeOffset s_seedNow = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

	private readonly MongoIntegrationFixture _fixture;
	private readonly string _databaseName;
	private readonly TestMongoDbClientFactory _clientFactory;
	private readonly CasePersistence _persistence;
	private readonly FakeTimeProvider _time = new(s_seedNow);

	public CasePersistenceMongoIntegrationTests(MongoIntegrationFixture fixture)
	{
		_fixture = fixture;
		// Each test class instance (xUnit creates one per [Fact]) gets a
		// fresh database name so collections / indexes from one test do
		// not leak into another.
		_databaseName = MongoIntegrationFixture.NewDatabaseName("cases");
		_clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
		_persistence = new CasePersistence(
			_clientFactory,
			NullLoggerFactory.Instance,
			new CaseRegistry([
				TestCaseType.Create(
					"test",
					"Test type",
					states: s_expectedStatusRankAscending
						.Select(id => new CaseState(id, id))
						.ToArray()
				),
			])
		, new AuditEventService(_clientFactory, TimeProvider.System));
	}

	/// <summary>
	/// <see cref="MongoClient"/> exposes async DB management
	/// APIs and the test runner already drives every other resource
	/// asynchronously. Prefer the async path; the synchronous
	/// <see cref="Dispose"/> remains as a safety net for the rare
	/// xUnit code path that disposes via the synchronous interface.
	/// </summary>
	public async ValueTask DisposeAsync()
	{
		await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);
	}

	public void Dispose()
	{
		// Drop the per-test database so we don't accumulate state in the
		// pooled mongod across the test session.
		_clientFactory.GetClient().DropDatabase(_databaseName);
	}

	[Fact]
	public async Task Submit_then_get_then_query_round_trips_a_case_through_real_mongo()
	{
		var now = _time.GetUtcNow().UtcDateTime;
		var caseRecord = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = "re-accreditation",
			StateId = "submitted",
			SubmittedAt = now,
			LastModifiedAt = now,
			SubmittedBy = "client-1",
			Timeline = { CreatedEntry(now) },
		};

		await _persistence.CreateAsync(caseRecord, TestContext.Current.CancellationToken);

		var fetched = await _persistence.GetByIdAsync(
			caseRecord.Id,
			TestContext.Current.CancellationToken
		);
		fetched.Should().BeEquivalentTo(
			new
			{
				CaseType = "re-accreditation",
				StateId = "submitted",
				SubmittedBy = "client-1",
				OrgId = "test-org",
			}
		);

		var page = await _persistence.QueryAsync(
			new CaseQuery(),
			TestContext.Current.CancellationToken
		);
		page.Should().BeEquivalentTo(
			new
			{
				TotalCount = 1L,
				Items = new[] { new { caseRecord.Id } },
			}
		);
	}

	[Fact]
	public async Task GetByIdAsync_round_trips_a_snapshot_with_a_reopen_workflow()
	{
		var ct = TestContext.Current.CancellationToken;
		var now = _time.GetUtcNow().UtcDateTime;
		var snapshot = CaseTemplateSnapshot.Capture(TestCaseType.Reopenable());
		var caseRecord = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = "reopenable",
			StateId = "submitted",
			SubmittedAt = now,
			LastModifiedAt = now,
			TemplateSnapshot = snapshot,
			TemplateVersion = snapshot.TemplateVersion,
			Timeline = { CreatedEntry(now) },
		};

		await _persistence.CreateAsync(caseRecord, ct);

		var fetched = await _persistence.GetByIdAsync(caseRecord.Id, ct);
		TestAsserts.NotNull(fetched).TemplateSnapshot.Should().BeEquivalentTo(snapshot);
	}

	[Fact]
	public async Task GetByIdAsync_reads_a_snapshot_state_without_publishesCompletionEvent_as_publishing()
	{
		// A snapshot frozen before states had the field.
		var ct = TestContext.Current.CancellationToken;
		var now = _time.GetUtcNow().UtcDateTime;
		var id = Ulid.NewUlid().ToString();
		await _clientFactory
			.GetCollection<BsonDocument>("cases")
			.InsertOneAsync(
				new BsonDocument
				{
					["_id"] = id,
					["caseType"] = "re-accreditation",
					["stateId"] = "submitted",
					["submittedAt"] = new BsonDateTime(now),
					["lastModifiedAt"] = new BsonDateTime(now),
					["templateVersion"] = "1",
					["version"] = 0,
					["templateSnapshot"] = new BsonDocument
					{
						["templateVersion"] = "1",
						["states"] = new BsonArray
						{
							new BsonDocument { ["_id"] = "submitted", ["displayName"] = "Submitted", ["isTerminal"] = false },
							new BsonDocument { ["_id"] = "approved", ["displayName"] = "Approved", ["isTerminal"] = true },
						},
						["transitions"] = new BsonArray(),
					},
				},
				cancellationToken: ct);

		var fetched = await _persistence.GetByIdAsync(id, ct);

		TestAsserts.NotNull(TestAsserts.NotNull(fetched).TemplateSnapshot).States.Should().BeEquivalentTo(
			[
				new CaseState("submitted", "Submitted", PublishesCompletionEvent: true),
				new CaseState("approved", "Approved", IsTerminal: true, PublishesCompletionEvent: true),
			]);
	}

	[Fact]
	public async Task DefineIndexes_creates_the_documented_indexes_on_startup()
	{
		// Arrange
		var collection = _clientFactory.GetCollection<Case>("cases");

		// Act
		var indexes = await (
			await collection.Indexes.ListAsync(TestContext.Current.CancellationToken)
		).ToListAsync(TestContext.Current.CancellationToken);

		// Assert
		indexes
			.Where(index => index["name"].AsString != "_id_")
			.Select(index => index["key"].AsBsonDocument)
			.Should()
			.BeEquivalentTo(
				[
					new BsonDocument { { "caseType", 1 }, { "submittedAt", -1 } },
					new BsonDocument { { "stateId", 1 }, { "submittedAt", -1 } },
					new BsonDocument { { "submittedAt", -1 } },
					new BsonDocument { { "assignedToId", 1 }, { "submittedAt", -1 } },
					new BsonDocument { { "nation", 1 }, { "submittedAt", -1 } },
					new BsonDocument { { "nation", 1 }, { "orgId", 1 }, { "submittedAt", -1 } },
					new BsonDocument { { "nation", 1 }, { "isTerminal", 1 }, { "submittedAt", -1 } },
					new BsonDocument { { "caseType", 1 }, { "sourceSystemId", 1 } },
				],
				options => options.ComparingByValue<BsonDocument>()
			);
		indexes
			.Single(index => index["name"].AsString == "caseType_1_sourceSystemId_1")["unique"]
			.AsBoolean.Should()
			.BeTrue();
	}

	[Fact]
	public async Task EnsureIndexes_is_idempotent_when_the_indexes_already_match()
	{
		// Arrange
		var freshDb = MongoIntegrationFixture.NewDatabaseName("cases_idempotent");
		var factory = new TestMongoDbClientFactory(_fixture.ConnectionString, freshDb);
		try
		{
			_ = new CasePersistence(factory, NullLoggerFactory.Instance, new CaseRegistry([]), new AuditEventService(factory, TimeProvider.System));

			// Act
			var createAgain = () =>
				new CasePersistence(factory, NullLoggerFactory.Instance, new CaseRegistry([]), new AuditEventService(factory, TimeProvider.System));

			// Assert
			createAgain.Should().NotThrow();
			var indexes = await (
				await factory.GetCollection<Case>("cases").Indexes.ListAsync(TestContext.Current.CancellationToken)
			).ToListAsync(TestContext.Current.CancellationToken);
			indexes.Should().HaveCount(9, "Mongo's _id_ index plus the service's eight");
		}
		finally
		{
			await factory.GetClient().DropDatabaseAsync(freshDb, TestContext.Current.CancellationToken);
		}
	}

	[Fact]
	public async Task Startup_drops_the_old_unique_source_system_id_index()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var freshDb = MongoIntegrationFixture.NewDatabaseName("cases_old_index");
		var factory = new TestMongoDbClientFactory(_fixture.ConnectionString, freshDb);
		var collection = factory.GetCollection<Case>("cases");
		await collection.Indexes.CreateOneAsync(
			new CreateIndexModel<Case>(
				Builders<Case>.IndexKeys.Ascending(w => w.SourceSystemId),
				new CreateIndexOptions { Unique = true }
			),
			cancellationToken: cancellationToken
		);
		try
		{
			var logger = new ListLogger<CasePersistence>();
			var loggerFactory = Substitute.For<ILoggerFactory>();
			loggerFactory.CreateLogger(Arg.Any<string>()).Returns(logger);

			_ = new CasePersistence(factory, loggerFactory, new CaseRegistry([]), new AuditEventService(factory, TimeProvider.System));

			var names = (await (await collection.Indexes.ListAsync(cancellationToken)).ToListAsync(cancellationToken))
				.Select(index => index["name"].AsString);
			using var scope = new AssertionScope();
			names.Should().NotContain("sourceSystemId_1");
			names.Should().Contain("caseType_1_sourceSystemId_1");
			logger.Records.Should().ContainSingle(record => record.Message == "Dropped index sourceSystemId_1 from the cases collection")
				.Which.Properties["IndexName"].Should().Be("sourceSystemId_1");
		}
		finally
		{
			await factory.GetClient().DropDatabaseAsync(freshDb, cancellationToken);
		}
	}

	[Fact]
	public async Task QueryAsync_excludes_the_timeline_at_the_wire_level()
	{
		var now = _time.GetUtcNow().UtcDateTime;
		var caseRecord = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = "re-accreditation",
			StateId = "submitted",
			SubmittedAt = now,
			LastModifiedAt = now,
			Timeline =
			{
				new CaseTimelineEntry
				{
					Action = "submitted",
					ActionDisplayName = "Submitted",
					PerformedAt = now,
					PerformedById = "user-1",
					PerformedByName = "Alice",
				},
			},
		};
		await _clientFactory.GetCollection<Case>("cases").InsertOneAsync(caseRecord, cancellationToken: TestContext.Current.CancellationToken);

		// Sanity: GetByIdAsync still returns the full document.
		var full = await _persistence.GetByIdAsync(
			caseRecord.Id,
			TestContext.Current.CancellationToken
		);
		TestAsserts.NotNull(full).Timeline.Should().ContainSingle();

		// QueryAsync is the projected path; the timeline must be empty.
		var page = await _persistence.QueryAsync(
			new CaseQuery(),
			TestContext.Current.CancellationToken
		);
		page.Items.Should().ContainSingle().Which.Timeline.Should().BeEmpty();
	}

	// ─────────────────────── RA-324 filter + sort (real Mongo) ───────────────────────

	private async Task SeedAsync(
		string orgId,
		string stateId = "submitted",
		int submittedMinutesAgo = 0,
		string? organisationName = null,
		string? assigneeName = null,
		string? assignedToId = null,
		bool isTerminal = false
	)
	{
		var now = _time.GetUtcNow().UtcDateTime;
		var item = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = orgId,
			CaseType = "test",
			StateId = stateId,
			SubmittedAt = now.AddMinutes(-submittedMinutesAgo),
			LastModifiedAt = now,
			AssignedToName = assigneeName,
			DisplayData = organisationName is null
				? []
				: new() { ["organisationName"] = new CaseDisplayField(organisationName, "string") },
			AssignedToId = assignedToId,
			IsTerminal = isTerminal,
		};
		await _clientFactory.GetCollection<Case>("cases").InsertOneAsync(item, cancellationToken: TestContext.Current.CancellationToken);
	}

	private static string[] OrgOrder(CasePage page) =>
		page.Items.Select(i => i.OrgId).ToArray();

	[Theory]
	[InlineData(new[] { CaseAssignedTo.Self }, new[] { "mine" })]
	[InlineData(new[] { CaseAssignedTo.Others }, new[] { "theirs" })]
	[InlineData(new[] { CaseAssignedTo.Nobody }, new[] { "unassigned" })]
	[InlineData(new[] { CaseAssignedTo.Self, CaseAssignedTo.Nobody }, new[] { "mine", "unassigned" })]
	public async Task QueryAsync_filters_by_assignee_relative_to_the_caller(
		CaseAssignedTo[] assignedTo,
		string[] expectedOrgIds
	)
	{
		// Arrange
		var ct = TestContext.Current.CancellationToken;
		await SeedAsync("mine", submittedMinutesAgo: 0, assignedToId: "alice-1");
		await SeedAsync("theirs", submittedMinutesAgo: 10, assignedToId: "bob-2");
		await SeedAsync("unassigned", submittedMinutesAgo: 20);

		// Act
		var page = await _persistence.QueryAsync(
			new CaseQuery(AssignedTo: assignedTo, CallerUserId: "alice-1"),
			ct
		);

		// Assert
		OrgOrder(page).Should().Equal(expectedOrgIds);
	}

	[Fact]
	public async Task QueryAsync_default_sort_is_newest_submitted_first()
	{
		var ct = TestContext.Current.CancellationToken;
		await SeedAsync("older", submittedMinutesAgo: 60);
		await SeedAsync("newer", submittedMinutesAgo: 0);

		var page = await _persistence.QueryAsync(new CaseQuery(), ct);

		OrgOrder(page).Should().Equal(s_expectedNewestSubmittedFirst);
	}

	// Seeds names whose case differs, plus cases with no name and an empty
	// one, which must come last in either direction, oldest submitted first.
	private async Task SeedNamedAsync(Func<string?, (string? Organisation, string? Assignee)> names)
	{
		foreach (var (orgId, name, minutesAgo) in new (string, string?, int)[]
		{
			("beta", "beta", 0),
			("none-old", null, 30),
			("gamma", "Gamma", 0),
			("empty", "", 20),
			("alpha", "ALPHA", 0),
			("none-new", null, 10),
		})
		{
			var (organisation, assignee) = names(name);
			await SeedAsync(orgId, submittedMinutesAgo: minutesAgo, organisationName: organisation, assigneeName: assignee);
		}
	}

	[Theory]
	[InlineData("name", null, false)]
	[InlineData("name", false, false)]
	[InlineData("name", true, true)]
	[InlineData("assignee", null, false)]
	[InlineData("assignee", true, true)]
	public async Task QueryAsync_text_sort_ignores_case_and_puts_missing_values_last(
		string token, bool? descending, bool expectDescending)
	{
		var ct = TestContext.Current.CancellationToken;
		await SeedNamedAsync(name => token == "name" ? (name, null) : (null, name));

		var page = await _persistence.QueryAsync(new CaseQuery(Sort: token, SortDescending: descending), ct);

		using var scope = new AssertionScope();
		OrgOrder(page).Should().Equal(expectDescending ? s_expectedTextDescending : s_expectedTextAscending);
		// The computed sort fields were $unset, so every case deserialised.
		page.TotalCount.Should().Be(6);
	}

	[Theory]
	[InlineData("name", null)]
	[InlineData("name", true)]
	[InlineData("assignee", null)]
	[InlineData("assignee", true)]
	public async Task QueryAsync_text_sort_lists_tied_cases_oldest_submitted_first(string token, bool? descending)
	{
		var ct = TestContext.Current.CancellationToken;
		// Same name in different case, so the key ties and only the
		// submission time separates them.
		var (newOrganisation, newAssignee) = token == "name" ? ("Acme", (string?)null) : (null, "Acme");
		var (oldOrganisation, oldAssignee) = token == "name" ? ("acme", (string?)null) : (null, "acme");
		await SeedAsync("new", submittedMinutesAgo: 0, organisationName: newOrganisation, assigneeName: newAssignee);
		await SeedAsync("old", submittedMinutesAgo: 60, organisationName: oldOrganisation, assigneeName: oldAssignee);

		var page = await _persistence.QueryAsync(new CaseQuery(Sort: token, SortDescending: descending), ct);

		OrgOrder(page).Should().Equal(s_expectedOldestOfTheTiedFirst);
	}

	[Theory]
	[InlineData("name", false)]
	[InlineData("name", true)]
	[InlineData("status", false)]
	[InlineData("status", true)]
	[InlineData("assignee", false)]
	[InlineData("assignee", true)]
	public async Task QueryAsync_lists_tied_cases_newest_submitted_first_only_when_listing_concluded_cases(
		string token, bool descending)
	{
		var ct = TestContext.Current.CancellationToken;
		foreach (var isTerminal in new[] { true, false })
		{
			await SeedAsync("middle", submittedMinutesAgo: 30, isTerminal: isTerminal);
			await SeedAsync("newer", submittedMinutesAgo: 0, isTerminal: isTerminal);
			await SeedAsync("older", submittedMinutesAgo: 60, isTerminal: isTerminal);
		}

		var concluded = await _persistence.QueryAsync(
			new CaseQuery(Sort: token, SortDescending: descending, IsTerminal: true), ct);
		var open = await _persistence.QueryAsync(
			new CaseQuery(Sort: token, SortDescending: descending, IsTerminal: false), ct);

		using var scope = new AssertionScope();
		OrgOrder(concluded).Should().Equal(s_expectedNewestSubmittedFirstOfThree);
		OrgOrder(open).Should().Equal(s_expectedOldestSubmittedFirst);
	}

	[Fact]
	public async Task QueryAsync_sort_name_ignores_the_assignee()
	{
		var ct = TestContext.Current.CancellationToken;
		await SeedAsync("b", organisationName: "B", assigneeName: "A");
		await SeedAsync("a", organisationName: "A", assigneeName: "B");

		var page = await _persistence.QueryAsync(new CaseQuery(Sort: "name"), ct);

		OrgOrder(page).Should().Equal(s_expectedFirstPage);
	}

	[Theory]
	[InlineData(null, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public async Task QueryAsync_sort_date_orders_by_submitted_at(bool? descending, bool expectOldestFirst)
	{
		var ct = TestContext.Current.CancellationToken;
		await SeedAsync("middle", submittedMinutesAgo: 30);
		await SeedAsync("newer", submittedMinutesAgo: 0);
		await SeedAsync("older", submittedMinutesAgo: 60);

		var page = await _persistence.QueryAsync(new CaseQuery(Sort: "date", SortDescending: descending), ct);

		using var scope = new AssertionScope();
		OrgOrder(page).Should().Equal(expectOldestFirst ? s_expectedOldestSubmittedFirst : s_expectedNewestSubmittedFirstOfThree);
		page.Items.Should().OnlyContain(item => item.Timeline.Count == 0);
	}

	[Fact]
	public async Task QueryAsync_sort_name_paginates_and_reports_full_total()
	{
		var ct = TestContext.Current.CancellationToken;
		await SeedAsync("c", organisationName: "c");
		await SeedAsync("e", organisationName: "e");
		await SeedAsync("a", organisationName: "a");
		await SeedAsync("d", organisationName: "d");
		await SeedAsync("b", organisationName: "b");

		var page1 = await _persistence.QueryAsync(new CaseQuery(Sort: "name", Page: 1, PageSize: 2), ct);
		var page2 = await _persistence.QueryAsync(new CaseQuery(Sort: "name", Page: 2, PageSize: 2), ct);
		var page3 = await _persistence.QueryAsync(new CaseQuery(Sort: "name", Page: 3, PageSize: 2), ct);

		using var scope = new AssertionScope();
		OrgOrder(page1).Should().Equal(s_expectedFirstPage);
		OrgOrder(page2).Should().Equal(s_expectedSecondPage);
		OrgOrder(page3).Should().Equal(s_expectedThirdPage);
		page3.Should().BeEquivalentTo(new { TotalCount = 5L, Page = 3, PageSize = 2 });
	}

	[Fact]
	public async Task QueryAsync_sort_status_orders_by_workflow_rank()
	{
		var ct = TestContext.Current.CancellationToken;
		// Seeded out of workflow order. All non-terminal, but since RA-313 that
		// is incidental — a bare query no longer filters terminal states out.
		await SeedAsync("q", stateId: "queried");
		await SeedAsync("aw", stateId: "awaiting-decision");
		await SeedAsync("s", stateId: "submitted");
		await SeedAsync("a", stateId: "assessment-in-progress");
		await SeedAsync("d", stateId: "duly-made");

		var page = await _persistence.QueryAsync(new CaseQuery(Sort: "status"), ct);

		page.Items.Select(i => i.StateId).Should().Equal(s_expectedStatusRankAscending);
	}

	[Fact]
	public async Task QueryAsync_sort_status_descending_reverses_rank_with_submitted_tiebreak()
	{
		var ct = TestContext.Current.CancellationToken;
		// Two items share the 'submitted' rank so the oldest-submitted tiebreak
		// is exercised end-to-end, not just at the BSON level: descending
		// reverses the rank but not the tiebreak.
		await SeedAsync("q", stateId: "queried");
		await SeedAsync("a", stateId: "assessment-in-progress");
		await SeedAsync("s-old", stateId: "submitted", submittedMinutesAgo: 60);
		await SeedAsync("s-new", stateId: "submitted", submittedMinutesAgo: 0);

		var page = await _persistence.QueryAsync(
			new CaseQuery(Sort: "status", SortDescending: true),
			ct
		);

		// Descending workflow rank: queried(4), assessment-in-progress(2), then
		// the two submitted(0) items broken oldest-first by the tiebreak.
		OrgOrder(page).Should().Equal(s_expectedStatusRankDescending);
	}

	[Fact]
	public async Task QueryAsync_sorted_path_paginates_and_reports_full_total()
	{
		var ct = TestContext.Current.CancellationToken;
		// Five items, page size 2, all sharing a status rank so the
		// oldest-submitted tiebreak fixes the order: exercises the aggregation
		// $sort → $unset → $skip → $limit across more than one page and checks
		// TotalCount reflects the full filtered count, not the page size — so a
		// swapped $sort/$limit order or off-by-one $skip cannot stay green.
		await SeedAsync("e", submittedMinutesAgo: 4);
		await SeedAsync("a", submittedMinutesAgo: 0);
		await SeedAsync("d", submittedMinutesAgo: 3);
		await SeedAsync("b", submittedMinutesAgo: 1);
		await SeedAsync("c", submittedMinutesAgo: 2);

		var page1 = await _persistence.QueryAsync(
			new CaseQuery(Sort: "status", Page: 1, PageSize: 2),
			ct
		);
		var page2 = await _persistence.QueryAsync(
			new CaseQuery(Sort: "status", Page: 2, PageSize: 2),
			ct
		);
		var page3 = await _persistence.QueryAsync(
			new CaseQuery(Sort: "status", Page: 3, PageSize: 2),
			ct
		);

		using var scope = new AssertionScope();
		OrgOrder(page1).Should().Equal(s_expectedOldestFirstFirstPage);
		OrgOrder(page2).Should().Equal(s_expectedOldestFirstSecondPage);
		OrgOrder(page3).Should().Equal(s_expectedOldestFirstThirdPage);
		page1.Should().BeEquivalentTo(new { TotalCount = 5L, PageSize = 2 });
		page2.Should().BeEquivalentTo(new { TotalCount = 5L, Page = 2 });
	}

	[Fact]
	public async Task QueryAsync_sorted_path_still_strips_the_timeline()
	{
		var ct = TestContext.Current.CancellationToken;
		var now = _time.GetUtcNow().UtcDateTime;
		var item = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "Acme",
			CaseType = "test",
			StateId = "submitted",
			SubmittedAt = now,
			LastModifiedAt = now,
			Timeline =
			{
				new CaseTimelineEntry
				{
					Action = "submitted",
					ActionDisplayName = "Submitted",
					PerformedAt = now,
					PerformedById = "u",
					PerformedByName = "U",
				},
			},
		};
		await _clientFactory.GetCollection<Case>("cases").InsertOneAsync(item, cancellationToken: ct);

		var page = await _persistence.QueryAsync(new CaseQuery(Sort: "status"), ct);

		var got = page.Items.Should().ContainSingle().Subject;
		using var scope = new AssertionScope();
		// Projection preserved on the aggregation path, and the computed sort
		// fields were $unset so the document still deserialises cleanly.
		got.Timeline.Should().BeEmpty();
		got.OrgId.Should().Be("Acme");
	}

	[Fact]
	public async Task QueryAsync_sort_status_succeeds_when_no_case_types_are_registered()
	{
		var ct = TestContext.Current.CancellationToken;
		var persistence = new CasePersistence(
			_clientFactory,
			NullLoggerFactory.Instance,
			new CaseRegistry([])
		, new AuditEventService(_clientFactory, TimeProvider.System));
		await SeedAsync("only", stateId: "submitted");

		var page = await persistence.QueryAsync(new CaseQuery(Sort: "status"), ct);

		page.Items.Should().ContainSingle().Which.OrgId.Should().Be("only");
	}

	// RA-412 (self-review): a real-Mongo round trip for the applicant-type
	// filter, specifically to prove the "absent field means Reprocessor"
	// semantics that a render-only test (CasePersistenceBuildFilterTests)
	// cannot — $regex/$not behaviour against a genuinely missing field is
	// exactly what the original version of this filter got wrong.

	[Fact]
	public async Task ReplaceAsync_that_loses_a_version_race_records_no_audit_event()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		var now = _time.GetUtcNow().UtcDateTime;
		var caseRecord = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = "test",
			StateId = "submitted",
			SubmittedAt = now,
			LastModifiedAt = now,
			Timeline = { CreatedEntry(now) },
		};
		await _persistence.CreateAsync(caseRecord, cancellationToken);
		var stale = await _persistence.GetByIdAsync(caseRecord.Id, cancellationToken);
		var fresh = await _persistence.GetByIdAsync(caseRecord.Id, cancellationToken);
		ArgumentNullException.ThrowIfNull(fresh);
		ArgumentNullException.ThrowIfNull(stale);
		fresh.Timeline.Add(NoteEntry(now));
		await _persistence.ReplaceAsync(fresh, cancellationToken: cancellationToken);
		stale.Timeline.Add(NoteEntry(now));

		// Act
		var act = () => _persistence.ReplaceAsync(stale, cancellationToken: cancellationToken);
		await act.Should().ThrowExactlyAsync<CaseConcurrencyException>();

		// Assert
		var auditEvents = await _clientFactory
			.GetCollection<AuditEvent>("auditEvents")
			.Find(FilterDefinition<AuditEvent>.Empty)
			.SortBy(e => e.Sequence)
			.ToListAsync(cancellationToken);
		auditEvents.Select(e => e.Operation).Should().Equal("insert", "update");
		auditEvents.Select(e => e.Version).Should().Equal(0, 1);
	}

	private static CaseTimelineEntry CreatedEntry(DateTime now) =>
		new()
		{
			Action = "case-created",
			ActionDisplayName = "Case created",
			PerformedAt = now,
			PerformedById = "service:client-1",
		};

	private static CaseTimelineEntry NoteEntry(DateTime now) =>
		new()
		{
			Action = "note-added",
			ActionDisplayName = "Note added",
			PerformedAt = now,
			PerformedById = "alice-1",
		};

	[Fact]
	public async Task ReplaceAsync_throws_concurrency_exception_when_version_does_not_match()
	{
		var now = _time.GetUtcNow().UtcDateTime;
		var caseRecord = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = "re-accreditation",
			StateId = "submitted",
			SubmittedAt = now,
			LastModifiedAt = now,
			Timeline = { CreatedEntry(now) },
		};
		await _persistence.CreateAsync(caseRecord, TestContext.Current.CancellationToken);

		// Simulate two readers racing: load the doc twice, persist one,
		// then try to persist the stale copy. The stale copy's version
		// matches what the document had at read time but no longer
		// matches what is on disk, so the filter should not match and
		// ReplaceAsync should throw.
		var stale = await _persistence.GetByIdAsync(
			caseRecord.Id,
			TestContext.Current.CancellationToken
		);
		var fresh = await _persistence.GetByIdAsync(
			caseRecord.Id,
			TestContext.Current.CancellationToken
		);

		ArgumentNullException.ThrowIfNull(fresh);
		ArgumentNullException.ThrowIfNull(stale);
		fresh.StateId = "in-progress";
		await _persistence.ReplaceAsync(fresh, cancellationToken: TestContext.Current.CancellationToken);

		stale.StateId = "approved";
		var act = () => _persistence.ReplaceAsync(stale, cancellationToken: TestContext.Current.CancellationToken);
		var ex = (await act.Should().ThrowExactlyAsync<CaseConcurrencyException>()).Which;
		ex.CaseId.Should().Be(caseRecord.Id);

		// The in-memory version on the failed attempt must roll back so
		// a caller-side retry does not double-increment.
		stale.Version.Should().Be(0);

		// The on-disk document is the winner's value, not the loser's.
		var final = await _persistence.GetByIdAsync(
			caseRecord.Id,
			TestContext.Current.CancellationToken
		);
		ArgumentNullException.ThrowIfNull(final);
		final.StateId.Should().Be("in-progress");
	}

	// ------------------- RA-342 legacy snapshot tolerance -------------------

	/// <summary>
	/// RA-342: a case whose frozen <c>templateSnapshot</c> was persisted
	/// under an older template carries a since-removed <c>requiredRoles</c>
	/// element on a transition (role tiering was dropped in RA-323). Before the
	/// fix, the default <c>BsonClassMapSerializer</c> rejected that unknown
	/// element with a <see cref="FormatException"/>, failing the whole worklist
	/// batch with a 500. Both the projected worklist query and the single-item
	/// fetch must now silently ignore the stray elements and return the item.
	///
	/// The raw BSON is inserted directly (bypassing the typed serializer) so
	/// the stray elements land exactly as a legacy document holds them. Stray
	/// elements are seeded on every annotated snapshot type — the transition
	/// (the class in the reported stack trace), a state, a task and the
	/// snapshot root — so this single case exercises all four
	/// <c>[BsonIgnoreExtraElements]</c> annotations at once: if any were
	/// missing, deserialization would still throw.
	/// </summary>
	[Fact]
	public async Task QueryAsync_and_GetById_tolerate_a_legacy_snapshot_with_removed_fields()
	{
		var ct = TestContext.Current.CancellationToken;
		var now = _time.GetUtcNow().UtcDateTime;
		var id = Ulid.NewUlid().ToString();

		// Camel-cased element names to match the CamelCaseElementNameConvention
		// the production serializers register (MongoConversions).
		var legacyDoc = new BsonDocument
		{
			["_id"] = id.ToString(),
			["caseType"] = "re-accreditation",
			["stateId"] = "submitted",
			["submittedAt"] = new BsonDateTime(now),
			["lastModifiedAt"] = new BsonDateTime(now),
			["templateVersion"] = "1",
			["version"] = 0,
			["templateSnapshot"] = new BsonDocument
			{
				["templateVersion"] = "1",
				// Snapshot-root stray element (CaseTemplateSnapshot).
				["retiredSnapshotField"] = "legacy",
				["states"] = new BsonArray
				{
                    // CaseState.Id maps to the "_id" element
                    // (default NamedIdMemberConvention), not "id".
                    new BsonDocument
					{
						["_id"] = "submitted",
						["displayName"] = "Submitted",
						["isTerminal"] = false,
                        // State stray element (CaseState).
                        ["colour"] = "amber",
					},
					new BsonDocument
					{
						["_id"] = "approved",
						["displayName"] = "Approved",
						["isTerminal"] = true,
					},
				},
				["transitions"] = new BsonArray
				{
					new BsonDocument
					{
						["actionId"] = "approve",
						["displayName"] = "Approve",
						["fromStateId"] = "submitted",
						["toStateId"] = "approved",
						["requiresAllTasksComplete"] = true,
                        // The exact element from the reported stack trace: an
                        // array of role names on a transition (CaseTransition).
                        ["requiredRoles"] = new BsonArray
						{
							"regulator-admin",
							"regulator-approver",
						},
					},
				},
				// RA-410: tasksByState itself is now a retired, whole-sale-ignored
				// element on the snapshot root — the task framework (and the type
				// that modelled a single task) is gone entirely, not just one of
				// its fields. A snapshot frozen before RA-410 still carries this
				// sub-document, and it must keep deserialising rather than
				// taking the whole worklist batch down with it.
				["tasksByState"] = new BsonDocument
				{
					["submitted"] = new BsonArray
					{
						new BsonDocument
						{
							["_id"] = "task-one",
							["displayName"] = "Task One",
							["mandatory"] = true,
						},
					},
				},
			},
		};

		// Insert the raw document so the stray elements are stored verbatim,
		// exactly as a legacy case holds them.
		await _clientFactory
			.GetCollection<BsonDocument>("cases")
			.InsertOneAsync(legacyDoc, cancellationToken: ct);

		// Projected worklist path (CasePersistence.QueryAsync) — the code
		// path in the reported 500. Must not throw and must return the item.
		var page = await _persistence.QueryAsync(new CaseQuery(), ct);
		// Everything else deserialized normally, the stray fields simply ignored.
		page.Items.Should().BeEquivalentTo(
			[
				new
				{
					Id = id,
					TemplateSnapshot = new
					{
						Transitions = new[] { new { ActionId = "approve", FromStateId = "submitted" } },
					},
				},
			]
		);

		// Single-item fetch path (CasePersistence.GetByIdAsync) must be
		// equally tolerant.
		var fetched = await _persistence.GetByIdAsync(id, ct);
		ArgumentNullException.ThrowIfNull(fetched);
		fetched.Id.Should().Be(id);
		ArgumentNullException.ThrowIfNull(fetched.TemplateSnapshot);
		fetched.TemplateSnapshot.States.Should().ContainSingle(s => s.Id == "submitted")
			.Which.DisplayName.Should().Be("Submitted");
		fetched.TemplateSnapshot.Reopen.Should().BeNull();
	}
}
