using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using NSubstitute;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// End-to-end HTTP tests for <c>POST /cases/{id}/assign</c> against ephemeral MongoDB.
/// </summary>
public class CaseSingleAssignEndpointsTests
{
	private readonly MongoIntegrationFixture _fixture;

	public CaseSingleAssignEndpointsTests(MongoIntegrationFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task Assign_returns_200_with_updated_case_and_no_replay_header()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "singleep", userId: "alice-1");
		using var client = factory.CreateClient();

		var seeded = CaseAssignEndpointTestFactory.NewCsocCase();
		await factory.SeedAsync(seeded, ct);

		var response = await client.PostAsJsonAsync(
			$"/cases/{seeded.Id}/assign",
			new
			{
				assigneeId = "alice-1",
				assigneeName = "Alice Example",
				actorName = "Alice Example",
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(ct));

		using var scope = new AssertionScope();
		response.Headers.Contains(CaseEndpoints.IdempotentReplayHeader).Should().BeFalse();
		body.Should().BeEquivalentTo(new
		{
			Id = seeded.Id,
			AssignedToId = "alice-1",
			AssignedToName = "Alice Example",
			AssignedBy = "alice-1",
		});
		body.AssignedAt.Should().NotBeNull();
		body.Timeline.Should().ContainSingle(e => e.Action == "assigned")
			.Which.Should().BeEquivalentTo(new { PerformedById = "alice-1", PerformedByName = "Alice Example" });
	}

	[Fact]
	public async Task Assign_to_same_user_returns_200_with_idempotent_replay_header_and_no_db_write()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "singleep", userId: "alice-1");
		using var client = factory.CreateClient();

		var seeded = CaseAssignEndpointTestFactory.NewCsocCase(configure: c =>
		{
			c.AssignedToId = "alice-1";
			c.AssignedToName = "Alice Example";
			c.AssignedBy = "alice-1";
		});
		await factory.SeedAsync(seeded, ct);

		var response = await client.PostAsJsonAsync(
			$"/cases/{seeded.Id}/assign",
			new
			{
				assigneeId = "alice-1",
				assigneeName = "Alice Example",
				actorName = "Alice Example",
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(seeded.Id, ct));

		using var scope = new AssertionScope();
		response.Headers.GetValues(CaseEndpoints.IdempotentReplayHeader).Should().Equal("true");
		persisted.Version.Should().Be(0);
		persisted.Timeline.Should().BeEmpty();
	}

	[Theory]
	[InlineData(null, "Alice", "Alice")]
	[InlineData("   ", "Alice", "Alice")]
	public async Task Assign_returns_400_problem_when_assignee_id_is_missing_or_blank(
		string? assigneeId,
		string assigneeName,
		string actorName
	)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "singleep", userId: "alice-1");
		using var client = factory.CreateClient();

		var seeded = CaseAssignEndpointTestFactory.NewCsocCase();
		await factory.SeedAsync(seeded, ct);

		var response = await client.PostAsJsonAsync(
			$"/cases/{seeded.Id}/assign",
			new { assigneeId, assigneeName, actorName },
			ct
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(ct));
		problem.Title.Should().Be("Invalid action");
	}

	[Fact]
	public async Task Assign_returns_400_problem_when_fields_exceed_maximum_length()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "singleep", userId: "alice-1");
		using var client = factory.CreateClient();

		var seeded = CaseAssignEndpointTestFactory.NewCsocCase();
		await factory.SeedAsync(seeded, ct);

		var overAssigneeId = await client.PostAsJsonAsync(
			$"/cases/{seeded.Id}/assign",
			new { assigneeId = new string('a', CaseService.MaxAssigneeIdLength + 1), assigneeName = "Alice", actorName = "Alice" },
			ct
		);
		var overAssigneeName = await client.PostAsJsonAsync(
			$"/cases/{seeded.Id}/assign",
			new { assigneeId = "alice-1", assigneeName = new string('b', CaseService.MaxActorNameLength + 1), actorName = "Alice" },
			ct
		);
		var overActorName = await client.PostAsJsonAsync(
			$"/cases/{seeded.Id}/assign",
			new { assigneeId = "alice-1", assigneeName = "Alice", actorName = new string('c', CaseService.MaxActorNameLength + 1) },
			ct
		);

		using var scope = new AssertionScope();
		overAssigneeId.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		overAssigneeName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		overActorName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Assign_returns_401_when_user_id_header_is_missing()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "singleep", userId: null);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			$"/cases/{Ulid.NewUlid()}/assign",
			new { assigneeId = "alice-1", assigneeName = "Alice" },
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
	}

	[Fact]
	public async Task Assign_returns_403_when_user_nation_header_is_missing()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "singleep", nation: null);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			$"/cases/{Ulid.NewUlid()}/assign",
			new { assigneeId = "alice-1", assigneeName = "Alice" },
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
	}

	[Fact]
	public async Task Assign_returns_404_for_missing_or_cross_nation_case()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "singleep", userId: "alice-1", nation: "ENGLAND");
		using var client = factory.CreateClient();

		var welsh = CaseAssignEndpointTestFactory.NewCsocCase(nation: "WALES");
		await factory.SeedAsync(welsh, ct);

		var missing = await client.PostAsJsonAsync(
			$"/cases/{Ulid.NewUlid()}/assign",
			new { assigneeId = "alice-1", assigneeName = "Alice" },
			ct
		);
		var crossNation = await client.PostAsJsonAsync(
			$"/cases/{welsh.Id}/assign",
			new { assigneeId = "alice-1", assigneeName = "Alice" },
			ct
		);

		using var scope = new AssertionScope();
		missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
		crossNation.StatusCode.Should().Be(HttpStatusCode.NotFound);
	}

	[Fact]
	public async Task Assign_returns_409_for_terminal_case()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "singleep", userId: "alice-1");
		using var client = factory.CreateClient();

		var accepted = CaseAssignEndpointTestFactory.NewCsocCase(configure: c =>
		{
			c.StateId = "ACCEPTED";
			c.IsTerminal = true;
		});
		await factory.SeedAsync(accepted, ct);

		var response = await client.PostAsJsonAsync(
			$"/cases/{accepted.Id}/assign",
			new { assigneeId = "alice-1", assigneeName = "Alice" },
			ct
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Conflict);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(ct));
		problem.Title.Should().Be("Action not allowed");
	}

	[Fact]
	public async Task Assign_maps_concurrency_conflict_to_409_problem()
	{
		var ct = TestContext.Current.CancellationToken;
		var engine = Substitute.For<ICaseService>();
		var caseId = Ulid.NewUlid().ToString();
		engine
			.AssignAsync(
				caseId,
				Arg.Any<string?>(),
				Arg.Any<string?>(),
				Arg.Any<string?>(),
				Arg.Any<ClaimsPrincipal>(),
				Arg.Any<CancellationToken>()
			)
			.Returns(
				CaseActionResult.Failure(
					CaseActionFailureCode.ConcurrencyConflict,
					"Case was modified concurrently. Reload and retry."
				)
			);

		var httpContext = new DefaultHttpContext
		{
			User = new ClaimsPrincipal(new ClaimsIdentity(authenticationType: "test")),
		};

		var result = await CaseEndpoints.Assign(
			caseId,
			new AssignCaseRequest("alice-1", "Alice", "Alice"),
			httpContext,
			engine,
			ct
		);

		var problem = result.Result.Should().BeOfType<ProblemHttpResult>().Subject;
		problem.StatusCode.Should().Be(StatusCodes.Status409Conflict);
	}
}
