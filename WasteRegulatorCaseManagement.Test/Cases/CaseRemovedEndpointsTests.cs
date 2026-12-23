using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions.Execution;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests that a case removed by the source system is no longer returned or changed by any endpoint, against
/// ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseRemovedEndpointsTests(MongoIntegrationFixture fixture) : CaseEndpointsTestBase(fixture)
{
	private static object Submission(string sourceSystemId, string? initialState = null) =>
		new
		{
			caseType = "CSoC",
			sourceSystemId,
			completionEvent = CaseTestCompletionEvent.WireBody,
			nation = "ENGLAND",
			orgId = "org-00456",
			initialState,
			displayData = new { organisationName = new { value = DefaultOrganisationName, type = "string" } },
		};

	private static async Task<(string Id, string SourceSystemId)> SubmitAsync(
		HttpClient client, CancellationToken cancellationToken, string? initialState = null)
	{
		var sourceSystemId = Ulid.NewUlid().ToString();
		var response = await client.PostAsJsonAsync("/cases", Submission(sourceSystemId, initialState), cancellationToken);
		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		return (body.Id, sourceSystemId);
	}

	private static async Task<(string Id, string SourceSystemId)> SubmitRemovedAsync(
		HttpClient client, CancellationToken cancellationToken, string? initialState = null)
	{
		var submitted = await SubmitAsync(client, cancellationToken, initialState);
		var response = await client.PostAsJsonAsync(
			"/cases/source-changes",
			new { caseType = "CSoC", sourceSystemId = submitted.SourceSystemId, submissionState = "REMOVED" },
			cancellationToken);
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		return submitted;
	}

	private static async Task<Case> StoredAsync(
		CaseEndpointsTestFactory factory, string sourceSystemId, CancellationToken cancellationToken) =>
		TestAsserts.NotNull(await factory.Persistence.FindBySourceSystemIdAsync("CSoC", sourceSystemId, cancellationToken));

	[Theory]
	[InlineData("SUBMITTED")]
	[InlineData("CANCELLED")]
	[InlineData("ACCEPTED")]
	[InlineData("REOPENED")]
	[InlineData("CANCELLED_AFTER_REOPEN")]
	[InlineData("CLOSED_NO_CHANGE")]
	public async Task A_removed_case_is_not_returned_by_id_in_the_list_or_in_search_whatever_its_state_was(string stateId)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var kept = await SubmitAsync(client, cancellationToken, stateId);
		var removed = await SubmitRemovedAsync(client, cancellationToken, stateId);

		var byId = await client.GetAsync($"/cases/{removed.Id}", cancellationToken);
		var list = await client.GetFromJsonAsync<CaseListResponse>("/cases", cancellationToken);
		var sortedList = await client.GetFromJsonAsync<CaseListResponse>("/cases?sort=status", cancellationToken);
		var search = await client.GetFromJsonAsync<CaseListResponse>("/cases/search?search=acme", cancellationToken);

		using var scope = new AssertionScope();
		byId.StatusCode.Should().Be(HttpStatusCode.NotFound);
		foreach (var page in new[] { list, sortedList, search })
		{
			page.Should().BeEquivalentTo(new { Items = new[] { new { kept.Id } }, TotalCount = 1 });
		}
	}

	public static TheoryData<string, object> CaseworkerRequests() => new()
	{
		{ "actions/accept", new { actorName = "Casey Worker", actorEmail = "casey@example.gov.uk" } },
		{ "reopen", s_reopenBody },
		{ "assign", new { assigneeId = "alice-1", assigneeName = "Alice Example", actorName = "Casey Worker" } },
		{ "unassign", new { actorName = "Casey Worker" } },
		{ "notes", new { text = "A note", actorName = "Casey Worker" } },
	};

	[Theory]
	[MemberData(nameof(CaseworkerRequests), DisableDiscoveryEnumeration = true)]
	public async Task A_caseworker_changing_a_removed_case_gets_not_found_and_changes_nothing(string route, object body)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var removed = await SubmitRemovedAsync(client, cancellationToken);
		var before = await StoredAsync(factory, removed.SourceSystemId, cancellationToken);

		var response = await client.PostAsJsonAsync($"/cases/{removed.Id}/{route}", body, cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
		(await StoredAsync(factory, removed.SourceSystemId, cancellationToken)).Should().BeEquivalentTo(before);
	}

	[Theory]
	[InlineData("assign", "alice-1")]
	[InlineData("unassign", null)]
	public async Task A_removed_case_is_not_found_in_a_bulk_request_and_the_other_cases_are_still_changed(
		string route, string? expectedAssigneeId)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var kept = await SubmitAsync(client, cancellationToken);
		await factory.AssignInStoreAsync(kept.Id, "bob-2", cancellationToken);
		var removed = await SubmitRemovedAsync(client, cancellationToken);

		var response = await client.PostAsJsonAsync(
			$"/cases/{route}",
			new
			{
				caseIds = new[] { removed.Id, kept.Id },
				assigneeId = "alice-1",
				assigneeName = "Alice Example",
				actorName = "Casey Worker",
			},
			cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = await response.Content.ReadAsStringAsync(cancellationToken);
		using var json = System.Text.Json.JsonDocument.Parse(body);
		(await StoredAsync(factory, kept.SourceSystemId, cancellationToken)).AssignedToId.Should().Be(expectedAssigneeId);
		var failed = json.RootElement.GetProperty("failed").EnumerateArray().Should().ContainSingle().Which;
		failed.GetProperty("caseId").GetString().Should().Be(removed.Id);
		failed.GetProperty("reason").GetString().Should().Be("not_found");
	}

	[Fact]
	public async Task A_state_with_the_same_id_in_another_case_type_is_not_hidden()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var other = new Case
		{
			CaseType = CaseType,
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "org-00456",
			StateId = "REMOVED",
		};
		await factory.SeedAsync(other, cancellationToken);

		var byId = await client.GetAsync($"/cases/{other.Id}", cancellationToken);

		byId.StatusCode.Should().Be(HttpStatusCode.OK);
	}

	[Fact]
	public async Task Submitting_a_removed_submission_again_finds_its_case_and_leaves_it_removed()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var removed = await SubmitRemovedAsync(client, cancellationToken);

		var response = await client.PostAsJsonAsync("/cases", Submission(removed.SourceSystemId), cancellationToken);
		var byId = await client.GetAsync($"/cases/{removed.Id}", cancellationToken);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		response.Headers.GetValues("X-Idempotent-Replay").Should().Equal("true");
		byId.StatusCode.Should().Be(HttpStatusCode.NotFound);
	}

	[Fact]
	public async Task A_case_cannot_be_created_in_the_removed_state()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync("/cases", Submission("removed-first", "REMOVED"), cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}
}
