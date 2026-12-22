using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>POST /cases/{id}/unassign</c> against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseSingleUnassignEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
	/// <summary>
	/// Every terminal state the case management types declare. A hand-crafted
	/// POST to a closed case must be refused by the API itself, not only by
	/// the front end hiding the button.
	/// </summary>
	private static readonly CaseState[] TerminalStateMachine =
	[
		new("submitted", "Submitted"),
		new("withdrawn", "Withdrawn", IsTerminal: true),
		new("approved", "Approved", IsTerminal: true),
		new("rejected", "Rejected", IsTerminal: true),
	];

	[Fact]
	public async Task Unassign_maps_concurrency_conflict_to_a_409_problem()
	{
		// Covers ToHttpResult's ConcurrencyConflict switch arm, which shares
		// its target (409, "Action not allowed") with TerminalState but is
		// a distinct pattern in the `or` combinator and so needs its own
		// exercise for full branch coverage. A real optimistic-concurrency
		// race is already proven at the CaseService level (see
		// CaseServiceTests' RacingPersistence); this only needs to
		// confirm the endpoint maps the failure code correctly.
		var cancellationToken = TestContext.Current.CancellationToken;
		var engine = Substitute.For<ICaseService>();
		var caseId = Ulid.NewUlid().ToString();
		engine
			.UnassignAsync(
				caseId,
				Arg.Any<string?>(),
				Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
				Arg.Any<CancellationToken>()
			)
			.Returns(
				CaseActionResult.Failure(
					CaseActionFailureCode.ConcurrencyConflict,
					"Case was modified concurrently. Reload and retry."
				)
			);

		var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
		{
			User = new System.Security.Claims.ClaimsPrincipal(
				new System.Security.Claims.ClaimsIdentity(authenticationType: "test")
			),
		};

		var result = await CaseEndpoints.Unassign(
			caseId, body: null, httpContext, engine, cancellationToken);

		var problem = result.Result.Should().BeOfType<ProblemHttpResult>().Subject;
		problem.StatusCode.Should().Be(Microsoft.AspNetCore.Http.StatusCodes.Status409Conflict);
	}

	[Fact]
	public async Task Unassign_clears_assignment_when_actor_has_assign_role()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "actor-1");
		using var client = factory.CreateClient();

		var id = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = id,
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
				AssignedToId = "alice-1",
				AssignedToName = "Alice",
				AssignedAt = new DateTime(2026, 4, 27, 9, 0, 0, DateTimeKind.Utc),
				AssignedBy = "earlier-actor",
			},
			cancellationToken
		);

		var response = await client.PostAsync(
			$"/cases/{id}/unassign",
			content: null,
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.Should().BeEquivalentTo(
			new
			{
				AssignedToId = (string?)null,
				AssignedToName = (string?)null,
				AssignedAt = (DateTime?)null,
				AssignedBy = (string?)null,
			}
		);
	}

	[Fact]
	public async Task Unassign_records_the_actor_name_from_the_body_on_the_timeline()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "actor-1");
		using var client = factory.CreateClient();
		var id = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = id,
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
				AssignedToId = "alice-1",
				AssignedToName = "Alice",
			},
			cancellationToken
		);

		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/unassign",
			new { actorName = "Gwŷn Caseworker" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var persisted = await factory.Persistence.GetByIdAsync(id, cancellationToken);
		persisted!.Timeline.Should().ContainSingle(e => e.Action == "unassigned")
			.Which.Should().BeEquivalentTo(new { PerformedById = "actor-1", PerformedByName = "Gwŷn Caseworker" });
	}

	[Fact]
	public async Task Unassign_returns_400_for_a_malformed_body()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsync(
			$"/cases/{Ulid.NewUlid()}/unassign",
			new StringContent("{ \"actorName\": ", Encoding.UTF8, "application/json"),
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Unassign_succeeds_for_caller_with_only_standard_role()
	{
		// RA-323: every caseworker holds the same role.
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "alice-1");
		using var client = factory.CreateClient();

		var id = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = id,
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
				AssignedToId = "alice-1",
			},
			cancellationToken
		);

		var response = await client.PostAsync(
			$"/cases/{id}/unassign",
			content: null,
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
	}

	[Fact]
	public async Task Unassign_already_unassigned_sets_idempotent_replay_header_and_does_not_persist()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "actor-1");
		using var client = factory.CreateClient();

		var id = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = id,
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);

		var response = await client.PostAsync(
			$"/cases/{id}/unassign",
			content: null,
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		response.Headers.TryGetValues("X-Idempotent-Replay", out var values).Should().BeTrue();
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(id, cancellationToken));

		using var scope = new AssertionScope();
		values.Should().Equal("true");
		persisted.Should().BeEquivalentTo(new { Version = 0 });
	}

	// ---- RA-358: assignment endpoints refuse a closed (terminal) case ----

	[Theory]
	[InlineData("withdrawn")]
	[InlineData("approved")]
	[InlineData("rejected")]
	public async Task Unassign_returns_409_problem_when_case_is_terminal(string stateId)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "actor-1", states: TerminalStateMachine);
		using var client = factory.CreateClient();

		var id = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = id,
				CaseType = CaseType,
				StateId = stateId,
				SubmittedBy = "test-client",
				AssignedToId = "alice-1",
				AssignedToName = "Alice Example",
				AssignedAt = new DateTime(2026, 4, 27, 9, 0, 0, DateTimeKind.Utc),
				AssignedBy = "earlier-actor",
			},
			cancellationToken
		);

		var response = await client.PostAsync(
			$"/cases/{id}/unassign",
			content: null,
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Conflict);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(id, cancellationToken));

		using var scope = new AssertionScope();
		response.Headers.Contains("X-Idempotent-Replay").Should().BeFalse();
		problem.Should().BeEquivalentTo(new { Title = "Action not allowed", Status = 409 });
		problem.Detail.Should().NotContain(id.ToString());
		persisted.Should().BeEquivalentTo(
			new
			{
				AssignedToId = "alice-1",
				Version = 0,
				Timeline = Array.Empty<CaseTimelineEntry>(),
			}
		);
	}

	[Fact]
	public async Task Assign_still_succeeds_when_case_is_not_in_a_terminal_state()
	{
		// Regression guard for the RA-358 terminal check: the normal
		// assignment path through the same state machine is untouched.
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "actor-1", states: TerminalStateMachine);
		using var client = factory.CreateClient();

		var id = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = id,
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);

		var assign = await client.PostAsJsonAsync(
			"/cases/assign",
			new { caseIds = new[] { id }, assigneeId = "alice-1", assigneeName = "Alice Example" },
			cancellationToken
		);
		var assignBody = TestAsserts.NotNull(
			await assign.Content.ReadFromJsonAsync<BulkAssignCasesResponse>(cancellationToken)
		);

		var unassign = await client.PostAsync(
			$"/cases/{id}/unassign",
			content: null,
			cancellationToken
		);

		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(id, cancellationToken));

		using var scope = new AssertionScope();
		assign.StatusCode.Should().Be(HttpStatusCode.OK);
		assignBody.Assigned.Should().BeEquivalentTo([new { Id = id, AssignedToId = "alice-1" }]);
		assignBody.Failed.Should().BeEmpty();
		unassign.StatusCode.Should().Be(HttpStatusCode.OK);
		unassign.Headers.Contains("X-Idempotent-Replay").Should().BeFalse();
		persisted.AssignedToId.Should().BeNull();
	}
}
