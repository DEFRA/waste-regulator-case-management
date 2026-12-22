using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MongoDB.Driver;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Auth;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Mongo;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Test factory backed by ephemeral MongoDB. <see cref="Persistence"/>
/// is the real <see cref="ICasePersistence"/>; tests use it to
/// seed and re-fetch documents instead of stubbing call results.
/// <see cref="Recording"/> exposes the last <see cref="CaseQuery"/>
/// passed through, for the few tests that need to assert how the
/// endpoint built it.
/// </summary>
internal sealed class CaseEndpointsTestFactory : WebApplicationFactory<Program>
{
	internal const string DefaultUserId = "test-user";
	internal const string DefaultNation = "ENGLAND";

	private readonly MongoIntegrationFixture _fixture;
	private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName(
		"endpoints"
	);
	private readonly bool _includeAuthHeader;
	private readonly string? _userId;
	private readonly IReadOnlyCollection<CaseState>? _states;
	private readonly string? _nation;

	/// <summary>
	/// The client id allowed to create cases. Defaults to the client
	/// these tests call every endpoint as; set before the first request.
	/// </summary>
	public string IntakeClientId { get; set; } = "test-client";

	public CaseEndpointsTestFactory(
		MongoIntegrationFixture fixture,
		bool includeAuthHeader = true,
		string? userId = DefaultUserId,
		IReadOnlyCollection<CaseState>? states = null,
		string? nation = DefaultNation
	)
	{
		_nation = nation;
		_fixture = fixture;
		_includeAuthHeader = includeAuthHeader;
		_userId = userId;
		_states = states;
	}

	public ICasePersistence Persistence => Recording.Inner;

	public RecordingPersistence Recording =>
		(RecordingPersistence)Services.GetRequiredService<ICasePersistence>();

	public Task SeedAsync(Case item, CancellationToken cancellationToken) =>
		Services
			.GetRequiredService<IMongoDbClientFactory>()
			.GetCollection<Case>("cases")
			.InsertOneAsync(item, cancellationToken: cancellationToken);

	/// <summary>
	/// Assigns a case straight in the store, leaving its version, timeline
	/// and audit events as they were, so a test can act as the assignee.
	/// </summary>
	public Task<UpdateResult> AssignInStoreAsync(string caseId, string userId, CancellationToken cancellationToken) =>
		Services
			.GetRequiredService<IMongoDbClientFactory>()
			.GetCollection<Case>("cases")
			.UpdateOneAsync(
				Builders<Case>.Filter.Eq(c => c.Id, caseId),
				Builders<Case>.Update.Set(c => c.AssignedToId, userId),
				cancellationToken: cancellationToken
			);

	public async Task<List<Case>> AllItemsAsync(CancellationToken cancellationToken)
	{
		var page = await Persistence.QueryAsync(
			new CaseQuery(Page: 1, PageSize: 100),
			cancellationToken
		);
		return page.Items.ToList();
	}

