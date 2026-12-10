using System.Security.Claims;
using AwesomeAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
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
public class CaseSingleAssignServiceTests(MongoIntegrationFixture fixture)
	: CaseAssignServiceTestBase(fixture, "singlesvc")
{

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
			AssignedAt = TickedNow,
			AssignedBy = "alice-1",
			LastModifiedAt = TickedNow,
			Version = 1,
		});

		var entry = fetched.Timeline.Should().ContainSingle().Subject;
		entry.Should().BeEquivalentTo(new
		{
			Action = "assigned",
			ActionDisplayName = "Assigned",
			PerformedAt = TickedNow,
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

		var auditCount = await ClientFactory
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
			c.AssignedAt = InitialNow;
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
		seeded.AssignedAt = InitialNow;
		seeded.AssignedBy = "alice-1";

		var persistence = Substitute.For<ICasePersistence>();
		persistence.GetByIdAsync(seeded.Id, Arg.Any<CancellationToken>()).Returns(seeded);

		var service = new CaseService(
			new CaseRegistry([BuildType()]),
			persistence,
			NullLogger<CaseService>.Instance,
			Time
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
			Time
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
			Time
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
}
