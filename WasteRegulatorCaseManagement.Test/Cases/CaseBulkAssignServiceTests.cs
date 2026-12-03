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
/// Unit and MongoDB-backed tests for <see cref="CaseService.AssignManyAsync"/>.
/// Persistence-backed cases assert against documents re-read from MongoDB
/// (including <c>auditEvents</c> written inside each per-case transaction).
/// </summary>
public class CaseBulkAssignServiceTests : IAsyncDisposable
{
	private const string CaseType = "test-type";
	private static readonly DateTime s_initialNow = new(2026, 4, 27, 10, 0, 0, DateTimeKind.Utc);
	private static readonly DateTime s_tickedNow = s_initialNow.AddMinutes(5);

	private readonly TestMongoDbClientFactory _clientFactory;
	private readonly string _databaseName;
	private readonly CasePersistence _persistence;
	private readonly FakeTimeProvider _time = new(new DateTimeOffset(s_tickedNow));

	public CaseBulkAssignServiceTests(MongoIntegrationFixture fixture)
	{
		_databaseName = MongoIntegrationFixture.NewDatabaseName("bulksvc");
		_clientFactory = new TestMongoDbClientFactory(fixture.ConnectionString, _databaseName);
		_persistence = new CasePersistence(
			_clientFactory,
			NullLoggerFactory.Instance,
			new CaseRegistry([]),
			new AuditEventService(_clientFactory, _time)
		);
	}

	public async ValueTask DisposeAsync() =>
		await _clientFactory.GetClient().DropDatabaseAsync(_databaseName);

