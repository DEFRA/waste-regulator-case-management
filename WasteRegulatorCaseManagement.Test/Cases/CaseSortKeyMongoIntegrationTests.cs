using AwesomeAssertions.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using NSubstitute;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Mongo;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Real Mongo coverage for the sort keys stored on a <see cref="Case"/>:
/// writing them, sorting on them and adding them to existing cases.
/// </summary>
public sealed class CaseSortKeyMongoIntegrationTests : IAsyncDisposable
{
	private static readonly string[] s_alphabetical = ["Adam", "Élodie", "Zoe"];
	private static readonly DateTime s_now = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

	private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("case_sort_keys");
	private readonly TestMongoDbClientFactory _clientFactory;
	private readonly CasePersistence _persistence;
	private readonly CaseSortKeyBackfill _backfill;
	private readonly ListLogger<CaseSortKeyBackfill> _logger = new();
	private readonly string _connectionString;

	public CaseSortKeyMongoIntegrationTests(MongoIntegrationFixture fixture)
	{
		_connectionString = fixture.ConnectionString;
		_clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
		_persistence = new CasePersistence(
			_clientFactory,
			NullLoggerFactory.Instance,
			new CaseRegistry([]),
			new AuditEventService(_clientFactory, TimeProvider.System)
		);
		_backfill = new CaseSortKeyBackfill(_clientFactory, _logger);
	}

