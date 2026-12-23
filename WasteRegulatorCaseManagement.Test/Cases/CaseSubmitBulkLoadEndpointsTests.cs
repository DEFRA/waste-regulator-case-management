using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Mvc;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>POST /cases</c>: the bulk-load fields (initial state, closure details, original submission time), against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseSubmitBulkLoadEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
	[Fact]
	public async Task Post_starts_a_loaded_case_in_the_supplied_initial_state()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(
			states: [new CaseState("submitted", "Submitted"), new CaseState("accepted", "Accepted", IsTerminal: true)]
		);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = CaseType,
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState = "accepted",
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.StateId.Should().Be("accepted");
		body.IsTerminal.Should().BeTrue();
	}

	[Fact]
	public async Task Post_records_the_closure_details_of_a_case_loaded_in_a_closed_state()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(
			states: [new CaseState("submitted", "Submitted"), new CaseState("accepted", "Accepted", IsTerminal: true)]
		);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = CaseType,
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState = "accepted",
				closedById = "user-1",
				closedByName = "Sam Patel",
				closedAt = "2025-03-10T09:15:00Z",
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.Should().BeEquivalentTo(new
		{
			StateId = "accepted",
			ClosedById = "user-1",
			ClosedByName = "Sam Patel",
			ClosedAt = (DateTime?)new DateTime(2025, 3, 10, 9, 15, 0, DateTimeKind.Utc),
		});
	}

	[Fact]
	public async Task Post_loads_a_closed_case_with_missing_closure_details_left_empty()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(
			states: [new CaseState("submitted", "Submitted"), new CaseState("accepted", "Accepted", IsTerminal: true)]
		);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = CaseType,
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState = "accepted",
				closedAt = "2025-03-10T09:15:00Z",
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.Should().BeEquivalentTo(new
		{
			ClosedById = (string?)null,
			ClosedByName = (string?)null,
			ClosedAt = (DateTime?)new DateTime(2025, 3, 10, 9, 15, 0, DateTimeKind.Utc),
		});
	}

	[Theory]
	[InlineData(null)]
	[InlineData("submitted")]
	public async Task Post_refuses_closure_details_for_a_case_that_starts_open(string? initialState)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(
			states: [new CaseState("submitted", "Submitted"), new CaseState("accepted", "Accepted", IsTerminal: true)]
		);
		using var client = factory.CreateClient();
		var sourceSystemId = Ulid.NewUlid().ToString();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = CaseType,
				sourceSystemId,
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState,
				closedByName = "Sam Patel",
			},
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Be("'closedById', 'closedByName' and 'closedAt' are only accepted for a case that starts in a terminal state.");
		(await factory.AllItemsAsync(cancellationToken)).Should().NotContain(c => c.SourceSystemId == sourceSystemId);
	}

	[Fact]
	public async Task Post_returns_problem_when_the_initial_state_is_not_a_state_of_the_case_type()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = CaseType,
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState = "accepted",
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Contain("initialState");
	}

	[Fact]
	public async Task Post_starts_a_loaded_case_in_the_reopen_workflows_open_state()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = ReopenableCaseType,
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState = "reopened",
			},
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.Should().BeEquivalentTo(new
		{
			StateId = "reopened",
			IsTerminal = false,
			AvailableActions = TestCaseType.ReopenWorkflow().Transitions,
			AssignedToId = (string?)null,
			AssignedToName = (string?)null,
			AssignedAt = (DateTime?)null,
			AssignedBy = (string?)null,
		});
	}

	[Theory]
	[InlineData("cancelled-after-reopen")]
	[InlineData("closed-no-change")]
	public async Task Post_records_the_closure_details_of_a_case_loaded_in_a_closed_reopen_state(string initialState)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = ReopenableCaseType,
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState,
				closedById = "user-1",
				closedByName = "Sam Patel",
				closedAt = "2025-03-10T09:15:00Z",
			},
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.Should().BeEquivalentTo(new
		{
			StateId = initialState,
			IsTerminal = true,
			AvailableActions = Array.Empty<CaseTransition>(),
			ClosedById = "user-1",
			ClosedByName = "Sam Patel",
			ClosedAt = (DateTime?)new DateTime(2025, 3, 10, 9, 15, 0, DateTimeKind.Utc),
		});
	}

	[Fact]
	public async Task Post_refuses_closure_details_for_a_case_that_starts_in_the_reopen_workflows_open_state()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var sourceSystemId = Ulid.NewUlid().ToString();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = ReopenableCaseType,
				sourceSystemId,
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState = "reopened",
				closedById = "user-1",
			},
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Be("'closedById', 'closedByName' and 'closedAt' are only accepted for a case that starts in a terminal state.");
		(await factory.AllItemsAsync(cancellationToken)).Should().NotContain(c => c.SourceSystemId == sourceSystemId);
	}

	[Theory]
	[InlineData("unknown")]
	[InlineData("REOPENED")]
	public async Task Post_refuses_an_initial_state_that_is_in_neither_workflow_of_the_case_type(string initialState)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = ReopenableCaseType,
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				initialState,
			},
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Be($"'initialState' must be a state of case type '{ReopenableCaseType}'.");
	}

	[Theory]
	[InlineData("2024-11-01T10:32:00Z")]
	[InlineData("2024-11-01T10:32:00")]
	[InlineData("2024-11-01T11:32:00+01:00")]
	public async Task Post_keeps_the_original_submission_time_of_a_loaded_case(string createdAt)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = CaseType,
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
				createdAt,
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.SubmittedAt.Should().Be(new DateTime(2024, 11, 1, 10, 32, 0, DateTimeKind.Utc));
	}
}
