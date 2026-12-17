using AwesomeAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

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

	public CaseSortKeyMongoIntegrationTests(MongoIntegrationFixture fixture)
	{
		_clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
		_persistence = new CasePersistence(
			_clientFactory,
			NullLoggerFactory.Instance,
			new CaseRegistry([]),
			new AuditEventService(_clientFactory, TimeProvider.System)
		);
		_backfill = new CaseSortKeyBackfill(_clientFactory, NullLogger<CaseSortKeyBackfill>.Instance);
	}

	public async ValueTask DisposeAsync()
	{
		await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);
	}

	private IMongoCollection<BsonDocument> RawCases => _clientFactory.GetCollection<BsonDocument>("cases");

	private static Case NewCase(string? name) =>
		new()
		{
			SourceSystemId = Guid.NewGuid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = name ?? "none",
			CaseType = "test",
			StateId = "submitted",
			SubmittedAt = s_now,
			LastModifiedAt = s_now,
			AssignedToName = name,
			DisplayData = name is null ? [] : new() { ["organisationName"] = new CaseDisplayField(name, "string") },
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

	private async Task InsertWithoutKeysAsync(params Case[] cases)
	{
		foreach (var caseRecord in cases)
		{
			var document = caseRecord.ToBsonDocument();
			document.Remove("organisationNameSortKey");
			document.Remove("assignedToNameSortKey");
			await RawCases.InsertOneAsync(document, cancellationToken: TestContext.Current.CancellationToken);
		}
	}

	private async Task<(BsonValue Organisation, BsonValue Assignee)> StoredKeysAsync(Case caseRecord)
	{
		var document = await RawCases
			.Find(new BsonDocument("_id", caseRecord.Id))
			.SingleAsync(TestContext.Current.CancellationToken);
		return (document["organisationNameSortKey"], document["assignedToNameSortKey"]);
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

	[Fact]
	public async Task Replace_updates_the_stored_key_and_audit_events_leave_the_keys_out()
	{
		var ct = TestContext.Current.CancellationToken;
		var caseRecord = NewCase("Zoe");
		await _persistence.CreateAsync(caseRecord, ct);

		caseRecord.AssignedToName = "Élodie";
		await _persistence.ReplaceAsync(caseRecord, cancellationToken: ct);

		using var scope = new AssertionScope();
		(await StoredKeysAsync(caseRecord)).Should().Be(((BsonValue)"zoe", (BsonValue)"elodie"));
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
		var named = NewCase("Élodie");
		var nameless = NewCase(null);
		await InsertWithoutKeysAsync(named, nameless);
		await _persistence.CreateAsync(NewCase("Adam"), ct);

		var first = await _backfill.RunAsync(ct);
		var second = await _backfill.RunAsync(ct);

		using var scope = new AssertionScope();
		first.Should().Be(2);
		second.Should().Be(0);
		(await StoredKeysAsync(named)).Should().Be(((BsonValue)"elodie", (BsonValue)"elodie"));
		(await StoredKeysAsync(nameless)).Should().Be(((BsonValue)BsonNull.Value, (BsonValue)BsonNull.Value));
		(await _persistence.GetByIdAsync(named.Id, ct)).Should().BeEquivalentTo(named);
	}
}
