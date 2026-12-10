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
/// Unit and MongoDB-backed tests for <see cref="CaseService.UnassignManyAsync"/>.
/// Persistence-backed cases assert against documents re-read from MongoDB
/// (including <c>auditEvents</c> written inside each per-case transaction).
/// </summary>
public class CaseBulkUnassignServiceTests(MongoIntegrationFixture fixture)
	: CaseAssignServiceTestBase(fixture, "bulkunassignsvc")
{

	[Theory]
	[InlineData(1)]
	[InlineData(3)]
	[InlineData(10)]
	public async Task Unassigns_multiple_assigned_cases_and_records_timeline_and_audit_events(int count)
	{
		var ct = TestContext.Current.CancellationToken;
		var seeded = new List<Case>();
		for (var i = 0; i < count; i++)
		{
			seeded.Add(await SeedAssignedAsync());
		}

		var command = new BulkUnassignCommand(
			seeded.Select(c => c.Id).ToList(),
			"Alice Example"
		);

		var result = await BuildService().UnassignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Unassigned.Should().HaveCount(count);
		result.Failed.Should().BeEmpty();

		foreach (var item in seeded)
		{
			var fetched = await GetAsync(item.Id);
			fetched.Should().BeEquivalentTo(new
			{
				AssignedToId = (string?)null,
				AssignedToName = (string?)null,
				AssignedAt = (DateTime?)null,
				AssignedBy = (string?)null,
				LastModifiedAt = TickedNow,
				Version = 1,
			});

			var entry = fetched.Timeline.Should().ContainSingle().Subject;
			entry.Should().BeEquivalentTo(new
			{
				Action = "unassigned",
				ActionDisplayName = "Unassigned",
				PerformedAt = TickedNow,
				PerformedById = "alice-1",
				PerformedByName = "Alice Example",
				StateId = "submitted",
			});
			entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?>
			{
				["previousAssigneeId"] = "alice-1",
				["previousAssigneeName"] = "Alice Example",
			});
		}

		var auditCount = await ClientFactory
			.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName)
			.CountDocumentsAsync(FilterDefinition<AuditEvent>.Empty, cancellationToken: ct);
		auditCount.Should().Be(count);
	}

	[Fact]
	public async Task Deduplicates_repeated_case_ids_preserving_order()
	{
		var ct = TestContext.Current.CancellationToken;
		var first = await SeedAssignedAsync();
		var second = await SeedAssignedAsync();

		var command = new BulkUnassignCommand(
			[first.Id, $"  {first.Id}  ", second.Id, first.Id],
			"Alice Example"
		);

		var result = await BuildService().UnassignManyAsync(command, User("alice-1"), ct);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Unassigned.Select(c => c.Id).Should().Equal(first.Id, second.Id);
		result.Failed.Should().BeEmpty();
		(await GetAsync(first.Id)).Timeline.Should().ContainSingle();
		(await GetAsync(second.Id)).Timeline.Should().ContainSingle();

		var auditCount = await ClientFactory
			.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName)
			.CountDocumentsAsync(FilterDefinition<AuditEvent>.Empty, cancellationToken: ct);
		auditCount.Should().Be(2);
	}

	[Fact]
	public async Task Already_unassigned_case_is_idempotent_no_op_without_writes()
	{
		var ct = TestContext.Current.CancellationToken;
		var open = await SeedAsync();

		var result = await BuildService().UnassignManyAsync(
			new BulkUnassignCommand([open.Id], "Alice Example"),
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Unassigned.Select(c => c.Id).Should().Equal(open.Id);
		result.Failed.Should().BeEmpty();

		var fetched = await GetAsync(open.Id);
		fetched.Version.Should().Be(0);
		fetched.Timeline.Should().BeEmpty();

		var auditCount = await ClientFactory
			.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName)
			.CountDocumentsAsync(FilterDefinition<AuditEvent>.Empty, cancellationToken: ct);
		auditCount.Should().Be(0);
	}

	[Fact]
	public async Task Partial_success_when_mixed_eligible_idempotent_and_ineligible_cases()
	{
		var ct = TestContext.Current.CancellationToken;
		var assigned = await SeedAssignedAsync();
		var alreadyOpen = await SeedAsync();
		var missingId = Ulid.NewUlid().ToString();
		var otherNation = await SeedAssignedAsync(nation: "WALES");
		var concluded = await SeedAssignedAsync(stateId: "approved");
		var legacy = await SeedAssignedAsync(
			caseType: "retired-type",
			configure: c => c.TemplateSnapshot = null
		);

		var result = await BuildService().UnassignManyAsync(
			new BulkUnassignCommand(
				[assigned.Id, alreadyOpen.Id, missingId, otherNation.Id, concluded.Id, legacy.Id],
				"Alice Example"
			),
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Unassigned.Select(c => c.Id).Should().Equal(assigned.Id, alreadyOpen.Id);
		result.Failed.Should().BeEquivalentTo([
			new { CaseId = missingId, Reason = BulkUnassignFailureReasons.NotFound },
			new { CaseId = otherNation.Id, Reason = BulkUnassignFailureReasons.NotFound },
			new { CaseId = concluded.Id, Reason = BulkUnassignFailureReasons.TerminalState },
			new { CaseId = legacy.Id, Reason = BulkUnassignFailureReasons.TerminalState },
		]);

		(await GetAsync(assigned.Id)).AssignedToId.Should().BeNull();
		(await GetAsync(otherNation.Id)).AssignedToId.Should().Be("alice-1");
		(await GetAsync(concluded.Id)).AssignedToId.Should().Be("alice-1");
		(await GetAsync(legacy.Id)).AssignedToId.Should().Be("alice-1");
	}

	[Fact]
	public async Task Unassigns_case_assigned_to_another_same_nation_caseworker_and_records_previous_assignee()
	{
		var ct = TestContext.Current.CancellationToken;
		var seeded = await SeedAsync(configure: c =>
		{
			c.AssignedToId = "bob-2";
			c.AssignedToName = "Bob Other";
			c.AssignedAt = InitialNow;
			c.AssignedBy = "bob-2";
		});

		var result = await BuildService().UnassignManyAsync(
			new BulkUnassignCommand([seeded.Id], "Alice Example"),
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Unassigned.Select(c => c.Id).Should().Equal(seeded.Id);
		result.Failed.Should().BeEmpty();

		var fetched = await GetAsync(seeded.Id);
		var entry = fetched.Timeline.Should().ContainSingle().Subject;
		entry.Should().BeEquivalentTo(new
		{
			Action = "unassigned",
			PerformedById = "alice-1",
			PerformedByName = "Alice Example",
		});
		entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?>
		{
			["previousAssigneeId"] = "bob-2",
			["previousAssigneeName"] = "Bob Other",
		});
	}

	[Fact]
	public async Task Concurrency_conflict_records_failure_without_aborting_remaining_cases()
	{
		var ct = TestContext.Current.CancellationToken;
		var failingId = Ulid.NewUlid().ToString();
		var succeedingId = Ulid.NewUlid().ToString();
		var failingCase = NewAssignedCase(failingId);
		var succeedingCase = NewAssignedCase(succeedingId);

		var persistence = Substitute.For<ICasePersistence>();
		persistence.GetByIdAsync(failingId, Arg.Any<CancellationToken>()).Returns(failingCase);
		persistence.GetByIdAsync(succeedingId, Arg.Any<CancellationToken>()).Returns(succeedingCase);
		persistence
			.ReplaceAsync(
				Arg.Is<Case>(c => c.Id == failingId),
				Arg.Any<CaseCompletionEnvelopeContent?>(),
				Arg.Any<CancellationToken>()
			)
			.ThrowsAsync(new CaseConcurrencyException(failingId, 0));

		var service = new CaseService(
			new CaseRegistry([BuildType()]),
			persistence,
			NullLogger<CaseService>.Instance,
			Time
		);

		var result = await service.UnassignManyAsync(
			new BulkUnassignCommand([failingId, succeedingId], "Alice"),
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Unassigned.Select(c => c.Id).Should().Equal(succeedingId);
		result.Failed.Should().BeEquivalentTo([
			new { CaseId = failingId, Reason = BulkUnassignFailureReasons.ConcurrencyConflict },
		]);
	}

	[Fact]
	public async Task Trims_non_latin_1_actor_name_and_treats_blank_as_null()
	{
		var ct = TestContext.Current.CancellationToken;
		var padded = await SeedAssignedAsync();
		var blank = await SeedAssignedAsync();

		var service = BuildService();
		await service.UnassignManyAsync(
			new BulkUnassignCommand([padded.Id], "  Gwŷn Actor  "),
			User("alice-1"),
			ct
		);
		await service.UnassignManyAsync(
			new BulkUnassignCommand([blank.Id], " \t "),
			User("alice-1"),
			ct
		);

		var fetchedPadded = await GetAsync(padded.Id);
		var fetchedBlank = await GetAsync(blank.Id);

		using var scope = new AssertionScope();
		fetchedPadded.Timeline.Should().ContainSingle()
			.Which.PerformedByName.Should().Be("Gwŷn Actor");
		fetchedBlank.Timeline.Should().ContainSingle()
			.Which.PerformedByName.Should().BeNull();
	}

	[Fact]
	public async Task Accepts_exact_maximum_bulk_count_and_field_length_boundaries()
	{
		var ct = TestContext.Current.CancellationToken;
		var maxCaseId = new string('i', CaseService.MaxCaseIdLength);
		var maxCases = Enumerable.Range(0, CaseService.MaxBulkUnassignCount)
			.Select(i => NewAssignedCase(i == 0 ? maxCaseId : Ulid.NewUlid().ToString()))
			.ToList();
		await ClientFactory.GetCollection<Case>("cases").InsertManyAsync(maxCases, cancellationToken: ct);

		var maxActorName = new string('c', CaseService.MaxActorNameLength);

		var result = await BuildService().UnassignManyAsync(
			new BulkUnassignCommand(maxCases.Select(c => c.Id).ToList(), maxActorName),
			User("alice-1"),
			ct
		);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue(result.Message);
		result.Unassigned.Should().HaveCount(CaseService.MaxBulkUnassignCount);
		result.Failed.Should().BeEmpty();
		result.Unassigned[0].AssignedToId.Should().BeNull();
		(await GetAsync(maxCaseId)).Timeline.Should().ContainSingle()
			.Which.PerformedByName.Should().Be(maxActorName);
	}

	[Fact]
	public async Task Null_command_throws_argument_null_exception()
	{
		var ct = TestContext.Current.CancellationToken;
		var act = () => BuildService().UnassignManyAsync(null!, User("alice-1"), ct);

		await act.Should().ThrowAsync<ArgumentNullException>();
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

		var overLimitIds = Enumerable.Range(0, CaseService.MaxBulkUnassignCount + 1)
			.Select(_ => Ulid.NewUlid().ToString())
			.ToList();
		var overCaseId = new string('i', CaseService.MaxCaseIdLength + 1);
		var overName = new string('x', CaseService.MaxActorNameLength + 1);

		var cases = new (BulkUnassignCommand Command, ClaimsPrincipal Principal, CaseActionFailureCode Code)[]
		{
			(new BulkUnassignCommand(["c1"], "Alice"), PrincipalWithout("user:id"), CaseActionFailureCode.MissingActorIdentity),
			(new BulkUnassignCommand(["c1"], "Alice"), PrincipalWithout("user:nation"), CaseActionFailureCode.NotAuthorized),
			(new BulkUnassignCommand(null, "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkUnassignCommand([], "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkUnassignCommand(overLimitIds, "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkUnassignCommand(["c1", "   "], "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkUnassignCommand([overCaseId], "Alice"), User("alice-1"), CaseActionFailureCode.InvalidAssignment),
			(new BulkUnassignCommand(["c1"], overName), User("alice-1"), CaseActionFailureCode.InvalidActor),
		};

		using var scope = new AssertionScope();
		foreach (var (command, principal, expectedCode) in cases)
		{
			var result = await service.UnassignManyAsync(command, principal, ct);
			result.Should().BeEquivalentTo(new { IsSuccess = false, FailureCode = expectedCode });
		}

		await persistence.DidNotReceive().GetByIdAsync(Arg.Any<string>(), ct);
		await persistence.DidNotReceive().ReplaceAsync(
			Arg.Any<Case>(),
			Arg.Any<CaseCompletionEnvelopeContent?>(),
			ct
		);
	}

	private static Case NewAssignedCase(string id, string nation = "ENGLAND", string caseType = CaseType)
	{
		var caseRecord = NewCase(id, nation, caseType);
		caseRecord.AssignedToId = "alice-1";
		caseRecord.AssignedToName = "Alice Example";
		caseRecord.AssignedAt = InitialNow;
		caseRecord.AssignedBy = "alice-1";
		return caseRecord;
	}

	private Task<Case> SeedAssignedAsync(
		string stateId = "submitted",
		string nation = "ENGLAND",
		string caseType = CaseType,
		Action<Case>? configure = null
	) =>
		SeedAsync(
			stateId,
			nation,
			caseType,
			c =>
			{
				c.AssignedToId = "alice-1";
				c.AssignedToName = "Alice Example";
				c.AssignedAt = InitialNow;
				c.AssignedBy = "alice-1";
				configure?.Invoke(c);
			}
		);
}