	public async ValueTask DisposeAsync()
	{
		await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);
	}

	private IMongoCollection<BsonDocument> RawCases => _clientFactory.GetCollection<BsonDocument>("cases");

	private static Case NewCase(string? name, string? closedByName = null) =>
		new()
		{
			SourceSystemId = Guid.NewGuid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = name ?? closedByName ?? "none",
			CaseType = "test",
			StateId = "submitted",
			SubmittedAt = s_now,
			LastModifiedAt = s_now,
			AssignedToName = name,
			ClosedByName = closedByName,
			DisplayData = name is null ? [] : new() { ["organisationName"] = new CaseDisplayField(name, "string") },
			TemplateSnapshot = CaseTemplateSnapshot.Capture(TestCaseType.Create("test", "Test type")),
			TemplateVersion = "v1",
			Timeline =
			{
				new CaseTimelineEntry
				{
					Action = "submitted",
					ActionDisplayName = "Submitted",
					PerformedAt = s_now,
					PerformedById = "user-1",
					PerformedByName = "Alice",
				},
			},
		};

	// A case as it was stored before the keys existed.
	private static BsonDocument WithoutKeys(Case caseRecord)
	{
		var document = caseRecord.ToBsonDocument();
		document.Remove("organisationNameSortKey");
		document.Remove("assignedToNameSortKey");
		document.Remove("closedByNameSortKey");
		return document;
	}

	private async Task InsertWithoutKeysAsync(params Case[] cases)
	{
		foreach (var caseRecord in cases)
		{
			await RawCases.InsertOneAsync(WithoutKeys(caseRecord), cancellationToken: TestContext.Current.CancellationToken);
		}
	}

	private async Task<(BsonValue Organisation, BsonValue Assignee, BsonValue ClosedBy)> StoredKeysAsync(Case caseRecord)
	{
		var document = await RawCases
			.Find(new BsonDocument("_id", caseRecord.Id))
			.SingleAsync(TestContext.Current.CancellationToken);
		return (document["organisationNameSortKey"], document["assignedToNameSortKey"], document["closedByNameSortKey"]);
	}

	[Theory]
	[InlineData("name")]
	[InlineData("assignee")]
	public async Task Sort_puts_accented_names_in_alphabetical_order(string token)
	{
		var ct = TestContext.Current.CancellationToken;
		foreach (var name in new[] { "Zoe", "Élodie", "Adam" })
		{
			await _persistence.CreateAsync(NewCase(name), ct);
		}

		var ascending = await _persistence.QueryAsync(new CaseQuery(Sort: token), ct);
		var descending = await _persistence.QueryAsync(new CaseQuery(Sort: token, SortDescending: true), ct);

		using var scope = new AssertionScope();
		ascending.Items.Select(c => c.OrgId).Should().Equal(s_alphabetical);
		descending.Items.Select(c => c.OrgId).Should().Equal(s_alphabetical.Reverse());
	}

	[Theory]
	[InlineData(false, new[] { "Mia", "Adam", "Élodie", "Zoe", "none" })]
	[InlineData(true, new[] { "Mia", "Zoe", "Élodie", "Adam", "none" })]
	public async Task Sort_by_assignee_breaks_ties_by_who_closed_the_case_in_the_same_direction(
		bool descending, string[] expectedOrgIds)
	{
		var ct = TestContext.Current.CancellationToken;
		// The open case comes first in the seed so that only the missing
		// closed-by name can put it last.
		await _persistence.CreateAsync(NewCase(null), ct);
		foreach (var closedByName in new[] { "Zoe", "Élodie", "Adam" })
		{
			await _persistence.CreateAsync(NewCase(null, closedByName), ct);
		}
		await _persistence.CreateAsync(NewCase("Mia"), ct);

		var page = await _persistence.QueryAsync(new CaseQuery(Sort: "assignee", SortDescending: descending), ct);

		page.Items.Select(c => c.OrgId).Should().Equal(expectedOrgIds);
	}

	[Fact]
	public async Task Backfill_adds_the_closed_by_key_to_a_case_that_has_the_other_keys()
	{
		var ct = TestContext.Current.CancellationToken;
		var caseRecord = NewCase("Adam", closedByName: "Élodie");
		var document = caseRecord.ToBsonDocument();
		document.Remove("closedByNameSortKey");
		await RawCases.InsertOneAsync(document, cancellationToken: ct);

		var updated = await _backfill.RunAsync(ct);

		using var scope = new AssertionScope();
		updated.Should().Be(1);
		(await StoredKeysAsync(caseRecord)).ClosedBy.Should().Be((BsonValue)"elodie");
	}

	[Fact]
	public async Task Replace_updates_the_stored_key_and_audit_events_leave_the_keys_out()
	{
		var ct = TestContext.Current.CancellationToken;
		var caseRecord = NewCase("Zoe");
		await _persistence.CreateAsync(caseRecord, ct);

		caseRecord.AssignedToName = "Élodie";
		caseRecord.ClosedByName = "Łukasz";
		await _persistence.ReplaceAsync(caseRecord, cancellationToken: ct);

		using var scope = new AssertionScope();
		(await StoredKeysAsync(caseRecord)).Should().Be(((BsonValue)"zoe", (BsonValue)"elodie", (BsonValue)"lukasz"));
		var events = await _clientFactory
			.GetCollection<AuditEvent>("auditEvents")
			.Find(FilterDefinition<AuditEvent>.Empty)
			.ToListAsync(ct);
		events.Should().HaveCount(2);
		events
			.SelectMany(e => new[] { e.Before, e.After })
			.OfType<BsonDocument>()
			.SelectMany(document => document.Names)
			.Should()
			.NotContain(name => name.EndsWith("SortKey"));
	}

	[Fact]
	public async Task Sort_places_cases_without_stored_keys_by_lower_cased_name_and_nameless_ones_last()
	{
		var ct = TestContext.Current.CancellationToken;
		await InsertWithoutKeysAsync(NewCase(null), NewCase("BETA"));
		await _persistence.CreateAsync(NewCase("gamma"), ct);
		await _persistence.CreateAsync(NewCase("Alpha"), ct);

		var page = await _persistence.QueryAsync(new CaseQuery(Sort: "name"), ct);

		page.Items.Select(c => c.OrgId).Should().Equal("Alpha", "BETA", "gamma", "none");
	}

	[Fact]
	public async Task Backfill_stores_the_missing_keys_once_and_changes_nothing_else()
	{
		var ct = TestContext.Current.CancellationToken;
		var named = NewCase("Élodie", closedByName: "Łukasz");
		var nameless = NewCase(null);
		await InsertWithoutKeysAsync(named, nameless);
		await _persistence.CreateAsync(NewCase("Adam"), ct);

		var first = await _backfill.RunAsync(ct);
		var second = await _backfill.RunAsync(ct);

		using var scope = new AssertionScope();
		first.Should().Be(2);
		second.Should().Be(0);
		(await StoredKeysAsync(named)).Should().Be(((BsonValue)"elodie", (BsonValue)"elodie", (BsonValue)"lukasz"));
		(await StoredKeysAsync(nameless)).Should().Be(((BsonValue)BsonNull.Value, (BsonValue)BsonNull.Value, (BsonValue)BsonNull.Value));
		(await _persistence.GetByIdAsync(named.Id, ct)).Should().BeEquivalentTo(named);
	}

	[Fact]
	public async Task Backfill_stores_the_keys_on_more_cases_than_fit_in_one_batch()
	{
		var ct = TestContext.Current.CancellationToken;
		const int CaseCount = 501;
		await RawCases.InsertManyAsync(
			Enumerable.Range(0, CaseCount).Select(_ => WithoutKeys(NewCase("Adam"))),
			cancellationToken: ct
		);

		var updated = await _backfill.RunAsync(ct);

		using var scope = new AssertionScope();
		updated.Should().Be(CaseCount);
		(await RawCases.CountDocumentsAsync(new BsonDocument("organisationNameSortKey", "adam"), cancellationToken: ct))
			.Should().Be(CaseCount);
	}

	[Fact]
	public async Task Backfill_skips_a_case_that_changes_after_it_was_read()
	{
		var ct = TestContext.Current.CancellationToken;
		var caseRecord = NewCase("Adam");
		await InsertWithoutKeysAsync(caseRecord);
		// An instance that does not know about the keys reassigns the case
		// just before the backfill writes to it.
		var settings = MongoClientSettings.FromConnectionString(_connectionString);
		settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(command =>
		{
			if (command.CommandName != "update") return;
			RawCases.UpdateOne(
				new BsonDocument("_id", caseRecord.Id),
				new BsonDocument
				{
					{ "$set", new BsonDocument("assignedToName", "Zoe") },
					{ "$inc", new BsonDocument("version", 1) },
				},
				cancellationToken: ct
			);
		});
		using var racingClient = new MongoClient(settings);
		var racingFactory = Substitute.For<IMongoDbClientFactory>();
		racingFactory.GetCollection<Case>("cases")
			.Returns(racingClient.GetDatabase(_databaseName).GetCollection<Case>("cases"));
		var racingBackfill = new CaseSortKeyBackfill(racingFactory, _logger);

		var updated = await racingBackfill.RunAsync(ct);

		var document = await RawCases.Find(new BsonDocument("_id", caseRecord.Id)).SingleAsync(ct);
		using var scope = new AssertionScope();
		updated.Should().Be(0);
		document["assignedToName"].AsString.Should().Be("Zoe");
		document.Names.Should().NotContain(name => name.EndsWith("SortKey"));
	}

	private static async Task RunToCompletionAsync(CaseSortKeyBackfill backfill)
	{
		await backfill.StartAsync(TestContext.Current.CancellationToken);
		await TestAsserts.NotNull(backfill.ExecuteTask);
	}

	[Fact]
	public async Task Startup_logs_the_number_of_cases_updated_and_nothing_when_there_are_none()
	{
		await InsertWithoutKeysAsync(NewCase("Adam"), NewCase("Zoe"));

		await RunToCompletionAsync(_backfill);
		await RunToCompletionAsync(new CaseSortKeyBackfill(_clientFactory, _logger));

		_logger.Records.Should().ContainSingle().Which.Should().BeEquivalentTo(
			new { Level = LogLevel.Information, Message = "Stored sort keys on 2 existing cases" }
		);
	}

	[Fact]
	public async Task Startup_logs_a_failure_without_stopping_the_service()
	{
		var failure = new InvalidOperationException("boom");
		var failingFactory = Substitute.For<IMongoDbClientFactory>();
		failingFactory.GetCollection<Case>("cases").Returns(_ => throw failure);

		await RunToCompletionAsync(new CaseSortKeyBackfill(failingFactory, _logger));

		_logger.Records.Should().ContainSingle().Which.Should().BeEquivalentTo(
			new
			{
				Level = LogLevel.Error,
				Message = "Failed to store sort keys on existing cases",
				Exception = failure,
			}
		);
	}

	[Fact]
	public async Task Startup_does_not_log_a_failure_when_the_service_is_shutting_down()
	{
		var cancelledFactory = Substitute.For<IMongoDbClientFactory>();
		cancelledFactory.GetCollection<Case>("cases").Returns(_ => throw new OperationCanceledException());

		var run = () => RunToCompletionAsync(new CaseSortKeyBackfill(cancelledFactory, _logger));

		await run.Should().ThrowAsync<OperationCanceledException>();
		_logger.Records.Should().BeEmpty();
	}

	[Fact]
	public void AddCaseFramework_registers_the_backfill_to_run_at_startup()
	{
		new ServiceCollection()
			.AddCaseFramework()
			.Should()
			.ContainSingle(service =>
				service.ServiceType == typeof(IHostedService)
				&& service.ImplementationType == typeof(CaseSortKeyBackfill)
			);
	}

	[Fact]
	public void Organisation_name_key_is_null_when_the_display_data_or_field_is_null()
	{
		var fieldIsNull = new Dictionary<string, CaseDisplayField> { ["organisationName"] = null! };

		using var scope = new AssertionScope();
		WithDisplayData(fieldIsNull).OrganisationNameSortKey.Should().BeNull();
		WithDisplayData(null!).OrganisationNameSortKey.Should().BeNull();

		static Case WithDisplayData(Dictionary<string, CaseDisplayField> displayData) =>
			new()
			{
				SourceSystemId = "source-1",
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "org-1",
				CaseType = "test",
				StateId = "submitted",
				DisplayData = displayData,
			};
	}
}
