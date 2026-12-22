using Microsoft.Extensions.Logging.Abstractions;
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
		stored.States.Where(s => s.IsTerminal).Select(s => s.Id).Should().Equal("ACCEPTED", "CANCELLED");
		stored.Transitions.Select(t => t.ActionId).Should().Equal("accept", "cancel");
	}

	[Fact]
	public async Task Start_loads_the_embedded_CSoC_cancelled_after_acceptance_configuration()
	{
		var cancellationToken = TestContext.Current.CancellationToken;

		await _loader.StartAsync(cancellationToken);

		var loaded = TestAsserts.NotNull(_registry.Find("CSoCCancelledAfterAcceptance"));
		loaded.Should().BeEquivalentTo(
			new
			{
				DisplayName = "CSoC cancelled after acceptance",
				InitialStateId = "CANCELLED",
				States = new[] { new { Id = "CANCELLED", DisplayName = "Cancelled", IsTerminal = true } },
				Transitions = Array.Empty<object>(),
			}
		);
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
}
