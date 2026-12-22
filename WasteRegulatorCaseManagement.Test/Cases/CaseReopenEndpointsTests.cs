using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Mvc;
using MongoDB.Driver;
using NUlid;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>POST /cases/{id}/reopen</c> against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseReopenEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
	[Fact]
	public async Task A_reopened_CSoC_case_can_be_assigned_reassigned_and_unassigned()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitReopenedCSoCCaseAsync(factory, client, cancellationToken, assigneeId: null);

		var assign = await client.PostAsJsonAsync(
			$"/cases/{caseId}/assign",
			new { assigneeId = TestCaseworkerClaims.UserId, assigneeName = "Casey Worker", actorName = "Casey Worker" },
			cancellationToken
		);
		var assigned = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));
		var reassign = await client.PostAsJsonAsync(
			$"/cases/{caseId}/assign",
			new { assigneeId = "alice-1", assigneeName = "Alice Example", actorName = "Casey Worker" },
			cancellationToken
		);
		var reassigned = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));
		var unassign = await client.PostAsJsonAsync(
			$"/cases/{caseId}/unassign",
			new { actorName = "Casey Worker" },
			cancellationToken
		);
		var unassigned = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));

		using var scope = new AssertionScope();
		new[] { assign.StatusCode, reassign.StatusCode, unassign.StatusCode }.Should().AllBeEquivalentTo(HttpStatusCode.OK);
		assigned.Should().BeEquivalentTo(new { StateId = "REOPENED", AssignedToId = TestCaseworkerClaims.UserId, AssignedToName = "Casey Worker" });
		reassigned.Should().BeEquivalentTo(new { StateId = "REOPENED", AssignedToId = "alice-1", AssignedToName = "Alice Example" });
		unassigned.Should().BeEquivalentTo(new
		{
			StateId = "REOPENED",
			IsTerminal = false,
			AssignedToId = (string?)null,
			AssignedToName = (string?)null,
		});
		unassigned.Timeline.Select(e => e.Action).Should().Equal("case-created", "assigned", "assigned", "unassigned");
	}

	[Fact]
	public async Task Reopen_an_accepted_CSoC_case_returns_200_with_the_reopened_case()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var reopenedAt = body.AssignedAt ?? throw new InvalidOperationException("The reopened case has no assignment time.");
		body.Should().BeEquivalentTo(
			new
			{
				Id = caseId,
				CaseType = "CSoC",
				StateId = "REOPENED",
				IsTerminal = false,
				AssignedToId = TestCaseworkerClaims.UserId,
				AssignedToName = "Sam Patel",
				AssignedBy = TestCaseworkerClaims.UserId,
				ClosedById = (string?)null,
				ClosedByName = (string?)null,
				ClosedAt = (DateTime?)null,
				Decision = (IReadOnlyDictionary<string, string>?)null,
				LastModifiedAt = reopenedAt,
				AvailableActions = new[]
				{
					new { ActionId = "cancel", DisplayName = "Cancel" },
					new { ActionId = "close-no-change", DisplayName = "Close with no change" },
				},
			},
			options => options.WithStrictOrdering());
		var timeline = TestAsserts.NotNull(body.Timeline);
		timeline.First().Should().BeEquivalentTo(new
		{
			Action = "reopened",
			ActionDisplayName = "Case reopened",
			Details = new Dictionary<string, string?>
			{
				["fromStateId"] = "ACCEPTED",
				["toStateId"] = "REOPENED",
				["reason"] = ReopenReason,
			},
			PerformedById = TestCaseworkerClaims.UserId,
			PerformedByName = "Sam Patel",
			PerformedAt = reopenedAt,
			StateId = "REOPENED",
		});
		timeline.Select(e => e.Action).Should().Equal("reopened", "case-created");
	}

	[Fact]
	public async Task Reopen_writes_one_reopened_audit_event_with_no_completion_envelope()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);
		var before = await factory.AuditEventsForAsync(caseId, cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var after = await factory.AuditEventsForAsync(caseId, cancellationToken);
		after.Should().HaveCount(before.Count + 1);
		after[^1].Should().BeEquivalentTo(new
		{
			EventType = "reopened",
			Actor = $"user:{TestCaseworkerClaims.UserId}",
			CompletionEnvelope = (CaseCompletionEnvelope?)null,
		});
	}

	[Fact]
	public async Task Reopen_an_open_case_returns_400_and_leaves_it_unchanged()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);

		await AssertReopenRefusedAsync(factory, response, caseId, HttpStatusCode.BadRequest, "SUBMITTED", cancellationToken);
	}

	[Theory]
	[InlineData("CANCELLED")]
	[InlineData("CANCELLED_AFTER_REOPEN")]
	public async Task Reopen_a_case_closed_in_a_state_the_reopen_workflow_does_not_list_returns_409_and_leaves_it_unchanged(string closedState)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitClosedCSoCCaseAsync(client, closedState, cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);

		await AssertReopenRefusedAsync(factory, response, caseId, HttpStatusCode.Conflict, closedState, cancellationToken);
	}

	[Fact]
	public async Task Reopen_a_case_whose_type_has_no_reopen_workflow_returns_400_and_leaves_it_unchanged()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(states: [new CaseState("submitted", "Submitted"), new CaseState("approved", "Approved", IsTerminal: true)]);
		using var client = factory.CreateClient();
		var caseId = Ulid.NewUlid().ToString();
		await factory.SeedAsync(ClosedCase(caseId, CaseType, "approved", "ENGLAND"), cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);

		await AssertReopenRefusedAsync(factory, response, caseId, HttpStatusCode.BadRequest, "approved", cancellationToken);
	}

	[Theory]
	[InlineData("""{ "actorName": "Sam Patel", "actorEmail": "sam.patel@example.gov.uk" }""")]
	[InlineData("""{ "reason": "   ", "actorName": "Sam Patel", "actorEmail": "sam.patel@example.gov.uk" }""")]
	[InlineData("")]
	public async Task Reopen_without_a_reason_returns_400_and_leaves_the_case_unchanged(string body)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);

		var response = await client.PostAsync(
			$"/cases/{caseId}/reopen",
			new StringContent(body, Encoding.UTF8, "application/json"),
			cancellationToken);

		await AssertReopenRefusedAsync(factory, response, caseId, HttpStatusCode.BadRequest, "ACCEPTED", cancellationToken);
	}

	[Theory]
	[InlineData("[]")]
	[InlineData("""{ "reason": 42 }""")]
	public async Task Reopen_with_a_body_that_is_not_a_reopen_request_returns_400_and_leaves_the_case_unchanged(string body)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);

		var response = await client.PostAsync(
			$"/cases/{caseId}/reopen",
			new StringContent(body, Encoding.UTF8, "application/json"),
			cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.Should().BeEquivalentTo(new { StateId = "ACCEPTED", Version = 0 });
	}

	[Theory]
	[InlineData(CaseService.MaxActorNameLength + 1, 0)]
	[InlineData(0, CaseService.MaxActorEmailLength + 1)]
	public async Task Reopen_with_an_actor_field_over_its_limit_returns_400_and_leaves_the_case_unchanged(int nameLength, int emailLength)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/reopen",
			new
			{
				reason = ReopenReason,
				actorName = nameLength == 0 ? "Sam Patel" : new string('n', nameLength),
				actorEmail = emailLength == 0 ? "sam.patel@example.gov.uk" : new string('e', emailLength),
			},
			cancellationToken);

		await AssertReopenRefusedAsync(factory, response, caseId, HttpStatusCode.BadRequest, "ACCEPTED", cancellationToken);
	}

	[Fact]
	public async Task Reopen_a_case_in_another_nation_returns_404_and_leaves_it_unchanged()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: "ENGLAND");
		using var client = factory.CreateClient();
		var caseId = Ulid.NewUlid().ToString();
		await factory.SeedAsync(ClosedCase(caseId, "CSoC", "ACCEPTED", "WALES"), cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.Should().BeEquivalentTo(new { StateId = "ACCEPTED", IsTerminal = true, Version = 0 });
	}

	[Fact]
	public async Task Reopen_a_missing_case_returns_404()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync($"/cases/{Ulid.NewUlid()}/reopen", s_reopenBody, cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
	}

	[Fact]
	public async Task Reopen_without_a_user_id_returns_401_and_leaves_the_case_unchanged()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null);
		using var client = factory.CreateClient();
		var caseId = Ulid.NewUlid().ToString();
		await factory.SeedAsync(ClosedCase(caseId, "CSoC", "ACCEPTED", "ENGLAND"), cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);

		await AssertReopenRefusedAsync(factory, response, caseId, HttpStatusCode.Unauthorized, "ACCEPTED", cancellationToken);
	}

	[Fact]
	public async Task Reopen_without_a_nation_returns_403_and_leaves_the_case_unchanged()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: null);
		using var client = factory.CreateClient();
		var caseId = Ulid.NewUlid().ToString();
		await factory.SeedAsync(ClosedCase(caseId, "CSoC", "ACCEPTED", "ENGLAND"), cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);

		await AssertReopenRefusedAsync(factory, response, caseId, HttpStatusCode.Forbidden, "ACCEPTED", cancellationToken);
	}

	[Fact]
	public async Task Two_simultaneous_reopens_reopen_the_case_once_and_the_second_gets_409()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);
		// Both requests load the case before either saves it.
		var arrived = 0;
		var bothLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		factory.Recording.BeforeReplace = async () =>
		{
			if (Interlocked.Increment(ref arrived) == 2)
			{
				bothLoaded.TrySetResult();
			}
			await bothLoaded.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
		};

		var responses = await Task.WhenAll(
			client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken),
			client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken));

		using var scope = new AssertionScope();
		responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));
		persisted.Should().BeEquivalentTo(new { StateId = "REOPENED", Version = 1 });
		persisted.Timeline.Should().ContainSingle(entry => entry.Action == "reopened");
		(await factory.AuditEventsForAsync(caseId, cancellationToken)).Should().ContainSingle(e => e.EventType == "reopened");
	}

	private static async Task AssertReopenRefusedAsync(
		CaseEndpointsTestFactory factory,
		HttpResponseMessage response,
		string caseId,
		HttpStatusCode expected,
		string stateId,
		CancellationToken cancellationToken)
	{
		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(expected);
		TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken))
			.Status.Should().Be((int)expected);
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));
		persisted.Should().BeEquivalentTo(new { StateId = stateId, Version = 0 });
		persisted.Timeline.Should().NotContain(entry => entry.Action == "reopened");
	}

	// A closed case written straight to the store, with no template snapshot.
	private static Case ClosedCase(string id, string caseType, string stateId, string nation) =>
		new()
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = nation,
			OrgId = "test-org",
			Id = id,
			CaseType = caseType,
			StateId = stateId,
			IsTerminal = true,
			ClosedById = "earlier-caseworker",
			ClosedByName = "Earlier Caseworker",
			ClosedAt = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc),
			SubmittedBy = "test-client",
		};
}
