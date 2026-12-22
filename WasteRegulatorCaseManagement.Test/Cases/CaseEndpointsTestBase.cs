using System.Net.Http.Json;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Base for the case endpoint test classes: holds the Mongo fixture, builds the
/// <see cref="CaseEndpointsTestFactory"/>, and shares their constants and helpers.
/// </summary>
public abstract class CaseEndpointsTestBase
{
	protected internal const string CaseType = "test-type";
	protected internal const string ReopenableCaseType = "reopenable";

	protected const string DefaultOrganisationName = "Acme Packaging Ltd";
	protected const string ReopenReason = "Producer's evidence found to be invalid on audit";

	protected static readonly object s_reopenBody = new
	{
		reason = ReopenReason,
		actorName = "Sam Patel",
		actorEmail = "sam.patel@example.gov.uk",
	};

	private readonly MongoIntegrationFixture _fixture;

	protected CaseEndpointsTestBase(MongoIntegrationFixture fixture) => _fixture = fixture;

	private protected CaseEndpointsTestFactory NewFactory(
		bool includeAuthHeader = true,
		string? userId = CaseEndpointsTestFactory.DefaultUserId,
		IReadOnlyCollection<CaseState>? states = null,
		string? nation = CaseEndpointsTestFactory.DefaultNation
	) => new(_fixture, includeAuthHeader, userId, states, nation);

	// Loaded into REOPENED by intake, then assigned in the store.
	private protected static async Task<string> SubmitReopenedCSoCCaseAsync(
		CaseEndpointsTestFactory factory,
		HttpClient client,
		CancellationToken cancellationToken,
		string? assigneeId = TestCaseworkerClaims.UserId)
	{
		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = "CSoC",
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "org-00456",
				initialState = "REOPENED",
			},
			cancellationToken
		);
		var body = await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken)
			?? throw new InvalidOperationException($"Intake returned {response.StatusCode}.");
		if (assigneeId is not null)
		{
			await factory.AssignInStoreAsync(body.Id, assigneeId, cancellationToken);
		}
		return body.Id;
	}

	// Loaded closed by intake, as the bulk load of existing submissions does.
	protected static async Task<string> SubmitClosedCSoCCaseAsync(
		HttpClient client,
		string initialState,
		CancellationToken cancellationToken,
		string organisationName = DefaultOrganisationName)
	{
		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = "CSoC",
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "org-00456",
				initialState,
				closedById = "earlier-caseworker",
				closedByName = "Earlier Caseworker",
				closedAt = "2026-12-01T09:00:00Z",
				displayData = new { organisationName = new { value = organisationName, type = "string" } },
			},
			cancellationToken
		);
		var body = await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken)
			?? throw new InvalidOperationException($"Intake returned {response.StatusCode}.");
		return body.Id;
	}

	protected static async Task<string> SubmitCSoCCaseAsync(
		HttpClient client,
		string sourceSystemId,
		CancellationToken cancellationToken)
	{
		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = "CSoC",
				sourceSystemId,
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "org-00456",
			},
			cancellationToken
		);
		var body = await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken)
			?? throw new InvalidOperationException($"Intake returned {response.StatusCode}.");
		return body.Id;
	}

	// An accepted CSoC case, reopened by the caller, who is then its assignee.
	protected internal static async Task<string> ReopenedCSoCCaseAsync(
		HttpClient client,
		CancellationToken cancellationToken,
		string organisationName = DefaultOrganisationName)
	{
		var caseId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken, organisationName);
		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);
		response.EnsureSuccessStatusCode();
		return caseId;
	}

	protected internal static async Task<string> ClosedAfterReopenCSoCCaseAsync(
		HttpClient client,
		string actionId,
		CancellationToken cancellationToken,
		string organisationName = DefaultOrganisationName)
	{
		var caseId = await ReopenedCSoCCaseAsync(client, cancellationToken, organisationName);
		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/{actionId}",
			new { decision = new { reason = "Evidence checked again" }, actorName = "Sam Patel", actorEmail = "sam.patel@example.gov.uk" },
			cancellationToken
		);
		response.EnsureSuccessStatusCode();
		return caseId;
	}
}
