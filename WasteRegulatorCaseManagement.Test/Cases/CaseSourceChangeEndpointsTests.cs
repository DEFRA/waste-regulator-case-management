using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions.Execution;
using NUlid;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>POST /cases/source-changes</c> against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseSourceChangeEndpointsTests(MongoIntegrationFixture fixture) : CaseEndpointsTestBase(fixture)
{
	private const string Route = "/cases/source-changes";
	private const string ReplayHeader = "X-Idempotent-Replay";
	private const string CancelReason = "Cancelled in Waste Obligations";
	private static readonly DateTime SeededAt = new(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
	private static readonly DateTime ChangedAt = new(2026, 12, 20, 14, 30, 0, DateTimeKind.Utc);

	private static CaseSourceChangeRequest Change(
		string sourceSystemId, string submissionState, string? reason = null) =>
		new("CSoC", sourceSystemId, submissionState, reason, "old-journey-user", "Olive Journey", ChangedAt);

	// A CSoC case in the store as it would be in that state: assigned while
	// open, otherwise closed by an earlier caseworker with a decision.
	private static async Task<Case> SeedAsync(
		CaseEndpointsTestFactory factory,
		string stateId,
		CancellationToken cancellationToken,
		Action<Case>? configure = null)
	{
		var isOpen = stateId is "SUBMITTED" or "REOPENED";
		var caseRecord = new Case
		{
			CaseType = "CSoC",
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "org-00456",
			StateId = stateId,
			IsTerminal = !isOpen,
			SubmittedAt = SeededAt,
			LastModifiedAt = SeededAt,
			AssignedToId = isOpen ? TestCaseworkerClaims.UserId : null,
			AssignedToName = isOpen ? TestCaseworkerClaims.UserName : null,
			AssignedBy = isOpen ? TestCaseworkerClaims.UserId : null,
			AssignedAt = isOpen ? SeededAt : null,
			ClosedById = isOpen ? null : "earlier-caseworker",
			ClosedByName = isOpen ? null : "Earlier Caseworker",
			ClosedAt = isOpen ? null : SeededAt,
			Decision = isOpen ? null : new Dictionary<string, string> { ["reason"] = "Earlier decision" },
		};
		configure?.Invoke(caseRecord);
		await factory.SeedAsync(caseRecord, cancellationToken);
		return caseRecord;
	}

	private static async Task<Case> StoredAsync(
		CaseEndpointsTestFactory factory, Case caseRecord, CancellationToken cancellationToken) =>
		TestAsserts.NotNull(await factory.Persistence.FindBySourceSystemIdAsync(
			caseRecord.CaseType, caseRecord.SourceSystemId, cancellationToken));

	private static async Task AssertUnchangedAsync(
		CaseEndpointsTestFactory factory, Case before, CancellationToken cancellationToken)
	{
		(await StoredAsync(factory, before, cancellationToken)).Should().BeEquivalentTo(before);
		(await factory.AuditEventsForAsync(before.Id, cancellationToken)).Should().BeEmpty();
	}

	[Theory]
	[InlineData("SUBMITTED", "ACCEPTED", null, "ACCEPTED")]
	[InlineData("SUBMITTED", "CANCELLED", CancelReason, "CANCELLED")]
	[InlineData("ACCEPTED", "CANCELLED", CancelReason, "CANCELLED_AFTER_REOPEN")]
	[InlineData("REOPENED", "CANCELLED", CancelReason, "CANCELLED_AFTER_REOPEN")]
	[InlineData("CLOSED_NO_CHANGE", "CANCELLED", CancelReason, "CANCELLED_AFTER_REOPEN")]
	public async Task A_decision_made_in_the_source_system_closes_the_case_with_its_details_and_no_completion_event(
		string fromStateId, string submissionState, string? reason, string toStateId)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null, nation: null);
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, fromStateId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			Route, Change(before.SourceSystemId, submissionState, reason), cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		response.Headers.Contains(ReplayHeader).Should().BeFalse();
		var stored = await StoredAsync(factory, before, cancellationToken);
		stored.Should().BeEquivalentTo(new
		{
			before.Id,
			StateId = toStateId,
			IsTerminal = true,
			ClosedById = "old-journey-user",
			ClosedByName = "Olive Journey",
			ClosedAt = (DateTime?)ChangedAt,
			AssignedToId = (string?)null,
			AssignedToName = (string?)null,
			AssignedAt = (DateTime?)null,
			AssignedBy = (string?)null,
			Decision = reason is null ? null : new Dictionary<string, string> { ["reason"] = reason },
			Version = 1,
		});
		var expectedDetails = new Dictionary<string, string?>
		{
			["fromStateId"] = fromStateId,
			["toStateId"] = toStateId,
			["previousAssigneeId"] = before.AssignedToId,
			["previousAssigneeName"] = before.AssignedToName,
		};
		if (reason is not null)
		{
			expectedDetails["reason"] = reason;
		}
		stored.Timeline.Should().ContainSingle().Which.Should().BeEquivalentTo(new
		{
			Action = "state-changed",
			ActionDisplayName = "Changed in the source system",
			Details = expectedDetails,
			PerformedAt = ChangedAt,
			PerformedById = "old-journey-user",
			PerformedByName = "Olive Journey",
			StateId = toStateId,
		});
		(await factory.AuditEventsForAsync(before.Id, cancellationToken)).Should().ContainSingle()
			.Which.Should().BeEquivalentTo(new
			{
				EventType = "state-changed",
				Actor = "user:old-journey-user",
				CompletionEnvelope = (CaseCompletionEnvelope?)null,
			});
	}

	[Theory]
	[InlineData("SUBMITTED")]
	[InlineData("CANCELLED")]
	[InlineData("ACCEPTED")]
	[InlineData("REOPENED")]
	[InlineData("CANCELLED_AFTER_REOPEN")]
	[InlineData("CLOSED_NO_CHANGE")]
	public async Task A_removal_moves_the_case_to_removed_unassigned_and_keeps_its_earlier_closure(string fromStateId)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null, nation: null);
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, fromStateId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			Route,
			new { caseType = "CSoC", sourceSystemId = before.SourceSystemId, submissionState = "REMOVED" },
			cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var stored = await StoredAsync(factory, before, cancellationToken);
		stored.Should().BeEquivalentTo(new
		{
			StateId = "REMOVED",
			IsTerminal = true,
			AssignedToId = (string?)null,
			before.ClosedById,
			before.ClosedByName,
			before.ClosedAt,
			before.Decision,
		});
		stored.Timeline.Should().ContainSingle().Which.Should().BeEquivalentTo(new
		{
			PerformedById = "service:test-client",
			PerformedByName = "test-client",
			PerformedAt = stored.LastModifiedAt,
			StateId = "REMOVED",
		});
		(await factory.AuditEventsForAsync(before.Id, cancellationToken)).Should().ContainSingle()
			.Which.CompletionEnvelope.Should().BeNull();
	}

	[Theory]
	[InlineData("ACCEPTED", "ACCEPTED")]
	[InlineData("REOPENED", "ACCEPTED")]
	[InlineData("CLOSED_NO_CHANGE", "ACCEPTED")]
	[InlineData("CANCELLED", "CANCELLED")]
	[InlineData("CANCELLED_AFTER_REOPEN", "CANCELLED")]
	[InlineData("CANCELLED_AFTER_REOPEN", "ACCEPTED")]
	[InlineData("CANCELLED", "ACCEPTED")]
	[InlineData("REMOVED", "REMOVED")]
	[InlineData("REMOVED", "CANCELLED")]
	public async Task A_submission_state_with_no_move_from_the_cases_state_changes_nothing(string stateId, string submissionState)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null, nation: null);
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, stateId, cancellationToken);

		var response = await client.PostAsJsonAsync(
			Route, Change(before.SourceSystemId, submissionState, reason: CancelReason), cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		response.Headers.GetValues(ReplayHeader).Should().Equal("true");
		await AssertUnchangedAsync(factory, before, cancellationToken);
	}

	[Fact]
	public async Task Repeated_and_late_changes_after_a_cancellation_change_nothing()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null, nation: null);
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, "SUBMITTED", cancellationToken);
		var accepted = Change(before.SourceSystemId, "ACCEPTED");
		var cancelled = Change(before.SourceSystemId, "CANCELLED", CancelReason);

		var replays = new List<bool>();
		foreach (var change in new[] { accepted, accepted, cancelled, cancelled, accepted })
		{
			var response = await client.PostAsJsonAsync(Route, change, cancellationToken);
			response.EnsureSuccessStatusCode();
			replays.Add(response.Headers.Contains(ReplayHeader));
		}

		using var scope = new AssertionScope();
		replays.Should().Equal(false, true, false, true, true);
		var stored = await StoredAsync(factory, before, cancellationToken);
		stored.Should().BeEquivalentTo(new { StateId = "CANCELLED_AFTER_REOPEN", Version = 2 });
		stored.Timeline.Select(entry => entry.StateId).Should().Equal("ACCEPTED", "CANCELLED_AFTER_REOPEN");
	}

	[Fact]
	public async Task A_case_whose_snapshot_predates_the_source_system_workflow_follows_the_live_one()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, "ACCEPTED", cancellationToken, c =>
			c.TemplateSnapshot = new CaseTemplateSnapshot
			{
				TemplateVersion = "v1",
				States =
				[
					new CaseState("SUBMITTED", "Submitted"),
					new CaseState("CANCELLED", "Cancelled", IsTerminal: true),
					new CaseState("ACCEPTED", "Accepted", IsTerminal: true),
				],
				Transitions = [],
			});

		var response = await client.PostAsJsonAsync(
			Route, Change(before.SourceSystemId, "CANCELLED", reason: CancelReason), cancellationToken);
		var read = await client.GetFromJsonAsync<CaseResponse>($"/cases/{before.Id}", cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		read.Should().BeEquivalentTo(new { StateId = "CANCELLED_AFTER_REOPEN", IsTerminal = true });
		TestAsserts.NotNull(read).AvailableActions.Should().BeEmpty();
	}

	[Theory]
	[InlineData("SUBMITTED", "accept")]
	[InlineData("REOPENED", "close-no-change")]
	public async Task The_caseworker_who_had_the_case_is_refused_afterwards_and_makes_no_decision(
		string stateId, string actionId)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, stateId, cancellationToken);
		await client.PostAsJsonAsync(
			Route, Change(before.SourceSystemId, "CANCELLED", reason: CancelReason), cancellationToken);
		var changed = await StoredAsync(factory, before, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{before.Id}/actions/{actionId}",
			new { decision = new { reason = "Mine" }, actorName = "Casey Worker", actorEmail = "casey@example.gov.uk" },
			cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Conflict);
		(await StoredAsync(factory, before, cancellationToken)).Should().BeEquivalentTo(changed);
	}

	[Fact]
	public async Task A_change_without_who_made_it_or_when_is_recorded_as_the_calling_service_now()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null, nation: null);
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, "SUBMITTED", cancellationToken);

		var response = await client.PostAsJsonAsync(
			Route,
			new { caseType = "CSoC", sourceSystemId = before.SourceSystemId, submissionState = "ACCEPTED", changedById = "  " },
			cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var stored = await StoredAsync(factory, before, cancellationToken);
		stored.Should().BeEquivalentTo(new
		{
			StateId = "ACCEPTED",
			ClosedById = (string?)null,
			ClosedByName = (string?)null,
			ClosedAt = (DateTime?)stored.LastModifiedAt,
		});
		stored.Timeline.Should().ContainSingle().Which.PerformedById.Should().Be("service:test-client");
	}

	[Fact]
	public async Task A_change_for_a_submission_without_a_case_is_not_found()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null, nation: null);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(Route, Change("no-such-submission", "ACCEPTED"), cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
	}

	[Fact]
	public async Task A_change_that_loses_to_another_one_is_a_conflict_and_changes_nothing()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null, nation: null);
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, "SUBMITTED", cancellationToken);
		factory.Recording.BeforeReplace = async () =>
		{
			factory.Recording.BeforeReplace = null;
			var other = await StoredAsync(factory, before, cancellationToken);
			other.Timeline.Add(new CaseTimelineEntry
			{
				Action = "note-added",
				ActionDisplayName = "Note added",
				PerformedAt = SeededAt,
				PerformedById = "someone-else",
				StateId = "SUBMITTED",
			});
			await factory.Persistence.ReplaceAsync(other, cancellationToken: cancellationToken);
		};

		var response = await client.PostAsJsonAsync(Route, Change(before.SourceSystemId, "ACCEPTED"), cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Conflict);
		(await StoredAsync(factory, before, cancellationToken)).Should().BeEquivalentTo(
			new { StateId = "SUBMITTED", AssignedToId = TestCaseworkerClaims.UserId });
	}

	public static TheoryData<string, object> InvalidChanges() => new()
	{
		{ "'caseType' is required*", Change("id", "ACCEPTED") with { CaseType = " " } },
		{ "No case type is registered with id 'Other'*", Change("id", "ACCEPTED") with { CaseType = "Other" } },
		{ "'sourceSystemId' is required*", Change(" ", "ACCEPTED") },
		{ "'submissionState' is required*", Change("id", " ") },
		{ "'changedById' must be 128 characters or fewer*", Change("id", "ACCEPTED") with { ChangedById = new string('a', 129) } },
		{ "'changedByName' must be 256 characters or fewer*", Change("id", "ACCEPTED") with { ChangedByName = new string('a', 257) } },
		{ "Case type 'CSoC' has no source system move for submission state 'Accepted'*", Change("id", "Accepted") },
		{ "Case type 'reopenable' has no source system move for submission state 'ACCEPTED'*", Change("id", "ACCEPTED") with { CaseType = ReopenableCaseType } },
	};

	[Theory]
	[MemberData(nameof(InvalidChanges), DisableDiscoveryEnumeration = true)]
	public async Task An_invalid_change_is_a_bad_request(string expectedDetail, object body)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null, nation: null);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(Route, body, cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = await response.Content.ReadFromJsonAsync<Microsoft.AspNetCore.Mvc.ProblemDetails>(cancellationToken);
		TestAsserts.NotNull(problem).Detail.Should().Match(expectedDetail);
	}

	[Theory]
	[InlineData(true, HttpStatusCode.Forbidden)]
	[InlineData(false, HttpStatusCode.Unauthorized)]
	public async Task Only_the_case_intake_processor_can_send_a_change(bool authenticated, HttpStatusCode expected)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(includeAuthHeader: authenticated);
		factory.IntakeClientId = "case-intake-processor";
		using var client = factory.CreateClient();
		var before = await SeedAsync(factory, "SUBMITTED", cancellationToken);

		var response = await client.PostAsJsonAsync(Route, Change(before.SourceSystemId, "ACCEPTED"), cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(expected);
		await AssertUnchangedAsync(factory, before, cancellationToken);
	}
}
