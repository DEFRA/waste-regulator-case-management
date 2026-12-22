using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Mvc;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>GET /cases</c> against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseListEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
	private static readonly string[] s_expectedCapturedStateIds = ["submitted"];
	private static readonly string[] s_expectedCapturedTypeIds = ["re-accreditation", "other-type"];
	private static readonly string[] s_expectedCapturedProducerTypes = ["DIRECT_PRODUCER", "COMPLIANCE_SCHEME"];

	[Fact]
	public async Task Get_list_is_forbidden_to_a_caller_without_a_nation()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: null);
		using var client = factory.CreateClient();

		var response = await client.GetAsync("/cases", cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
	}

	[Fact]
	public async Task Get_list_returns_only_cases_in_the_callers_nation()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: "WALES");
		using var client = factory.CreateClient();
		var walesId = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "WALES",
				OrgId = "test-org",
				Id = walesId,
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = Ulid.NewUlid().ToString(),
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);

		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases", cancellationToken));

		var item = body.Items.Should().ContainSingle().Subject;
		item.Id.Should().Be(walesId);
	}

	[Fact]
	public async Task Get_list_returns_all_items_by_default()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = Ulid.NewUlid().ToString(),
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = Ulid.NewUlid().ToString(),
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "other-tenant",
			},
			cancellationToken
		);

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>("/cases", cancellationToken)
		);
		body.Items.Should().HaveCount(2);
	}

	[Fact]
	public async Task Get_list_filters_by_organisation()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-00456", stateId: "submitted", isTerminal: false), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-00789", stateId: "submitted", isTerminal: false), cancellationToken);

		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?orgId=org-00456", cancellationToken));

		var item = body.Items.Should().ContainSingle().Subject;
		item.OrgId.Should().Be("org-00456");
	}

	[Fact]
	public async Task Get_list_filters_by_producer_type()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-00456", stateId: "submitted", isTerminal: false, producerType: "DIRECT_PRODUCER"), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-00789", stateId: "submitted", isTerminal: false, producerType: "COMPLIANCE_SCHEME"), cancellationToken);

		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?producerType=DIRECT_PRODUCER", cancellationToken));

		var item = body.Items.Should().ContainSingle().Subject;
		item.Should().BeEquivalentTo(new { OrgId = "org-00456", ProducerType = "DIRECT_PRODUCER" });
	}

	[Fact]
	public async Task Get_list_filters_to_concluded_cases()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-00456", stateId: "submitted", isTerminal: false), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-00456", stateId: "approved", isTerminal: true), cancellationToken);

		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?isTerminal=true", cancellationToken));

		var item = body.Items.Should().ContainSingle().Subject;
		item.StateId.Should().Be("approved");
	}

	[Fact]
	public async Task Get_list_filters_to_cases_assigned_to_others_relative_to_the_caller()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "alice-1");
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-alice", stateId: "submitted", isTerminal: false, assignedToId: "alice-1"), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-bob", stateId: "submitted", isTerminal: false, assignedToId: "bob-2"), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-nobody", stateId: "submitted", isTerminal: false), cancellationToken);

		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?assignedTo=others", cancellationToken));

		var item = body.Items.Should().ContainSingle().Subject;
		item.Should().BeEquivalentTo(new { OrgId = "org-bob", AssignedToId = "bob-2" });
	}

	[Fact]
	public async Task Get_list_rejects_an_unknown_assignedTo_value_with_400()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync("/cases?assignedTo=everyone", cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		using var scope = new AssertionScope();
		problem.Title.Should().Be("Bad Request");
		factory.Recording.LastQuery.Should().BeNull();
	}

	[Theory]
	[InlineData("self")]
	[InlineData("others")]
	public async Task Get_list_rejects_assignedTo_relative_to_the_caller_without_a_user_id(string assignedTo)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null);
		using var client = factory.CreateClient();

		var response = await client.GetAsync($"/cases?assignedTo=nobody&assignedTo={assignedTo}", cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		factory.Recording.LastQuery.Should().BeNull();
	}

	[Fact]
	public async Task Get_list_filters_to_unassigned_cases_without_a_user_id()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null);
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-bob", stateId: "submitted", isTerminal: false, assignedToId: "bob-2"), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-nobody", stateId: "submitted", isTerminal: false), cancellationToken);

		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?assignedTo=nobody", cancellationToken));

		var item = body.Items.Should().ContainSingle().Subject;
		item.OrgId.Should().Be("org-nobody");
	}

	[Fact]
	public async Task Get_list_by_the_reopened_state_returns_only_reopened_cases()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);
		await SubmitClosedCSoCCaseAsync(client, "CANCELLED_AFTER_REOPEN", cancellationToken);
		var reopenedId = await ReopenedCSoCCaseAsync(client, cancellationToken);

		var items = await ListAsync(client, "/cases?stateId=REOPENED", cancellationToken);

		items.Should().BeEquivalentTo([new { Id = reopenedId, StateId = "REOPENED", IsTerminal = false }]);
	}

	[Fact]
	public async Task Get_list_by_the_three_reopen_states_returns_every_reopened_case_including_one_loaded_cancelled_after_reopen()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);
		await SubmitClosedCSoCCaseAsync(client, "CANCELLED", cancellationToken);
		var reopenedId = await ReopenedCSoCCaseAsync(client, cancellationToken);
		var cancelledId = await ClosedAfterReopenCSoCCaseAsync(client, "cancel", cancellationToken);
		var closedNoChangeId = await ClosedAfterReopenCSoCCaseAsync(client, "close-no-change", cancellationToken);
		var loadedId = await SubmitClosedCSoCCaseAsync(client, "CANCELLED_AFTER_REOPEN", cancellationToken);

		var items = await ListAsync(
			client,
			"/cases?stateId=REOPENED&stateId=CANCELLED_AFTER_REOPEN&stateId=CLOSED_NO_CHANGE",
			cancellationToken);

		items.Should().BeEquivalentTo(
		[
			new { Id = reopenedId, StateId = "REOPENED" },
			new { Id = cancelledId, StateId = "CANCELLED_AFTER_REOPEN" },
			new { Id = closedNoChangeId, StateId = "CLOSED_NO_CHANGE" },
			new { Id = loadedId, StateId = "CANCELLED_AFTER_REOPEN" },
		]);
	}

	[Fact]
	public async Task Get_list_by_isTerminal_lists_reopened_cases_as_open_and_cases_closed_after_reopening_as_concluded()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var submittedId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		var acceptedId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);
		var reopenedId = await ReopenedCSoCCaseAsync(client, cancellationToken);
		var cancelledId = await ClosedAfterReopenCSoCCaseAsync(client, "cancel", cancellationToken);
		var closedNoChangeId = await ClosedAfterReopenCSoCCaseAsync(client, "close-no-change", cancellationToken);

		var open = await ListAsync(client, "/cases?isTerminal=false", cancellationToken);
		var concluded = await ListAsync(client, "/cases?isTerminal=true", cancellationToken);

		using var scope = new AssertionScope();
		open.Should().BeEquivalentTo(
		[
			new { Id = submittedId, StateId = "SUBMITTED", IsTerminal = false },
			new { Id = reopenedId, StateId = "REOPENED", IsTerminal = false },
		]);
		concluded.Should().BeEquivalentTo(
		[
			new { Id = acceptedId, StateId = "ACCEPTED", IsTerminal = true },
			new { Id = cancelledId, StateId = "CANCELLED_AFTER_REOPEN", IsTerminal = true },
			new { Id = closedNoChangeId, StateId = "CLOSED_NO_CHANGE", IsTerminal = true },
		]);
	}

	[Fact]
	public async Task Get_list_by_assignedTo_finds_a_reopened_case_unassigned_and_then_assigned()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		using var otherClient = factory.CreateClient();
		otherClient.DefaultRequestHeaders.Remove("x-cdp-user-id");
		otherClient.DefaultRequestHeaders.Add("x-cdp-user-id", "alice-1");
		var caseId = await ReopenedCSoCCaseAsync(client, cancellationToken);
		var unassign = await client.PostAsJsonAsync($"/cases/{caseId}/unassign", new { actorName = "Sam Patel" }, cancellationToken);

		var unassignedNobody = await ListIdsAsync(client, "/cases?assignedTo=nobody", cancellationToken);
		var unassignedSelf = await ListIdsAsync(client, "/cases?assignedTo=self", cancellationToken);
		var unassignedOthers = await ListIdsAsync(client, "/cases?assignedTo=others", cancellationToken);

		var assign = await client.PostAsJsonAsync(
			$"/cases/{caseId}/assign",
			new { assigneeId = TestCaseworkerClaims.UserId, assigneeName = "Sam Patel", actorName = "Sam Patel" },
			cancellationToken
		);

		var assignedNobody = await ListIdsAsync(client, "/cases?assignedTo=nobody", cancellationToken);
		var assignedSelf = await ListIdsAsync(client, "/cases?assignedTo=self", cancellationToken);
		var assignedOthersForAssignee = await ListIdsAsync(client, "/cases?assignedTo=others", cancellationToken);
		var assignedSelfForSomeoneElse = await ListIdsAsync(otherClient, "/cases?assignedTo=self", cancellationToken);
		var assignedOthersForSomeoneElse = await ListIdsAsync(otherClient, "/cases?assignedTo=others", cancellationToken);

		using var scope = new AssertionScope();
		new[] { unassign.StatusCode, assign.StatusCode }.Should().AllBeEquivalentTo(HttpStatusCode.OK);
		unassignedNobody.Should().Equal(caseId);
		unassignedSelf.Should().BeEmpty();
		unassignedOthers.Should().BeEmpty();
		assignedNobody.Should().BeEmpty();
		assignedSelf.Should().Equal(caseId);
		assignedOthersForAssignee.Should().BeEmpty();
		assignedSelfForSomeoneElse.Should().BeEmpty();
		assignedOthersForSomeoneElse.Should().Equal(caseId);
	}

	[Fact]
	public async Task Get_list_offers_cancel_and_close_no_change_on_a_reopened_case()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await ReopenedCSoCCaseAsync(client, cancellationToken);

		var items = await ListAsync(client, "/cases", cancellationToken);

		items.Should().ContainSingle().Which.Should().BeEquivalentTo(
			new
			{
				Id = caseId,
				AvailableActions = new[]
				{
					new { ActionId = "cancel", DisplayName = "Cancel" },
					new { ActionId = "close-no-change", DisplayName = "Close with no change" },
				},
			},
			options => options.WithStrictOrdering());
	}

	[Fact]
	public async Task Get_list_sorted_by_status_puts_the_reopen_states_after_the_main_states_in_declared_order()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		// Submitted in status order, so the default newest-first order is the reverse.
		await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		await SubmitClosedCSoCCaseAsync(client, "CANCELLED", cancellationToken);
		await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken);
		await ReopenedCSoCCaseAsync(client, cancellationToken);
		await ClosedAfterReopenCSoCCaseAsync(client, "cancel", cancellationToken);
		await ClosedAfterReopenCSoCCaseAsync(client, "close-no-change", cancellationToken);

		var items = await ListAsync(client, "/cases?sort=status", cancellationToken);

		items.Select(item => item.StateId).Should().Equal(
			"SUBMITTED", "CANCELLED", "ACCEPTED", "REOPENED", "CANCELLED_AFTER_REOPEN", "CLOSED_NO_CHANGE");
	}

	private static async Task<IReadOnlyCollection<CaseListItemResponse>> ListAsync(
		HttpClient client,
		string url,
		CancellationToken cancellationToken) =>
		TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>(url, cancellationToken)).Items;

	private static async Task<string[]> ListIdsAsync(HttpClient client, string url, CancellationToken cancellationToken) =>
		(await ListAsync(client, url, cancellationToken)).Select(item => item.Id).ToArray();

	private static Case ListedCase(
		string orgId,
		string stateId,
		bool isTerminal,
		string? producerType = null,
		string? assignedToId = null
	) =>
		new()
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = orgId,
			Id = Ulid.NewUlid().ToString(),
			CaseType = CaseType,
			StateId = stateId,
			IsTerminal = isTerminal,
			SubmittedBy = "test-client",
			ProducerType = producerType,
			AssignedToId = assignedToId,
		};

	[Fact]
	public async Task Get_list_rejects_page_above_cap_with_400()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync(
			$"/cases?page={CaseQuery.MaxPage + 1}",
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		// Persistence must never be hit for an out-of-range page — that's the
		// whole point of the cap.
		factory.Recording.LastQuery.Should().BeNull();
	}

	[Theory]
	[InlineData("sort=submitted", "'sort' must be one of 'name', 'date', 'status', 'assignee'.")]
	[InlineData("sort=name&dir=ascending", "'dir' must be one of 'asc', 'desc'.")]
	[InlineData("dir=up", "'dir' must be one of 'asc', 'desc'.")]
	public async Task Get_list_rejects_an_unknown_sort_or_direction_with_400(string queryString, string expectedDetail)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync($"/cases?{queryString}", cancellationToken);

		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		problem.Should().BeEquivalentTo(new { Title = "Invalid sort", Detail = expectedDetail });
		factory.Recording.LastQuery.Should().BeNull();
	}

	[Theory]
	[InlineData("name", "asc", false)]
	[InlineData("Date", "DESC", true)]
	[InlineData("assignee", null, null)]
	public async Task Get_list_passes_sort_and_direction_to_persistence(string sort, string? dir, bool? expectedDescending)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var url = dir is null ? $"/cases?sort={sort}" : $"/cases?sort={sort}&dir={dir}";
		var response = await client.GetAsync(url, cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		factory.Recording.LastQuery.Should().BeEquivalentTo(new { Sort = sort, SortDescending = expectedDescending });
	}

	[Fact]
	public async Task Get_returns_paginated_envelope_for_all_persisted_cases()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = Ulid.NewUlid().ToString(),
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "test-org",
				Id = Ulid.NewUlid().ToString(),
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>("/cases", cancellationToken)
		);

		using var scope = new AssertionScope();
		body.Items.Should().HaveCount(2);
		body.Should().BeEquivalentTo(
			new
			{
				TotalCount = 2L,
				Page = 1,
				PageSize = CaseQuery.DefaultPageSize,
			}
		);
	}

	[Fact]
	public async Task Get_list_omits_the_timeline_from_each_item()
	{
		// The list endpoint never renders the per-item Timeline,
		// so it must not appear on the wire at all (omitted, not nulled) —
		// even if the persisted document would otherwise have it.
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var assignedAt = new DateTime(2026, 4, 27, 9, 0, 0, DateTimeKind.Utc);
		var caseRecord = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			Id = Ulid.NewUlid().ToString(),
			CaseType = CaseType,
			StateId = "submitted",
			SubmittedBy = "test-client",
			AssignedToId = "alice-1",
			AssignedToName = "Alice Example",
			AssignedAt = assignedAt,
			AssignedBy = "manager-1",
			Timeline =
			{
				new CaseTimelineEntry
				{
					Action = "assigned",
					ActionDisplayName = "Assigned",
					PerformedAt = assignedAt,
					PerformedById = "manager-1",
				},
			},
		};
		await factory.SeedAsync(caseRecord, cancellationToken);

		var response = await client.GetAsync("/cases", cancellationToken);
		response.StatusCode.Should().Be(HttpStatusCode.OK);

		// Property-level assertion: the JSON must not even mention
		// 'timeline' on a list item.
		var rawJson = await response.Content.ReadAsStringAsync(cancellationToken);
		var root = TestAsserts.NotNull(System.Text.Json.Nodes.JsonNode.Parse(rawJson));
		var items = TestAsserts.NotNull(root["items"]).AsArray();
		var firstItem = TestAsserts.NotNull(items[0]).AsObject();
		firstItem.ContainsKey("timeline").Should().BeFalse("list item must not include 'timeline'");

		var body = TestAsserts.NotNull(
			System.Text.Json.JsonSerializer.Deserialize<CaseListResponse>(
				rawJson,
				new System.Text.Json.JsonSerializerOptions
				{
					PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
				}
			)
		);
		var item = body.Items.Should().ContainSingle().Subject;
		item.Should().BeEquivalentTo(
			new
			{
				AssignedToId = "alice-1",
				AssignedToName = "Alice Example",
				AssignedAt = assignedAt,
				AssignedBy = "manager-1",
				StateId = "submitted",
			}
		);
	}

	[Fact]
	public async Task Get_passes_query_string_filters_to_persistence()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync(
			"/cases?caseType=re-accreditation&caseType=other-type&stateId=submitted&search=acme&assignedTo=self&assignedTo=nobody&orgId=org-00456&producerType=DIRECT_PRODUCER&producerType=COMPLIANCE_SCHEME&page=2&pageSize=5",
			cancellationToken
		);
		response.StatusCode.Should().Be(HttpStatusCode.OK);

		var captured = TestAsserts.NotNull(factory.Recording.LastQuery);

		using var scope = new AssertionScope();
		captured.CaseTypes.Should().Equal(s_expectedCapturedTypeIds);
		captured.StateIds.Should().Equal(s_expectedCapturedStateIds);
		captured.ProducerTypes.Should().Equal(s_expectedCapturedProducerTypes);
		captured.AssignedTo.Should().Equal(CaseAssignedTo.Self, CaseAssignedTo.Nobody);
		captured.Should().BeEquivalentTo(
			new
			{
				CallerUserId = "test-user",
				Search = "acme",
				OrgId = "org-00456",
				Page = 2,
				PageSize = 5,
			}
		);
	}
}
