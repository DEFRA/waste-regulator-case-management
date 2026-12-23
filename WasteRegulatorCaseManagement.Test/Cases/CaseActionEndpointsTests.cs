using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using NUlid;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Mongo;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>POST /cases/{id}/actions/{actionId}</c> against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseActionEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
	[Fact]
	public async Task Cancel_without_a_reason_is_rejected_and_leaves_the_case_submitted()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00125", cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/cancel",
			new { decision = new { } },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		(await response.Content.ReadAsStringAsync(cancellationToken)).Should().Contain("requires decision field 'reason'");
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));
		persisted.StateId.Should().Be("SUBMITTED");
	}

	[Fact]
	public async Task Cancel_with_a_reason_records_the_decision_on_the_case_and_its_timeline()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00126", cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/cancel",
			new { decision = new { reason = "Submitted against the wrong obligation year." }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.StateId.Should().Be("CANCELLED");
		body.IsTerminal.Should().BeTrue();
		TestAsserts.NotNull(body.Decision)["reason"].Should().Be("Submitted against the wrong obligation year.");
		ArgumentNullException.ThrowIfNull(body.Timeline);
		var stateChange = body.Timeline.Should().ContainSingle(e => e.Action == "state-changed").Subject;
		stateChange.Details["decision.reason"].Should().Be("Submitted against the wrong obligation year.");
		stateChange.PerformedByName.Should().Be("Casey Worker");
	}

	[Fact]
	public async Task Intake_and_cancel_each_record_an_audit_event_with_the_case_before_and_after()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "alice-1");
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00129", cancellationToken);
		await factory.AssignInStoreAsync(caseId, "alice-1", cancellationToken);

		await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/cancel",
			new { decision = new { reason = "Duplicate submission." }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		var auditEvents = await factory
			.Services.GetRequiredService<IMongoDbClientFactory>()
			.GetCollection<AuditEvent>("auditEvents")
			.Find(e => e.EntityId == $"case_{caseId}")
			.SortBy(e => e.Sequence)
			.ToListAsync(cancellationToken);
		auditEvents.Should().SatisfyRespectively(
			created =>
			{
				created.Operation.Should().Be("insert");
				created.EventType.Should().Be("case-created");
				created.Actor.Should().Be("service:test-client");
				created.Entity.Should().Be("case");
				created.SchemaVersion.Should().Be("case.v1.0");
				created.Before.Should().BeNull();
				ArgumentNullException.ThrowIfNull(created.After);
				created.After["stateId"].AsString.Should().Be("SUBMITTED");
			},
			cancelled =>
			{
				cancelled.Operation.Should().Be("update");
				cancelled.EventType.Should().Be("state-changed");
				cancelled.Actor.Should().Be("user:alice-1");
				cancelled.Version.Should().Be(1);
				ArgumentNullException.ThrowIfNull(cancelled.Before);
				ArgumentNullException.ThrowIfNull(cancelled.After);
				cancelled.Before["stateId"].AsString.Should().Be("SUBMITTED");
				cancelled.After["stateId"].AsString.Should().Be("CANCELLED");
			}
		);
	}

	[Theory]
	[InlineData(null)]
	[InlineData("someone-else")]
	public async Task Action_by_a_caller_the_case_is_not_assigned_to_returns_409_and_leaves_the_case_submitted(string? assigneeId)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		if (assigneeId is not null)
		{
			await factory.AssignInStoreAsync(caseId, assigneeId, cancellationToken);
		}

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Conflict);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Title.Should().Be("Not assigned to caller");
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.Should().BeEquivalentTo(new { StateId = "SUBMITTED", IsTerminal = false, Version = 0 });
	}

	[Fact]
	public async Task Accept_is_applied_without_a_decision()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00127", cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.StateId.Should().Be("ACCEPTED");
		body.Decision.Should().BeNull();
	}

	[Fact]
	public async Task Accepted_case_is_returned_unassigned_with_who_closed_it()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var expected = new
		{
			Id = caseId,
			AssignedToId = (string?)null,
			AssignedToName = (string?)null,
			ClosedById = TestCaseworkerClaims.UserId,
			ClosedByName = "Casey Worker",
		};
		var detail = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseResponse>($"/cases/{caseId}", cancellationToken));
		detail.Should().BeEquivalentTo(expected);
		detail.ClosedAt.Should().NotBeNull();
		TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?isTerminal=true", cancellationToken))
			.Items.Should().ContainSingle(i => i.Id == caseId)
			.Which.Should().BeEquivalentTo(new
			{
				expected.Id,
				expected.AssignedToId,
				expected.AssignedToName,
				expected.ClosedById,
				expected.ClosedByName,
				detail.ClosedAt,
			});
	}

	[Theory]
	[InlineData("[]")]
	[InlineData("""{ "decision": "Submitted in error." }""")]
	[InlineData("""{ "decision": { "reason": 42 } }""")]
	public async Task Action_rejects_a_body_that_is_not_a_decision_object(string body)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);

		var response = await client.PostAsync(
			$"/cases/{caseId}/actions/cancel",
			new StringContent(body, Encoding.UTF8, "application/json"),
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Accept_with_a_body_that_has_no_decision_is_applied()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{caseId}/actions/accept", new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" }, cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken))
			.StateId.Should().Be("ACCEPTED");
	}

	[Fact]
	public async Task Accept_writes_a_completion_envelope_with_the_accepted_status_and_the_deciding_user()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "ae5cf737-333a-4af0-8d91-18f7768ceb96");
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00130", cancellationToken);
		await factory.AssignInStoreAsync(caseId, "ae5cf737-333a-4af0-8d91-18f7768ceb96", cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var envelope = await factory.LatestCompletionEnvelopeAsync(cancellationToken);
		envelope.CaseId.Should().Be(caseId);
		envelope.StateId.Should().Be("ACCEPTED");
		envelope.Payload["status"].AsString.Should().Be("Accepted");
		envelope.Payload["reason"].IsBsonNull.Should().BeTrue();
		var user = envelope.Payload["user"].AsBsonDocument;
		user["id"].AsString.Should().Be("ae5cf737-333a-4af0-8d91-18f7768ceb96");
		user["email"].AsString.Should().Be("caseworker@regulator.example");
		user["name"].AsString.Should().Be("Casey Worker");
	}

	[Fact]
	public async Task Accept_writes_a_trimmed_non_latin_1_actor_name_and_email_to_the_timeline_and_completion_envelope()
	{
		// A name outside Latin-1 cannot travel in a header, which is why it
		// moved into the body; this proves it survives JSON, the BSON
		// completion envelope and the timeline intact, with padding removed.
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00136", cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "  Gwŷn Caseworker  ", actorEmail = " gwŷn@regulator.example " },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var envelope = await factory.LatestCompletionEnvelopeAsync(cancellationToken);
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));

		using var scope = new AssertionScope();
		var user = envelope.Payload["user"].AsBsonDocument;
		user["name"].AsString.Should().Be("Gwŷn Caseworker");
		user["email"].AsString.Should().Be("gwŷn@regulator.example");
		persisted.Timeline.Should().ContainSingle(e => e.Action == "state-changed")
			.Which.PerformedByName.Should().Be("Gwŷn Caseworker");
	}

	[Fact]
	public async Task Accept_with_an_actor_name_over_the_limit_returns_400_and_leaves_the_case_submitted()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00137", cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = new string('x', CaseService.MaxActorNameLength + 1), actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.StateId.Should().Be("SUBMITTED");
	}

	[Fact]
	public async Task Cancel_writes_a_completion_envelope_with_the_cancelled_status_and_reason()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00131", cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/cancel",
			new { decision = new { reason = "Submitted against the wrong obligation year." }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		var envelope = await factory.LatestCompletionEnvelopeAsync(cancellationToken);
		envelope.Payload["status"].AsString.Should().Be("Cancelled");
		envelope.Payload["reason"].AsString.Should().Be("Submitted against the wrong obligation year.");
	}

	[Fact]
	public async Task Accept_succeeds_without_calling_any_source_system()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00132", cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.StateId.Should().Be("ACCEPTED");
	}

	[Fact]
	public async Task Accept_by_a_caller_without_an_email_returns_400_and_leaves_the_case_submitted()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00135", cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.StateId.Should().Be("SUBMITTED");
	}

	[Fact]
	public async Task A_reopened_CSoC_case_offers_only_cancel_and_close_no_change_and_refuses_accept()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitReopenedCSoCCaseAsync(factory, client, cancellationToken);

		var detail = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseResponse>($"/cases/{caseId}", cancellationToken));
		var accept = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);
		var acceptProblem = await accept.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken);

		using var scope = new AssertionScope();
		detail.AvailableActions.Should().BeEquivalentTo(
			[
				new { ActionId = "cancel", DisplayName = "Cancel" },
				new { ActionId = "close-no-change", DisplayName = "Close with no change" },
			],
			options => options.WithStrictOrdering());
		accept.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		TestAsserts.NotNull(acceptProblem).Detail.Should().Be(
			$"Action 'accept' moves cases from 'SUBMITTED', but {caseId} is in 'REOPENED'.");
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.Should().BeEquivalentTo(new { StateId = "REOPENED", IsTerminal = false, AssignedToId = TestCaseworkerClaims.UserId });
	}

	[Theory]
	[InlineData("cancel", null)]
	[InlineData("cancel", "  ")]
	[InlineData("close-no-change", null)]
	[InlineData("close-no-change", "  ")]
	public async Task A_reopened_CSoC_case_action_without_a_reason_returns_400_and_leaves_the_case_reopened(string actionId, string? reason)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitReopenedCSoCCaseAsync(factory, client, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/{actionId}",
			reason is null
				? new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" }
				: (object)new { decision = new { reason }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken))
			.Detail.Should().Be($"Action '{actionId}' requires decision field 'reason'.");
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.Should().BeEquivalentTo(new { StateId = "REOPENED", IsTerminal = false, Version = 0 });
	}

	[Theory]
	[InlineData("cancel", null)]
	[InlineData("cancel", "someone-else")]
	[InlineData("close-no-change", null)]
	[InlineData("close-no-change", "someone-else")]
	public async Task A_reopened_CSoC_case_action_by_anyone_but_the_assignee_returns_409_and_leaves_the_case_reopened(string actionId, string? assigneeId)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitReopenedCSoCCaseAsync(factory, client, cancellationToken, assigneeId);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/{actionId}",
			new { decision = new { reason = "Evidence checked again" }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Conflict);
		TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken))
			.Title.Should().Be("Not assigned to caller");
		TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken))
			.Should().BeEquivalentTo(new { StateId = "REOPENED", IsTerminal = false, Version = 0 });
	}

	[Fact]
	public async Task Cancel_on_a_reopened_CSoC_case_closes_it_and_writes_a_cancelled_completion_envelope()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitReopenedCSoCCaseAsync(factory, client, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/cancel",
			new { decision = new { reason = "Producer's evidence found to be invalid on audit" }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.Should().BeEquivalentTo(new
		{
			StateId = "CANCELLED_AFTER_REOPEN",
			IsTerminal = true,
			AvailableActions = Array.Empty<object>(),
			AssignedToId = (string?)null,
			AssignedToName = (string?)null,
			ClosedById = TestCaseworkerClaims.UserId,
			ClosedByName = "Casey Worker",
		});
		body.ClosedAt.Should().NotBeNull();
		var envelope = TestAsserts.NotNull(
			(await factory.AuditEventsForAsync(caseId, cancellationToken)).Should().ContainSingle(e => e.CompletionEnvelope != null)
				.Subject.CompletionEnvelope);
		envelope.Should().BeEquivalentTo(new
		{
			CaseId = caseId,
			CaseType = "CSoC",
			StateId = "CANCELLED_AFTER_REOPEN",
		});
		envelope.Payload["status"].AsString.Should().Be("Cancelled");
		envelope.Payload["reason"].AsString.Should().Be("Producer's evidence found to be invalid on audit");
	}

	[Fact]
	public async Task Close_no_change_on_a_reopened_CSoC_case_closes_it_and_writes_no_completion_envelope()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitReopenedCSoCCaseAsync(factory, client, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/close-no-change",
			new { decision = new { reason = "Evidence checked again" }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.Should().BeEquivalentTo(new
		{
			StateId = "CLOSED_NO_CHANGE",
			IsTerminal = true,
			AvailableActions = Array.Empty<object>(),
			AssignedToId = (string?)null,
			AssignedToName = (string?)null,
			ClosedById = TestCaseworkerClaims.UserId,
			ClosedByName = "Casey Worker",
		});
		body.ClosedAt.Should().NotBeNull();
		(await factory.AuditEventsForAsync(caseId, cancellationToken)).Should().BeEquivalentTo(
			[
				new { EventType = "case-created", CompletionEnvelope = (CaseCompletionEnvelope?)null },
				new { EventType = "state-changed", CompletionEnvelope = (CaseCompletionEnvelope?)null },
			],
			options => options.WithStrictOrdering());
	}

	// ----------------------------------------------------------------
	// ADR-0005: mutation endpoints no longer gate on who submitted the
	// item — every mutation handler must reach the engine regardless of
	// submitter, since authorization is the frontend's responsibility now.
	// ----------------------------------------------------------------

	public static IEnumerable<TheoryDataRow<string, string, string?>> MutationCases() =>
		new TheoryDataRow<string, string, string?>[]
		{
			new("POST", "/cases/{id}/actions/approve", null)
			{
				TestDisplayName = "ApplyAction",
			},
			new("POST", "/cases/{id}/unassign", null) { TestDisplayName = "Unassign" },
			new("POST", "/cases/{id}/notes", "anything")
			{
				TestDisplayName = "AddNote",
			},
		};

	[Theory]
	[MemberData(nameof(MutationCases))]
	public async Task Mutation_operates_on_item_regardless_of_submitter(
		string method,
		string pathTemplate,
		string? noteText
	)
	{
		// RBAC lives in the frontend now: the backend performs whatever
		// mutation is asked for on any item any authenticated caller
		// targets, regardless of who submitted it.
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
				SubmittedBy = "other-tenant",
			},
			cancellationToken
		);

		var path = pathTemplate.Replace("{id}", id.ToString());
		object? body = noteText is null ? null : new { text = noteText };
		HttpResponseMessage response = method switch
		{
			"POST" when body is null => await client.PostAsync(
				path,
				content: null,
				cancellationToken
			),
			"POST" => await client.PostAsJsonAsync(path, body, cancellationToken),
			"PUT" => await client.PutAsJsonAsync(path, TestAsserts.NotNull(body), cancellationToken),
			_ => throw new InvalidOperationException($"Unsupported method '{method}'."),
		};

		// Anything but 404 means the request reached the engine — that's
		// the contract for this test (individual engine-level outcomes,
		// e.g. invalid transitions, are covered by other tests).
		response.StatusCode.Should().NotBe(HttpStatusCode.NotFound);
	}
}
