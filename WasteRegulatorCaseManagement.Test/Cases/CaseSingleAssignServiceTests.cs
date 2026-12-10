using System.Security.Claims;
using AwesomeAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MongoDB.Driver;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using NUlid;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Unit and MongoDB-backed tests for <see cref="CaseService.AssignAsync"/>.
/// </summary>
public class CaseSingleAssignServiceTests : IAsyncDisposable
{
	private const string CaseType = "test-type";
	private static readonly DateTime s_initialNow = new(2026, 4, 27, 10, 0, 0, DateTimeKind.Utc);
	private static readonly DateTime s_tickedNow = s_initialNow.AddMinutes(5);

	private readonly TestMongoDbClientFactory _clientFactory;
	private readonly string _databaseName;
	private readonly CasePersistence _persistence;
	private readonly FakeTimeProvider _time = new(new DateTimeOffset(s_tickedNow));

	public CaseSingleAssignServiceTests(MongoIntegrationFixture fixture)
	{
		_databaseName = MongoIntegrationFixture.NewDatabaseName("singlesvc");
		_clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
		_persistence = new CasePersistence(
			_clientFactory,
			NullLoggerFactory.Instance,
			new CaseRegistry([]),
			new AuditEventService(_clientFactory, _time)
		);
	}

	public async ValueTask DisposeAsync()
	{
		await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);
		GC.SuppressFinalize(this);
	}

	[Fact]
	public async Task Assigns_an_unassigned_case_and_records_timeline_and_audit_event()
	{
		var ct = TestContext.Current.CancellationToken;
		var seeded = await SeedAsync();

		var result = await BuildService().AssignAsync(
			seeded.Id,
			"alice-1",
			"Alice Example",
			"Alice Example",
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.IsIdempotentReplay.Should().BeFalse();

		var fetched = await GetAsync(seeded.Id);
		fetched.Should().BeEquivalentTo(new
		{
			AssignedToId = "alice-1",
			AssignedToName = "Alice Example",
			AssignedAt = s_tickedNow,
			AssignedBy = "alice-1",
			LastModifiedAt = s_tickedNow,
			Version = 1,
		});

		var entry = fetched.Timeline.Should().ContainSingle().Subject;
		entry.Should().BeEquivalentTo(new
		{
			Action = "assigned",
			ActionDisplayName = "Assigned",
			PerformedAt = s_tickedNow,
			PerformedById = "alice-1",
			PerformedByName = "Alice Example",
			StateId = "submitted",
		});
		entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?>
		{
			["assigneeId"] = "alice-1",
			["assigneeName"] = "Alice Example",
			["previousAssigneeId"] = null,
			["previousAssigneeName"] = null,
		});

		var auditCount = await _clientFactory
			.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName)
			.CountDocumentsAsync(FilterDefinition<AuditEvent>.Empty, cancellationToken: ct);
		auditCount.Should().Be(1);
	}

	[Fact]
	public async Task Reassigns_an_already_assigned_case_and_records_previous_assignee()
	{
		var ct = TestContext.Current.CancellationToken;
		var seeded = await SeedAsync(configure: c =>
		{
			c.AssignedToId = "bob-2";
			c.AssignedToName = "Bob Other";
			c.AssignedAt = s_initialNow;
			c.AssignedBy = "bob-2";
		});

		var result = await BuildService().AssignAsync(
			seeded.Id,
			"alice-1",
			"Alice Example",
			"Charlie Actor",
			User("charlie-3"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.IsIdempotentReplay.Should().BeFalse();

		var fetched = await GetAsync(seeded.Id);
		fetched.Should().BeEquivalentTo(new
		{
			AssignedToId = "alice-1",
			AssignedToName = "Alice Example",
			AssignedBy = "charlie-3",
			Version = 1,
		});

		var entry = fetched.Timeline.Should().ContainSingle().Subject;
		entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?>
		{
			["assigneeId"] = "alice-1",
			["assigneeName"] = "Alice Example",
			["previousAssigneeId"] = "bob-2",
			["previousAssigneeName"] = "Bob Other",
		});
	}

	[Fact]
	public async Task Reassigning_to_same_user_returns_idempotent_replay_without_persisting()
	{
		var ct = TestContext.Current.CancellationToken;
		var seeded = NewCase(Ulid.NewUlid().ToString());
		seeded.AssignedToId = "alice-1";
		seeded.AssignedToName = "Alice Example";
		seeded.AssignedAt = s_initialNow;
		seeded.AssignedBy = "alice-1";

		var persistence = Substitute.For<ICasePersistence>();
		persistence.GetByIdAsync(seeded.Id, Arg.Any<CancellationToken>()).Returns(seeded);

		var service = new CaseService(
			new CaseRegistry([BuildType()]),
			persistence,
			NullLogger<CaseService>.Instance,
			_time
		);

		var result = await service.AssignAsync(
			seeded.Id,
			"alice-1",
			"Alice Example",
			"Alice Example",
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue();
		result.IsIdempotentReplay.Should().BeTrue();
		TestAsserts.NotNull(result.Case).Id.Should().Be(seeded.Id);
		await persistence.DidNotReceive().ReplaceAsync(
			Arg.Any<Case>(),
			Arg.Any<CaseCompletionEnvelopeContent?>(),
			Arg.Any<CancellationToken>()
		);
	}

	[Fact]
	public async Task Missing_or_cross_nation_case_returns_case_not_found()
	{
		var ct = TestContext.Current.CancellationToken;
		var welshCase = await SeedAsync(nation: "WALES");
		var service = BuildService();

		var missing = await service.AssignAsync("missing-id", "alice-1", "Alice", "Alice", User("alice-1"), ct);
		var crossNation = await service.AssignAsync(welshCase.Id, "alice-1", "Alice", "Alice", User("alice-1"), ct);

		using var scope = new AssertionScope();
		missing.Should().BeEquivalentTo(new { IsSuccess = false, FailureCode = CaseActionFailureCode.CaseNotFound });
		crossNation.Should().BeEquivalentTo(new { IsSuccess = false, FailureCode = CaseActionFailureCode.CaseNotFound });
	}

	[Fact]
	public async Task Terminal_case_and_unregistered_type_fail_closed()
	{
		var ct = TestContext.Current.CancellationToken;
		var approved = await SeedAsync(stateId: "approved");
		var legacy = await SeedAsync(caseType: "retired-type", configure: c => c.TemplateSnapshot = null);
		var service = BuildService();

		var terminal = await service.AssignAsync(approved.Id, "alice-1", "Alice", "Alice", User("alice-1"), ct);
		var unknown = await service.AssignAsync(legacy.Id, "alice-1", "Alice", "Alice", User("alice-1"), ct);

		using var scope = new AssertionScope();
		terminal.Should().BeEquivalentTo(new { IsSuccess = false, FailureCode = CaseActionFailureCode.TerminalState });
		unknown.Should().BeEquivalentTo(new { IsSuccess = false, FailureCode = CaseActionFailureCode.UnknownAction });
	}

	[Fact]
	public async Task Concurrency_conflict_returns_concurrency_conflict_failure()
	{
		var ct = TestContext.Current.CancellationToken;
		var caseId = Ulid.NewUlid().ToString();
		var persistence = Substitute.For<ICasePersistence>();
		persistence.GetByIdAsync(caseId, Arg.Any<CancellationToken>()).Returns(NewCase(caseId));
		persistence
			.ReplaceAsync(Arg.Any<Case>(), Arg.Any<CaseCompletionEnvelopeContent?>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(new CaseConcurrencyException(caseId, 0));

		var service = new CaseService(
			new CaseRegistry([BuildType()]),
			persistence,
			NullLogger<CaseService>.Instance,
			_time
		);

		var result = await service.AssignAsync(caseId, "alice-1", "Alice", "Alice", User("alice-1"), ct);

		result.Should().BeEquivalentTo(new
		{
			IsSuccess = false,
			FailureCode = CaseActionFailureCode.ConcurrencyConflict,
		});
	}

	[Fact]
	public async Task Validation_failures_reject_before_touching_persistence()
	{
		var ct = TestContext.Current.CancellationToken;
		var persistence = Substitute.For<ICasePersistence>();
		var service = new CaseService(
			new CaseRegistry([BuildType()]),
			persistence,
			NullLogger<CaseService>.Instance,
			_time
		);

		var overAssigneeId = new string('a', CaseService.MaxAssigneeIdLength + 1);
		var overName = new string('x', CaseService.MaxActorNameLength + 1);

		var cases = new (string? AssigneeId, string? AssigneeName, string? ActorName, ClaimsPrincipal Principal, CaseActionFailureCode Code)[]
		{
			("alice-1", "Alice", "Alice", PrincipalWithout("user:id"), CaseActionFailureCode.MissingActorIdentity),
			("alice-1", "Alice", "Alice", PrincipalWithout("user:nation"), CaseActionFailureCode.NotAuthorized),
			(null, "Alice", "Alice", User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			("   ", "Alice", "Alice", User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(overAssigneeId, "Alice", "Alice", User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			("alice-1", overName, "Alice", User("alice-1"), CaseActionFailureCode.InvalidActor),
			("alice-1", "Alice", overName, User("alice-1"), CaseActionFailureCode.InvalidActor),
		};

		using var scope = new AssertionScope();
		foreach (var (assigneeId, assigneeName, actorName, principal, expectedCode) in cases)
		{
			var result = await service.AssignAsync("c1", assigneeId, assigneeName, actorName, principal, ct);
			result.Should().BeEquivalentTo(new { IsSuccess = false, FailureCode = expectedCode });
		}

		await persistence.DidNotReceive().GetByIdAsync(Arg.Any<string>(), ct);
		await persistence.DidNotReceive().ReplaceAsync(
			Arg.Any<Case>(),
			Arg.Any<CaseCompletionEnvelopeContent?>(),
			ct
		);
	}

	private CaseService BuildService() =>
		new(new CaseRegistry([BuildType()]), _persistence, NullLogger<CaseService>.Instance, _time);

	private static CaseModuleConfig BuildType()
	{
		var states = new[]
		{
			new CaseState("submitted", "Submitted"),
			new CaseState("approved", "Approved", IsTerminal: true),
		};
		return TestCaseType.Create(CaseType, "Test type", initialState: states[0], states: states);
	}

	private static Case NewCase(string id, string nation = "ENGLAND", string caseType = CaseType) =>
		new()
		{
			Id = id,
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = nation,
			OrgId = "test-org",
			CaseType = caseType,
			StateId = "submitted",
			SubmittedAt = s_initialNow,
			LastModifiedAt = s_initialNow,
			SubmittedBy = "test-client",
		};

	private async Task<Case> SeedAsync(
		string stateId = "submitted",
		string nation = "ENGLAND",
		string caseType = CaseType,
		Action<Case>? configure = null
	)
	{
		var caseRecord = NewCase(Ulid.NewUlid().ToString(), nation, caseType);
		caseRecord.StateId = stateId;
		configure?.Invoke(caseRecord);
		await _clientFactory
			.GetCollection<Case>("cases")
			.InsertOneAsync(caseRecord, cancellationToken: TestContext.Current.CancellationToken);
		return caseRecord;
	}

	private async Task<Case> GetAsync(string id) =>
		TestAsserts.NotNull(await _persistence.GetByIdAsync(id, TestContext.Current.CancellationToken));

	private static ClaimsPrincipal User(string userId) => TestCaseworkerClaims.Principal(userId);

	private static ClaimsPrincipal PrincipalWithout(string omittedClaimType) =>
		new(
			new ClaimsIdentity(
				TestCaseworkerClaims.StandardClaims.Where(c => c.Type != omittedClaimType),
				"test"
			)
		);
}