	public async Task<CaseCompletionEnvelope> LatestCompletionEnvelopeAsync(CancellationToken cancellationToken)
	{
		var auditEvents = Services
			.GetRequiredService<IMongoDbClientFactory>()
			.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName);
		var doc = await auditEvents
			.Find(e => e.CompletionEnvelope != null)
			.SortByDescending(e => e.Sequence)
			.FirstOrDefaultAsync(cancellationToken);
		return TestAsserts.NotNull(doc.CompletionEnvelope);
	}

	public async Task<List<AuditEvent>> AuditEventsForAsync(string caseId, CancellationToken cancellationToken) =>
		await Services
			.GetRequiredService<IMongoDbClientFactory>()
			.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName)
			.Find(e => e.EntityId == $"case_{caseId}")
			.SortBy(e => e.Sequence)
			.ToListAsync(cancellationToken);

	protected override void ConfigureWebHost(IWebHostBuilder builder)
	{
		builder.UseSetting(CaseIntakePolicy.ClientIdKey, IntakeClientId);
		builder.ConfigureServices(services =>
		{
			services.RemoveAll<ICasePersistence>();
			services.RemoveAll<WasteRegulatorCaseManagement.Utils.Mongo.IMongoDbClientFactory>();
			var clientFactory = new TestMongoDbClientFactory(
				_fixture.ConnectionString,
				_databaseName
			);
			services.AddSingleton<WasteRegulatorCaseManagement.Utils.Mongo.IMongoDbClientFactory>(
				clientFactory
			);
			// The real CasePersistence is wrapped with a recording
			// layer so query-capture tests can observe the
			// CaseQuery the endpoint built. Behaviour is
			// otherwise end-to-end against ephemeral Mongo.
			services.AddSingleton<ICasePersistence>(sp => new RecordingPersistence(
				new CasePersistence(
					clientFactory,
					sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
					sp.GetRequiredService<CaseRegistry>(), new AuditEventService(clientFactory, TimeProvider.System))
			));
			services.UseCaseModuleConfigs(
				TestCaseType.Create(
					CaseEndpointsTestBase.CaseType,
					"Test type",
					states: _states
				),
				TestCaseType.Reopenable(CaseEndpointsTestBase.ReopenableCaseType)
			);
		});
	}

	protected override void ConfigureClient(HttpClient client)
	{
		base.ConfigureClient(client);
		if (_includeAuthHeader)
		{
			client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, "test-client");
		}
		if (_userId is not null)
		{
			client.DefaultRequestHeaders.Add("x-cdp-user-id", _userId);
		}
		if (_nation is not null)
		{
			client.DefaultRequestHeaders.Add("x-cdp-user-nation", _nation);
		}
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			try
			{
				var clientFactory =
					Services.GetRequiredService<WasteRegulatorCaseManagement.Utils.Mongo.IMongoDbClientFactory>();
				clientFactory.GetClient().DropDatabase(_databaseName);
			}
			catch
			{
				// Best-effort cleanup; ephemeral instance dies with the
				// fixture anyway.
			}
		}
		base.Dispose(disposing);
	}
}

/// <summary>
/// Pass-through wrapper around <see cref="ICasePersistence"/>
/// that records the last <see cref="CaseQuery"/> the endpoint
/// built. Behaviour is otherwise identical to the wrapped
/// persistence — tests still go end-to-end against ephemeral Mongo.
/// </summary>
internal sealed class RecordingPersistence(ICasePersistence inner) : ICasePersistence
{
	public ICasePersistence Inner { get; } = inner;
	public CaseQuery? LastQuery { get; private set; }

	public Task CreateAsync(Case caseRecord, CancellationToken cancellationToken = default) =>
		Inner.CreateAsync(caseRecord, cancellationToken);

	public Task<Case?> GetByIdAsync(
		string id,
		CancellationToken cancellationToken = default
	) => Inner.GetByIdAsync(id, cancellationToken);

	public Task<Case?> FindBySourceSystemIdAsync(
		string caseType,
		string sourceSystemId,
		CancellationToken cancellationToken = default
	) => Inner.FindBySourceSystemIdAsync(caseType, sourceSystemId, cancellationToken);

	public Task<CasePage> QueryAsync(
		CaseQuery query,
		CancellationToken cancellationToken = default
	)
	{
		LastQuery = query;
		return Inner.QueryAsync(query, cancellationToken);
	}

	/// <summary>Awaited before each replace, so a test can line up concurrent writes.</summary>
	public Func<Task>? BeforeReplace { get; set; }

	public async Task ReplaceAsync(
		Case caseRecord,
		CaseCompletionEnvelopeContent? completionContent = null,
		CancellationToken cancellationToken = default
	)
	{
		if (BeforeReplace is { } beforeReplace)
		{
			await beforeReplace();
		}
		await Inner.ReplaceAsync(caseRecord, completionContent, cancellationToken);
	}
}
