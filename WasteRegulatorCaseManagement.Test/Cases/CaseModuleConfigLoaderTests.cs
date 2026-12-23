using AwesomeAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

public sealed class CaseModuleConfigLoaderTests : IAsyncDisposable
{
	private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("case_module_config");
	private readonly TestMongoDbClientFactory _clientFactory;
	private readonly CaseRegistry _registry = new([]);
	private readonly CaseModuleConfigLoader _loader;

	public CaseModuleConfigLoaderTests(MongoIntegrationFixture fixture)
	{
		_clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
		_loader = new CaseModuleConfigLoader(
			new CaseModuleConfigPersistence(_clientFactory, NullLoggerFactory.Instance),
			_registry,
			NullLogger<CaseModuleConfigLoader>.Instance
		);
	}

	public async ValueTask DisposeAsync() =>
		await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);

	[Fact]
	public async Task Start_writes_the_embedded_CSoC_configuration_to_the_database()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;

		// Act
		await _loader.StartAsync(cancellationToken);

		// Assert
		var stored = await _clientFactory
			.GetCollection<CaseModuleConfig>("caseModuleConfig")
			.Find(c => c.CaseType == "CSoC")
			.SingleAsync(cancellationToken);
		stored.InitialStateId.Should().Be("SUBMITTED");
		stored.States.Where(s => s.IsTerminal).Select(s => s.Id).Should().Equal("CANCELLED", "ACCEPTED");
		stored.Transitions.Select(t => t.ActionId).Should().Equal("accept", "cancel");
	}

	[Fact]
	public void The_embedded_configurations_are_only_CSoC()
	{
		// Act
		var caseTypes = CaseModuleConfigLoader.EmbeddedConfigs().Select(c => c.CaseType);

		// Assert
		caseTypes.Should().Equal("CSoC");
	}

	[Fact]
	public async Task Start_on_a_fresh_database_stores_and_registers_only_CSoC()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;

		// Act
		await _loader.StartAsync(cancellationToken);

		// Assert
		var stored = await _clientFactory
			.GetCollection<CaseModuleConfig>("caseModuleConfig")
			.Find(FilterDefinition<CaseModuleConfig>.Empty)
			.ToListAsync(cancellationToken);
		using var scope = new AssertionScope();
		stored.Select(c => c.CaseType).Should().Equal("CSoC");
		_registry.Types.Select(c => c.CaseType).Should().Equal("CSoC");
		_registry.Find("CSoCCancelledAfterAcceptance").Should().BeNull();
	}

	[Fact]
	public async Task Embedded_configurations_sort_status_as_submitted_cancelled_accepted_then_the_reopen_states()
	{
		await _loader.StartAsync(TestContext.Current.CancellationToken);

		CaseSort.StatusRank(_registry).OrderBy(kv => kv.Value).Select(kv => kv.Key).Should().Equal(
			"SUBMITTED", "CANCELLED", "ACCEPTED", "REOPENED", "CANCELLED_AFTER_REOPEN", "CLOSED_NO_CHANGE");
	}

	[Fact]
	public async Task Start_loads_a_case_type_that_exists_only_in_the_database()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await _clientFactory
			.GetCollection<CaseModuleConfig>("caseModuleConfig")
			.InsertOneAsync(TestCaseType.Create("database-only", "Database only"), cancellationToken: cancellationToken);

		// Act
		await _loader.StartAsync(cancellationToken);

		// Assert
		_registry.Find("database-only").Should().NotBeNull();
		_registry.Find("CSoC").Should().NotBeNull();
	}

	[Fact]
	public async Task Start_replaces_a_stored_copy_of_an_embedded_case_type()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		var stale = TestCaseType.Create("CSoC", "Stale CSoC");
		await _clientFactory
			.GetCollection<CaseModuleConfig>("caseModuleConfig")
			.InsertOneAsync(stale, cancellationToken: cancellationToken);

		// Act
		await _loader.StartAsync(cancellationToken);

		// Assert
		TestAsserts.NotNull(_registry.Find("CSoC")).DisplayName.Should().Be("CSoC");
	}

	[Fact]
	public async Task Start_loads_a_stored_case_type_with_its_reopen_workflow()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		var reopenable = TestCaseType.Reopenable();
		await _clientFactory
			.GetCollection<CaseModuleConfig>("caseModuleConfig")
			.InsertOneAsync(reopenable, cancellationToken: cancellationToken);

		// Act
		await _loader.StartAsync(cancellationToken);

		// Assert
		TestAsserts.NotNull(_registry.Find("reopenable")).Reopen.Should().BeEquivalentTo(reopenable.Reopen);
	}

	[Fact]
	public async Task Start_loads_the_embedded_CSoC_configuration_with_its_reopen_workflow()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		var expected = new
		{
			TemplateVersion = "v1",
			Reopen = new CaseReopenWorkflow(
				["ACCEPTED", "CLOSED_NO_CHANGE"],
				"REOPENED",
				[
					new CaseState("REOPENED", "Reopened"),
					new CaseState("CANCELLED_AFTER_REOPEN", "Cancelled", IsTerminal: true),
					new CaseState("CLOSED_NO_CHANGE", "Closed with no change", IsTerminal: true, PublishesCompletionEvent: false),
				],
				[
					new CaseTransition("cancel", "Cancel", "REOPENED", "CANCELLED_AFTER_REOPEN", ["reason"]),
					new CaseTransition("close-no-change", "Close with no change", "REOPENED", "CLOSED_NO_CHANGE", ["reason"]),
				]),
		};

		// Act
		await _loader.StartAsync(cancellationToken);

		// Assert
		var stored = await _clientFactory
			.GetCollection<CaseModuleConfig>("caseModuleConfig")
			.Find(c => c.CaseType == "CSoC")
			.SingleAsync(cancellationToken);
		var loaded = TestAsserts.NotNull(_registry.Find("CSoC"));
		using var scope = new AssertionScope();
		loaded.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
		stored.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
		loaded.States.Should().OnlyContain(state => state.PublishesCompletionEvent);
	}

	[Fact]
	public async Task Start_loads_the_embedded_CSoC_configuration_with_its_source_system_workflow()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		var expected = new CaseSourceSystemWorkflow(
			[new CaseState("REMOVED", "Removed", IsTerminal: true, PublishesCompletionEvent: false)],
			[
				new CaseSourceSystemMove("Accepted", ["SUBMITTED"], "ACCEPTED"),
				new CaseSourceSystemMove("Cancelled", ["SUBMITTED"], "CANCELLED"),
				new CaseSourceSystemMove("Cancelled", ["ACCEPTED", "REOPENED", "CLOSED_NO_CHANGE"], "CANCELLED_AFTER_REOPEN"),
				new CaseSourceSystemMove(
					"Removed",
					["SUBMITTED", "CANCELLED", "ACCEPTED", "REOPENED", "CANCELLED_AFTER_REOPEN", "CLOSED_NO_CHANGE"],
					"REMOVED"),
			]);

		await _loader.StartAsync(cancellationToken);

		var loaded = TestAsserts.NotNull(_registry.Find("CSoC"));
		using var scope = new AssertionScope();
		loaded.SourceSystem.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
		loaded.TemplateVersion.Should().Be("v1");
	}

	[Fact]
	public async Task Start_reads_a_stored_state_without_publishesCompletionEvent_as_publishing()
	{
		// Arrange: a case type stored before states had the field.
		var cancellationToken = TestContext.Current.CancellationToken;
		await _clientFactory
			.GetCollection<BsonDocument>("caseModuleConfig")
			.InsertOneAsync(
				new BsonDocument
				{
					["_id"] = "stored-before",
					["displayName"] = "Stored before",
					["templateVersion"] = "v1",
					["initialStateId"] = "submitted",
					["states"] = new BsonArray
					{
						new BsonDocument { ["_id"] = "submitted", ["displayName"] = "Submitted", ["isTerminal"] = false },
						new BsonDocument { ["_id"] = "closed", ["displayName"] = "Closed", ["isTerminal"] = true },
					},
					["transitions"] = new BsonArray(),
				},
				cancellationToken: cancellationToken);

		// Act
		await _loader.StartAsync(cancellationToken);

		// Assert
		TestAsserts.NotNull(_registry.Find("stored-before")).States.Should().BeEquivalentTo(
			[
				new CaseState("submitted", "Submitted", PublishesCompletionEvent: true),
				new CaseState("closed", "Closed", IsTerminal: true, PublishesCompletionEvent: true),
			]);
	}
}
