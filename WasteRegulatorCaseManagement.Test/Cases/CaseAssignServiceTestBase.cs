using System.Security.Claims;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NUlid;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

public abstract class CaseAssignServiceTestBase : IAsyncDisposable
{
	protected const string CaseType = "test-type";
	protected static readonly DateTime InitialNow = new(2026, 4, 27, 10, 0, 0, DateTimeKind.Utc);
	protected static readonly DateTime TickedNow = InitialNow.AddMinutes(5);

	private readonly string _databaseName;

	protected CaseAssignServiceTestBase(MongoIntegrationFixture fixture, string dbPrefix)
	{
		_databaseName = MongoIntegrationFixture.NewDatabaseName(dbPrefix);
		ClientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
		Time = new FakeTimeProvider(new DateTimeOffset(TickedNow));
		Persistence = new CasePersistence(
			ClientFactory,
			NullLoggerFactory.Instance,
			new CaseRegistry([]),
			new AuditEventService(ClientFactory, Time)
		);
	}

	protected TestMongoDbClientFactory ClientFactory { get; }
	protected CasePersistence Persistence { get; }
	protected FakeTimeProvider Time { get; }

	public async ValueTask DisposeAsync()
	{
		await ClientFactory.GetClient().DropDatabaseAsync(_databaseName);
		GC.SuppressFinalize(this);
	}

	protected CaseService BuildService() =>
		new(new CaseRegistry([BuildType()]), Persistence, NullLogger<CaseService>.Instance, Time);

	protected static CaseModuleConfig BuildType()
	{
		var states = new[]
		{
			new CaseState("submitted", "Submitted"),
			new CaseState("approved", "Approved", IsTerminal: true),
		};
		return TestCaseType.Create(CaseType, "Test type", initialState: states[0], states: states);
	}

	protected static Case NewCase(string id, string nation = "ENGLAND", string caseType = CaseType) =>
		new()
		{
			Id = id,
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = nation,
			OrgId = "test-org",
			CaseType = caseType,
			StateId = "submitted",
			SubmittedAt = InitialNow,
			LastModifiedAt = InitialNow,
			SubmittedBy = "test-client",
		};

	protected async Task<Case> SeedAsync(
		string stateId = "submitted",
		string nation = "ENGLAND",
		string caseType = CaseType,
		Action<Case>? configure = null
	)
	{
		var caseRecord = NewCase(Ulid.NewUlid().ToString(), nation, caseType);
		caseRecord.StateId = stateId;
		configure?.Invoke(caseRecord);
		await ClientFactory
			.GetCollection<Case>("cases")
			.InsertOneAsync(caseRecord, cancellationToken: TestContext.Current.CancellationToken);
		return caseRecord;
	}

	protected async Task<Case> GetAsync(string id) =>
		TestAsserts.NotNull(await Persistence.GetByIdAsync(id, TestContext.Current.CancellationToken));

	protected static ClaimsPrincipal User(string userId) => TestCaseworkerClaims.Principal(userId);

	protected static ClaimsPrincipal PrincipalWithout(string omittedClaimType) =>
		new(
			new ClaimsIdentity(
				TestCaseworkerClaims.StandardClaims.Where(c => c.Type != omittedClaimType),
				"test"
			)
		);
}
