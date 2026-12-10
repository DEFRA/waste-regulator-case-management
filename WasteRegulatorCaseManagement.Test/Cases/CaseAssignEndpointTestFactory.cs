using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NUlid;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Auth;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Mongo;

namespace WasteRegulatorCaseManagement.Test.Cases;

internal sealed class CaseAssignEndpointTestFactory : WebApplicationFactory<Program>
{
	private readonly MongoIntegrationFixture _fixture;
	private readonly string _databaseName;
	private readonly bool _includeClientId;
	private readonly string? _userId;
	private readonly string? _nation;

	public CaseAssignEndpointTestFactory(
		MongoIntegrationFixture fixture,
		string dbPrefix,
		bool includeClientId = true,
		string? userId = "test-user",
		string? nation = "ENGLAND"
	)
	{
		_fixture = fixture;
		_databaseName = MongoIntegrationFixture.NewDatabaseName(dbPrefix);
		_includeClientId = includeClientId;
		_userId = userId;
		_nation = nation;
	}

	public ICasePersistence Persistence => Services.GetRequiredService<ICasePersistence>();

	public Task SeedAsync(Case item, CancellationToken cancellationToken) =>
		Services
			.GetRequiredService<IMongoDbClientFactory>()
			.GetCollection<Case>("cases")
			.InsertOneAsync(item, cancellationToken: cancellationToken);

	public static Case NewCsocCase(
		string producerType = "DIRECT_PRODUCER",
		string nation = "ENGLAND",
		string submittedBy = "case-intake-processor",
		Action<Case>? configure = null
	)
	{
		var caseRecord = new Case
		{
			Id = Ulid.NewUlid().ToString(),
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = nation,
			OrgId = "org-00456",
			ProducerType = producerType,
			CaseType = "CSoC",
			StateId = "SUBMITTED",
			SubmittedBy = submittedBy,
		};
		configure?.Invoke(caseRecord);
		return caseRecord;
	}

	protected override void ConfigureWebHost(IWebHostBuilder builder)
	{
		builder.ConfigureServices(services =>
		{
			services.RemoveAll<ICasePersistence>();
			services.RemoveAll<IMongoDbClientFactory>();
			var clientFactory = new TestMongoDbClientFactory(_fixture.ConnectionString, _databaseName);
			services.AddSingleton<IMongoDbClientFactory>(clientFactory);
			services.AddSingleton<ICasePersistence>(sp => new CasePersistence(
				clientFactory,
				sp.GetRequiredService<ILoggerFactory>(),
				sp.GetRequiredService<CaseRegistry>(),
				new AuditEventService(clientFactory, TimeProvider.System)
			));
			services.UseCaseModuleConfigs();
		});
	}

	protected override void ConfigureClient(HttpClient client)
	{
		base.ConfigureClient(client);
		if (_includeClientId)
		{
			client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, "frontend");
		}
		if (_userId is not null)
		{
			client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultUserIdHeaderName, _userId);
		}
		if (_nation is not null)
		{
			client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultNationHeaderName, _nation);
		}
	}

	protected override void Dispose(bool disposing)
	{
		if (disposing)
		{
			try
			{
				var clientFactory = Services.GetRequiredService<IMongoDbClientFactory>();
				clientFactory.GetClient().DropDatabase(_databaseName);
			}
			catch
			{
				// Best-effort.
			}
		}
		base.Dispose(disposing);
	}
}