	[Theory]
	[InlineData(1)]
	[InlineData(3)]
	[InlineData(10)]
	public async Task Assigns_multiple_unassigned_cases_and_records_timeline_and_audit_events(int count)
	{
		var ct = TestContext.Current.CancellationToken;
		var seeded = new List<Case>();
		for (var i = 0; i < count; i++)
		{
			seeded.Add(await SeedAsync());
		}

		var command = new BulkAssignCommand(
			seeded.Select(c => c.Id).ToList(),
			"alice-1",
			"Alice Example",
			"Alice Example",
			OnlyIfUnassigned: true
		);

		var result = await BuildService().AssignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Should().HaveCount(count);
		result.Failed.Should().BeEmpty();

		foreach (var item in seeded)
		{
			var fetched = await GetAsync(item.Id);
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
		}

		var auditCount = await _clientFactory
			.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName)
			.CountDocumentsAsync(FilterDefinition<AuditEvent>.Empty, cancellationToken: ct);
		auditCount.Should().Be(count);
	}

	[Fact]
	public async Task Deduplicates_repeated_case_ids_preserving_order()
	{
		var ct = TestContext.Current.CancellationToken;
		var first = await SeedAsync();
		var second = await SeedAsync();

		var command = new BulkAssignCommand(
			[first.Id, $"  {first.Id}  ", second.Id, first.Id],
			"alice-1",
			"Alice Example",
			"Alice Example",
			OnlyIfUnassigned: true
		);

		var result = await BuildService().AssignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Select(c => c.Id).Should().Equal(first.Id, second.Id);
		result.Failed.Should().BeEmpty();
		(await GetAsync(first.Id)).Timeline.Should().ContainSingle();
		(await GetAsync(second.Id)).Timeline.Should().ContainSingle();
	}

	[Fact]
	public async Task Partial_success_when_onlyIfUnassigned_leaves_already_assigned_case_unchanged()
	{
		var ct = TestContext.Current.CancellationToken;
		var openOne = await SeedAsync();
		var openTwo = await SeedAsync();
		var taken = await SeedAsync(configure: c =>
		{
			c.AssignedToId = "bob-2";
			c.AssignedToName = "Bob Other";
			c.AssignedAt = s_initialNow;
			c.AssignedBy = "bob-2";
		});

		var command = new BulkAssignCommand(
			[openOne.Id, taken.Id, openTwo.Id],
			"alice-1",
			"Alice Example",
			"Alice Example",
			OnlyIfUnassigned: true
		);

		var result = await BuildService().AssignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Select(c => c.Id).Should().Equal(openOne.Id, openTwo.Id);
		result.Failed.Should().BeEquivalentTo([
			new
			{
				CaseId = taken.Id,
				Reason = BulkAssignFailureReasons.AlreadyAssigned,
			},
		]);

		var fetchedTaken = await GetAsync(taken.Id);
		fetchedTaken.Should().BeEquivalentTo(new
		{
			AssignedToId = "bob-2",
			AssignedToName = "Bob Other",
			Version = 0,
			Timeline = Array.Empty<CaseTimelineEntry>(),
		});
	}

	[Fact]
	public async Task OnlyIfUnassigned_rejects_case_already_assigned_to_same_user()
	{
		var ct = TestContext.Current.CancellationToken;
		var alreadyMine = await SeedAsync(configure: c =>
		{
			c.AssignedToId = "alice-1";
			c.AssignedToName = "Alice Example";
			c.AssignedAt = s_initialNow;
			c.AssignedBy = "alice-1";
		});

		var command = new BulkAssignCommand(
			[alreadyMine.Id],
			"alice-1",
			"Alice Example",
			"Alice Example",
			OnlyIfUnassigned: true
		);

		var result = await BuildService().AssignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Should().BeEmpty();
		result.Failed.Should().BeEquivalentTo([
			new
			{
				CaseId = alreadyMine.Id,
				Reason = BulkAssignFailureReasons.AlreadyAssigned,
			},
		]);
		(await GetAsync(alreadyMine.Id)).Version.Should().Be(0);
	}

	[Fact]
	public async Task Reassigns_other_users_and_treats_same_user_as_idempotent_when_onlyIfUnassigned_is_false()
	{
		var ct = TestContext.Current.CancellationToken;
		var assignedToBob = await SeedAsync(configure: c =>
		{
			c.AssignedToId = "bob-2";
			c.AssignedToName = "Bob Other";
			c.AssignedAt = s_initialNow;
			c.AssignedBy = "bob-2";
		});
		var assignedToAlice = await SeedAsync(configure: c =>
		{
			c.AssignedToId = "alice-1";
			c.AssignedToName = "Alice Example";
			c.AssignedAt = s_initialNow;
			c.AssignedBy = "alice-1";
		});

		var command = new BulkAssignCommand(
			[assignedToBob.Id, assignedToAlice.Id],
			"alice-1",
			"Alice Example",
			"Alice Example",
			OnlyIfUnassigned: false
		);

		var result = await BuildService().AssignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Select(c => c.Id).Should().Equal(assignedToBob.Id, assignedToAlice.Id);
		result.Failed.Should().BeEmpty();

		var fetchedBob = await GetAsync(assignedToBob.Id);
		fetchedBob.Should().BeEquivalentTo(new
		{
			AssignedToId = "alice-1",
			AssignedToName = "Alice Example",
			Version = 1,
		});
		fetchedBob.Timeline.Should().ContainSingle();

		var fetchedAlice = await GetAsync(assignedToAlice.Id);
		fetchedAlice.Version.Should().Be(0);
		fetchedAlice.Timeline.Should().BeEmpty();
	}

	[Fact]
	public async Task Missing_other_nation_and_terminal_cases_fail_individually_while_eligible_cases_succeed()
	{
		var ct = TestContext.Current.CancellationToken;
		var eligible = await SeedAsync();
		var otherNation = await SeedAsync(nation: "WALES");
		var terminal = await SeedAsync(stateId: "approved");
		var missingId = Ulid.NewUlid().ToString();

		var command = new BulkAssignCommand(
			[missingId, otherNation.Id, terminal.Id, eligible.Id],
			"alice-1",
			"Alice Example",
			"Alice Example",
			OnlyIfUnassigned: true
		);

		var result = await BuildService().AssignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Select(c => c.Id).Should().Equal(eligible.Id);
		result.Failed.Should().BeEquivalentTo([
			new { CaseId = missingId, Reason = BulkAssignFailureReasons.NotFound },
			new { CaseId = otherNation.Id, Reason = BulkAssignFailureReasons.NotFound },
			new { CaseId = terminal.Id, Reason = BulkAssignFailureReasons.TerminalState },
		]);
		(await GetAsync(eligible.Id)).AssignedToId.Should().Be("alice-1");
		(await GetAsync(otherNation.Id)).AssignedToId.Should().BeNull();
		(await GetAsync(terminal.Id)).AssignedToId.Should().BeNull();
	}

	[Fact]
	public async Task Concurrency_conflict_when_reload_shows_case_is_now_assigned_reports_already_assigned()
	{
		var ct = TestContext.Current.CancellationToken;
		var caseId = Ulid.NewUlid().ToString();
		var initial = NewCase(caseId);
		var raced = NewCase(caseId);
		raced.AssignedToId = "bob-2";
		raced.AssignedToName = "Bob";

		var persistence = Substitute.For<ICasePersistence>();
		persistence.GetByIdAsync(caseId, Arg.Any<CancellationToken>()).Returns(initial, raced);
		persistence
			.ReplaceAsync(Arg.Any<Case>(), Arg.Any<CaseCompletionEnvelopeContent?>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(new CaseConcurrencyException(caseId, 0));

		var service = new CaseService(
			new CaseRegistry([BuildType()]),
			persistence,
			NullLogger<CaseService>.Instance,
			_time
		);

		var command = new BulkAssignCommand(
			[caseId],
			"alice-1",
			"Alice",
			"Alice",
			OnlyIfUnassigned: true
		);

		var result = await service.AssignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Should().BeEmpty();
		result.Failed.Should().BeEquivalentTo([
			new { CaseId = caseId, Reason = BulkAssignFailureReasons.AlreadyAssigned },
		]);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Concurrency_conflict_without_competing_assignment_reports_concurrency_conflict(bool onlyIfUnassigned)
	{
		var ct = TestContext.Current.CancellationToken;
		var caseId = Ulid.NewUlid().ToString();
		var initial = NewCase(caseId);
		var stillUnassigned = NewCase(caseId);

		var persistence = Substitute.For<ICasePersistence>();
		persistence.GetByIdAsync(caseId, Arg.Any<CancellationToken>()).Returns(initial, stillUnassigned);
		persistence
			.ReplaceAsync(Arg.Any<Case>(), Arg.Any<CaseCompletionEnvelopeContent?>(), Arg.Any<CancellationToken>())
			.ThrowsAsync(new CaseConcurrencyException(caseId, 0));

		var service = new CaseService(
			new CaseRegistry([BuildType()]),
			persistence,
			NullLogger<CaseService>.Instance,
			_time
		);

		var command = new BulkAssignCommand(
			[caseId],
			"alice-1",
			"Alice",
			"Alice",
			OnlyIfUnassigned: onlyIfUnassigned
		);

		var result = await service.AssignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Should().BeEmpty();
		result.Failed.Should().BeEquivalentTo([
			new { CaseId = caseId, Reason = BulkAssignFailureReasons.ConcurrencyConflict },
		]);
	}

	[Fact]
	public async Task Trims_non_latin_1_actor_and_assignee_names_and_treats_blank_as_null()
	{
		var ct = TestContext.Current.CancellationToken;
		var padded = await SeedAsync();
		var blank = await SeedAsync();

		var service = BuildService();
		await service.AssignManyAsync(
			new BulkAssignCommand([padded.Id], "alice-1", "  Gwŷn Assignee  ", "  Gwŷn Actor  ", OnlyIfUnassigned: true),
			User("alice-1"),
			ct
		);
		await service.AssignManyAsync(
			new BulkAssignCommand([blank.Id], "alice-1", "   ", " \t ", OnlyIfUnassigned: true),
			User("alice-1"),
			ct
		);

		var fetchedPadded = await GetAsync(padded.Id);
		var fetchedBlank = await GetAsync(blank.Id);

		using var scope = new AssertionScope();
		fetchedPadded.Should().BeEquivalentTo(new
		{
			AssignedToName = "Gwŷn Assignee",
			Timeline = new[] { new { PerformedByName = "Gwŷn Actor" } },
		});
		fetchedBlank.Should().BeEquivalentTo(new
		{
			AssignedToName = (string?)null,
			Timeline = new[] { new { PerformedByName = (string?)null } },
		});
	}

	[Fact]
	public async Task Accepts_exact_maximum_bulk_count_and_field_length_boundaries()
	{
		var ct = TestContext.Current.CancellationToken;
		var maxCases = Enumerable.Range(0, CaseService.MaxBulkAssignCount)
			.Select(_ => NewCase(Ulid.NewUlid().ToString()))
			.ToList();
		await _clientFactory.GetCollection<Case>("cases").InsertManyAsync(maxCases, cancellationToken: ct);

		var maxAssigneeId = new string('a', CaseService.MaxAssigneeIdLength);
		var maxAssigneeName = new string('b', CaseService.MaxActorNameLength);
		var maxActorName = new string('c', CaseService.MaxActorNameLength);

		var result = await BuildService().AssignManyAsync(
			new BulkAssignCommand(
				maxCases.Select(c => c.Id).ToList(),
				maxAssigneeId,
				maxAssigneeName,
				maxActorName,
				OnlyIfUnassigned: true
			),
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Should().HaveCount(CaseService.MaxBulkAssignCount);
		result.Failed.Should().BeEmpty();
		result.Assigned[0].Should().BeEquivalentTo(new
		{
			AssignedToId = maxAssigneeId,
			AssignedToName = maxAssigneeName,
		});
	}

	[Fact]
	public async Task Case_with_unregistered_type_and_no_snapshot_fails_as_terminal_state()
	{
		var ct = TestContext.Current.CancellationToken;
		var legacy = await SeedAsync(
			caseType: "retired-type",
			configure: c => c.TemplateSnapshot = null
		);

		var result = await BuildService().AssignManyAsync(
			new BulkAssignCommand([legacy.Id], "alice-1", "Alice Example", "Alice Example", OnlyIfUnassigned: true),
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Assigned.Should().BeEmpty();
		result.Failed.Should().BeEquivalentTo([
			new { CaseId = legacy.Id, Reason = BulkAssignFailureReasons.TerminalState },
		]);
	}

	[Fact]
	public async Task Null_command_throws_argument_null_exception()
	{
		var ct = TestContext.Current.CancellationToken;
		var act = () => BuildService().AssignManyAsync(null!, User("alice-1"), ct);

		await act.Should().ThrowAsync<ArgumentNullException>();
	}

	[Fact]
	public async Task AssignAsync_rejects_over_length_assignee_id()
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

		var result = await service.AssignAsync("c1", overAssigneeId, "Alice", "Alice", User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.Should().BeEquivalentTo(new { IsSuccess = false, FailureCode = CaseActionFailureCode.InvalidAssignment });
		await persistence.DidNotReceive().GetByIdAsync(Arg.Any<string>(), ct);
		await persistence.DidNotReceive().ReplaceAsync(
			Arg.Any<Case>(),
			Arg.Any<CaseCompletionEnvelopeContent?>(),
			ct
		);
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

		var overLimitIds = Enumerable.Range(0, CaseService.MaxBulkAssignCount + 1)
			.Select(_ => Ulid.NewUlid().ToString())
			.ToList();
		var overAssigneeId = new string('a', CaseService.MaxAssigneeIdLength + 1);
		var overName = new string('x', CaseService.MaxActorNameLength + 1);

		var cases = new (BulkAssignCommand Command, ClaimsPrincipal Principal, CaseActionFailureCode Code)[]
		{
			(new BulkAssignCommand(["c1"], "alice-1", "Alice", "Alice"), PrincipalWithout("user:id"), CaseActionFailureCode.MissingActorIdentity),
			(new BulkAssignCommand(["c1"], "alice-1", "Alice", "Alice"), PrincipalWithout("user:nation"), CaseActionFailureCode.NotAuthorized),
			(new BulkAssignCommand(null, "alice-1", "Alice", "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkAssignCommand([], "alice-1", "Alice", "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkAssignCommand(overLimitIds, "alice-1", "Alice", "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkAssignCommand(["c1", "   "], "alice-1", "Alice", "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkAssignCommand(["c1"], "   ", "Alice", "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkAssignCommand(["c1"], overAssigneeId, "Alice", "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkAssignCommand(["c1"], "alice-1", "Alice", overName), User("alice-1"), CaseActionFailureCode.InvalidActor),
			(new BulkAssignCommand(["c1"], "alice-1", overName, "Alice"), User("alice-1"), CaseActionFailureCode.InvalidActor),
		};

		using var scope = new AssertionScope();
		foreach (var (command, principal, expectedCode) in cases)
		{
			var result = await service.AssignManyAsync(command, principal, ct);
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
