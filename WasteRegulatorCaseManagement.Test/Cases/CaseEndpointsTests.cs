using WasteRegulatorCaseManagement.Utils.Mongo;
using MongoDB.Driver;
using WasteRegulatorCaseManagement.AuditEvents;
using System.Net;
using MongoDB.Bson;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Logging;
using WasteRegulatorCaseManagement.Cases;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using WasteRegulatorCaseManagement.Auth;
using NUlid;
using AwesomeAssertions.Execution;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Persistence is real <see cref="CasePersistence"/> backed
/// by ephemeral MongoDB. Tests seed cases via
/// <see cref="TestApplicationFactory.Persistence"/> and assert on
/// fetched-back documents rather than on a captured-in-flight reference.
/// A thin <see cref="RecordingPersistence"/> wrapper is layered on top
/// for the handful of tests that still need to inspect the
/// <see cref="CaseQuery"/> the endpoint built — the wrapper records
/// calls but delegates to the real persistence so behaviour stays end-to-end.
/// </summary>
public class CaseEndpointsTests
{
	private static readonly string[] s_expectedCapturedStateIds = ["submitted"];
	private static readonly string[] s_expectedCapturedTypeIds = ["re-accreditation", "other-type"];
	private static readonly string[] s_expectedCapturedProducerTypes = ["DIRECT_PRODUCER", "COMPLIANCE_SCHEME"];

	private const string CaseType = "test-type";
	private const string ReopenableCaseType = "reopenable";

	private const string DefaultOrganisationName = "Acme Packaging Ltd";
	private const string ReopenReason = "Producer's evidence found to be invalid on audit";

	private static readonly object s_reopenBody = new
	{
		reason = ReopenReason,
		actorName = "Sam Patel",
		actorEmail = "sam.patel@example.gov.uk",
	};

	private readonly MongoIntegrationFixture _fixture;

	public CaseEndpointsTests(MongoIntegrationFixture fixture) => _fixture = fixture;

	private TestApplicationFactory NewFactory(
		bool includeAuthHeader = true,
		string? userId = "test-user",
		IReadOnlyCollection<CaseState>? states = null,
		string? nation = "ENGLAND"
	) => new(_fixture, includeAuthHeader, userId, states, nation);

	[Fact]
	public async Task Post_returns_unauthorized_without_client_id()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(includeAuthHeader: false);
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
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
	}

	[Fact]
	public async Task Post_returns_problem_when_typeId_missing()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new { caseType = string.Empty },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Post_returns_problem_when_typeId_is_not_a_string()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new { caseType = 42 },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Post_returns_problem_when_typeId_unknown()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new { caseType = "unknown-type" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Title.Should().Be("Unknown case type");
	}

	[Fact]
	public async Task Post_returns_unknown_case_type_for_the_removed_CSoC_cancelled_after_acceptance_type()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		// Act
		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = "CSoCCancelledAfterAcceptance",
				sourceSystemId = Ulid.NewUlid().ToString(),
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "org-00456",
			},
			cancellationToken
		);

		// Assert
		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Should().BeEquivalentTo(
			new
			{
				Title = "Unknown case type",
				Detail = "No case type is registered with id 'CSoCCancelledAfterAcceptance'.",
			}
		);
		(await factory.AllItemsAsync(cancellationToken)).Should().BeEmpty();
	}

	[Fact]
	public async Task Post_persists_case_in_initial_state_with_payload_and_submitter()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = CaseType,
				sourceSystemId = "csoc-2024-eng-00123",
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "org-00456",
				producerType = "DIRECT_PRODUCER",
				displayData = new
				{
					organisationName = new { value = "Acme Packaging Ltd", type = "string" },
					percentageMet = new { value = "87.3", type = "number" },
				},
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		TestAsserts.NotNull(response.Headers.Location).AbsolutePath.Should().StartWith("/cases/");
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(body.Id, cancellationToken));
		var expectedDisplayData = new Dictionary<string, CaseDisplayField>
		{
			["organisationName"] = new("Acme Packaging Ltd", "string"),
			["percentageMet"] = new("87.3", "number"),
		};

		using var scope = new AssertionScope();
		// Snapshot of the type's template (states, transitions, version)
		// is frozen onto the case at submission for faithful historical
		// rendering after the case type's configuration changes.
		persisted.Should().BeEquivalentTo(
			new
			{
				CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
				SourceSystemId = "csoc-2024-eng-00123",
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "ENGLAND",
				OrgId = "org-00456",
				ProducerType = "DIRECT_PRODUCER",
				DisplayData = expectedDisplayData,
				TemplateVersion = "v1",
				TemplateSnapshot = new { TemplateVersion = "v1" },
			}
		);
		body.Should().BeEquivalentTo(
			new
			{
				CaseType,
				StateId = "submitted",
				IsTerminal = false,
				SubmittedBy = "test-client",
				TemplateVersion = "v1",
				SourceSystemId = "csoc-2024-eng-00123",
				Nation = "ENGLAND",
				OrgId = "org-00456",
				ProducerType = "DIRECT_PRODUCER",
				DisplayData = expectedDisplayData,
			}
		);
		Ulid.TryParse(body.Id, out _).Should().BeTrue($"'{body.Id}' should be a ULID");
	}

	[Fact]
	public async Task Post_creates_a_CSoC_case_from_the_embedded_case_type_configuration()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		// Act
		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = "CSoC",
				sourceSystemId = "csoc-2024-eng-00124",
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "org-00456",
			},
			cancellationToken
		);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.StateId.Should().Be("SUBMITTED");
		body.AvailableActions.Select(a => a.ActionId).OrderBy(a => a, StringComparer.Ordinal).Should().Equal("accept", "cancel");
	}

	[Fact]
	public async Task Post_records_case_submitted_audit_entry_as_birth_event()
	{
		// RA-97: the timeline must start at submission. The framework
		// appends one 'case-created' entry inside the same
		// CreateAsync call that persists the new document, attributed to
		// the calling service and stamped with Case.SubmittedAt.
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "alice-1");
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
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(body.Id, cancellationToken));

		using var scope = new AssertionScope();
		// Birth event was part of the original CreateAsync (no follow-up
		// ReplaceAsync), so Version is still 0.
		persisted.Should().BeEquivalentTo(
			new
			{
				Version = 0,
				Timeline = new[]
				{
					new
					{
						Action = "case-created",
						ActionDisplayName = "Case submitted",
						PerformedById = "service:test-client",
						PerformedByName = "test-client",
						PerformedAt = persisted.SubmittedAt,
						Details = new Dictionary<string, string?>
						{
							["caseType"] = CaseType,
							["stateId"] = "submitted",
							["templateVersion"] = "v1",
							["source"] = null,
							["clientId"] = "test-client",
						},
						StateId = "submitted",
					},
				},
			}
		);
		// The per-event state snapshot must also survive the wire
		// projection so the FE can render each entry against its own state.
		body.Timeline.Should().BeEquivalentTo([new { Action = "case-created", StateId = "submitted" }]);
	}

	[Fact]
	public async Task Post_attributes_the_new_case_to_the_intake_service_rather_than_a_user()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null);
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
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var created = TestAsserts.NotNull(body.Timeline).Should().ContainSingle().Subject;
		created.PerformedById.Should().Be("service:test-client");
		created.PerformedByName.Should().Be("test-client");
	}

	[Fact]
	public async Task Post_is_forbidden_to_a_caller_other_than_the_intake_service()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		factory.IntakeClientId = "case-intake-processor";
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
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
		(await factory.AllItemsAsync(cancellationToken)).Should().BeEmpty();
	}

	[Fact]
	public async Task Post_records_submission_metadata_on_birth_audit_entry()
	{
		// RA-126: birth audit entry must carry source / clientId / userId
		// alongside the existing caseType / stateId / templateVersion keys so audit consumers can reconstruct the
		// submission origin without joining back to request logs.
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "alice-1");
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
				source = "operator-fe",
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(body.Id, cancellationToken));
		var entry = persisted.Timeline.Should().ContainSingle().Subject;
		entry.Should().BeEquivalentTo(
			new
			{
				Action = "case-created",
				Details = new Dictionary<string, string?>
				{
					["caseType"] = CaseType,
					["stateId"] = "submitted",
					["templateVersion"] = "v1",
					["source"] = "operator-fe",
					["clientId"] = "test-client",
				},
			}
		);
	}

	[Fact]
	public async Task Post_records_birth_audit_entry_with_null_metadata_when_omitted()
	{
		// RA-126: source is optional; when the caller omits it the key
		// still appears on Details with a null value so audit consumers can rely on a fixed shape.
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "alice-1");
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
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(body.Id, cancellationToken));
		var entry = persisted.Timeline.Should().ContainSingle().Subject;
		entry.Details.Should().BeEquivalentTo(
			new Dictionary<string, string?>
			{
				["caseType"] = CaseType,
				["stateId"] = "submitted",
				["templateVersion"] = "v1",
				["source"] = null,
				["clientId"] = "test-client",
			}
		);
	}

	[Theory]
	[InlineData("source", "42")]
	[InlineData("producerType", "7")]
	[InlineData("displayData", "\"Acme\"")]
	[InlineData("displayData", "{ \"organisationName\": \"Acme\" }")]
	[InlineData("initialState", "3")]
	[InlineData("createdAt", "\"yesterday\"")]
	[InlineData("createdAt", "1714521600")]
	public async Task Post_rejects_an_intake_field_of_the_wrong_json_type(string field, string value)
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var body = new System.Text.Json.Nodes.JsonObject
		{
			["caseType"] = CaseType,
			["sourceSystemId"] = Ulid.NewUlid().ToString(),
			["completionEvent"] = System.Text.Json.Nodes.JsonNode.Parse(
				System.Text.Json.JsonSerializer.Serialize(CaseTestCompletionEvent.WireBody)
			),
			["nation"] = "ENGLAND",
			["orgId"] = "test-org",
		};
		body[field] = System.Text.Json.Nodes.JsonNode.Parse(value);

		// Act
		var response = await client.PostAsync(
			"/cases",
			new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
			cancellationToken
		);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		(await factory.AllItemsAsync(cancellationToken)).Should().BeEmpty();
	}

	[Fact]
	public async Task Post_accepts_request_without_display_data()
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
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(body.Id, cancellationToken));
		persisted.DisplayData.Should().BeEmpty();
	}

	[Fact]
	public async Task Post_returns_problem_when_a_required_intake_field_is_missing()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases",
			new
			{
				caseType = CaseType,
				completionEvent = CaseTestCompletionEvent.WireBody,
				nation = "ENGLAND",
				orgId = "test-org",
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Contain("sourceSystemId");
	}

	[Fact]
	public async Task Post_returns_problem_when_nation_is_not_recognised()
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
				nation = "England",
				orgId = "test-org",
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Contain("nation");
	}

	[Fact]
	public async Task Post_returns_problem_when_completion_event_is_missing()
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
				nation = "ENGLAND",
				orgId = "test-org",
			},
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		TestAsserts.NotNull(problem).Detail.Should().Contain("completionEvent");
	}

	[Theory]
	[InlineData("""{ "value": "Acme", "type": "text" }""")]
	[InlineData("""{ "type": "string" }""")]
	[InlineData("""{ "value": "Acme" }""")]
	[InlineData("null")]
	public async Task Post_returns_problem_when_a_display_data_field_is_not_a_typed_value(string field)
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var body = new System.Text.Json.Nodes.JsonObject
		{
			["caseType"] = CaseType,
			["sourceSystemId"] = Ulid.NewUlid().ToString(),
			["completionEvent"] = System.Text.Json.Nodes.JsonNode.Parse(
				System.Text.Json.JsonSerializer.Serialize(CaseTestCompletionEvent.WireBody)
			),
			["nation"] = "ENGLAND",
			["orgId"] = "test-org",
			["displayData"] = new System.Text.Json.Nodes.JsonObject
			{
				["organisationName"] = System.Text.Json.Nodes.JsonNode.Parse(field),
			},
		};

		// Act
		var response = await client.PostAsync(
			"/cases",
			new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
			cancellationToken
		);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Contain("displayData.organisationName");
	}

	[Theory]
	[InlineData("completionEvent", "null", "'completionEvent' is required.")]
	[InlineData(
		"completionEvent",
		"""{ "eventType": "test.case.concluded", "payload": "not-an-object" }""",
		"'completionEvent.payload' must be a JSON object."
	)]
	[InlineData("nation", "null", "'nation' is required and must be a non-empty string.")]
	[InlineData("orgId", "\"   \"", "'orgId' is required and must be a non-empty string.")]
	[InlineData("initialState", "\"  \"", "'initialState' is required and must be a non-empty string.")]
	public async Task Post_returns_problem_when_an_intake_field_has_the_wrong_shape(
		string field,
		string value,
		string expectedDetail
	)
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var body = new System.Text.Json.Nodes.JsonObject
		{
			["caseType"] = CaseType,
			["sourceSystemId"] = Ulid.NewUlid().ToString(),
			["completionEvent"] = System.Text.Json.Nodes.JsonNode.Parse(
				System.Text.Json.JsonSerializer.Serialize(CaseTestCompletionEvent.WireBody)
			),
			["nation"] = "ENGLAND",
			["orgId"] = "test-org",
		};
		body[field] = System.Text.Json.Nodes.JsonNode.Parse(value);

		// Act
		var response = await client.PostAsync(
			"/cases",
			new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
			cancellationToken
		);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Be(expectedDetail);
	}

	[Fact]
	public async Task Post_returns_the_existing_case_when_the_source_system_id_was_already_submitted()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var submission = new
		{
			caseType = CaseType,
			sourceSystemId = "csoc-2024-eng-00999",
			completionEvent = CaseTestCompletionEvent.WireBody,
			nation = "ENGLAND",
			orgId = "test-org",
		};

		var first = await client.PostAsJsonAsync("/cases", submission, cancellationToken);
		var second = await client.PostAsJsonAsync("/cases", submission, cancellationToken);

		first.StatusCode.Should().Be(HttpStatusCode.Created);
		second.StatusCode.Should().Be(HttpStatusCode.OK);
		second.Headers.GetValues(CaseEndpoints.IdempotentReplayHeader).Single().Should().Be("true");
		var firstBody = TestAsserts.NotNull(await first.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var secondBody = TestAsserts.NotNull(await second.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		secondBody.Id.Should().Be(firstBody.Id);
	}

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

	[Fact]
	public async Task Cancel_without_a_reason_is_rejected_and_leaves_the_case_submitted()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00125", cancellationToken);

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/cancel",
			new { decision = new { } },
			cancellationToken
		);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		(await response.Content.ReadAsStringAsync(cancellationToken)).Should().Contain("requires decision field 'reason'");
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));
		persisted.StateId.Should().Be("SUBMITTED");
	}

	[Fact]
	public async Task Cancel_with_a_reason_records_the_decision_on_the_case_and_its_timeline()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00126", cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/cancel",
			new { decision = new { reason = "Submitted against the wrong obligation year." }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		// Assert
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
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "alice-1");
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00129", cancellationToken);
		await factory.AssignInStoreAsync(caseId, "alice-1", cancellationToken);

		// Act
		await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/cancel",
			new { decision = new { reason = "Duplicate submission." }, actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		// Assert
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
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		if (assigneeId is not null)
		{
			await factory.AssignInStoreAsync(caseId, assigneeId, cancellationToken);
		}

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		// Assert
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
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, "csoc-2024-eng-00127", cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.StateId.Should().Be("ACCEPTED");
		body.Decision.Should().BeNull();
	}

	[Fact]
	public async Task Accepted_case_is_returned_unassigned_with_who_closed_it()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{caseId}/actions/accept",
			new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" },
			cancellationToken
		);

		// Assert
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
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);

		// Act
		var response = await client.PostAsync(
			$"/cases/{caseId}/actions/cancel",
			new StringContent(body, Encoding.UTF8, "application/json"),
			cancellationToken
		);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Accept_with_a_body_that_has_no_decision_is_applied()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);
		await factory.AssignInStoreAsync(caseId, TestCaseworkerClaims.UserId, cancellationToken);

		// Act
		var response = await client.PostAsJsonAsync($"/cases/{caseId}/actions/accept", new { actorName = "Casey Worker", actorEmail = "caseworker@regulator.example" }, cancellationToken);

		// Assert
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
	public async Task Post_freezes_the_CSoC_reopen_workflow_into_the_case_snapshot()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var csoc = CaseModuleConfigLoader.EmbeddedConfigs().Single(config => config.CaseType == "CSoC");

		var caseId = await SubmitCSoCCaseAsync(client, Ulid.NewUlid().ToString(), cancellationToken);

		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(caseId, cancellationToken));
		using var scope = new AssertionScope();
		persisted.TemplateVersion.Should().Be("v1");
		TestAsserts.NotNull(persisted.TemplateSnapshot).Should().BeEquivalentTo(
			new { TemplateVersion = "v1", csoc.Reopen },
			options => options.WithStrictOrdering());
		TestAsserts.NotNull(persisted.TemplateSnapshot!.Reopen).ReopenedStateId.Should().Be("REOPENED");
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

	// Loaded into REOPENED by intake, then assigned in the store.
	private static async Task<string> SubmitReopenedCSoCCaseAsync(
		TestApplicationFactory factory,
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
		TestApplicationFactory factory,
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

	// Loaded closed by intake, as the bulk load of existing submissions does.
	private static async Task<string> SubmitClosedCSoCCaseAsync(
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

	private static async Task<string> SubmitCSoCCaseAsync(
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

	[Fact]
	public async Task Get_by_id_returns_case_when_present()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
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

		var response = await client.GetAsync($"/cases/{id}", cancellationToken);
		response.StatusCode.Should().Be(HttpStatusCode.OK);

		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		body.Should().BeEquivalentTo(new { Id = id, CaseType });
	}

	[Fact]
	public async Task Get_by_id_returns_not_found_when_missing()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync($"/cases/{Ulid.NewUlid().ToString()}", cancellationToken);
		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
	}

	[Fact]
	public async Task Get_by_id_returns_ok_for_item_not_submitted_by_caller()
	{
		// RBAC (who may look at whose items) now lives entirely in the
		// frontend/BFF; the backend trusts any authenticated (API key
		// verified) caller and does not check ownership.
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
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

		var response = await client.GetAsync($"/cases/{id}", cancellationToken);
		response.StatusCode.Should().Be(HttpStatusCode.OK);
	}

	[Fact]
	public async Task Get_by_id_returns_not_found_for_a_case_in_another_nation()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: "ENGLAND");
		using var client = factory.CreateClient();
		var id = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "WALES",
				OrgId = "test-org",
				Id = id,
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);

		// Act
		var response = await client.GetAsync($"/cases/{id}", cancellationToken);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
	}

	[Fact]
	public async Task Get_by_id_is_forbidden_to_a_caller_without_a_nation()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: null);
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

		// Act
		var response = await client.GetAsync($"/cases/{id}", cancellationToken);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
	}

	[Fact]
	public async Task Get_list_is_forbidden_to_a_caller_without_a_nation()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: null);
		using var client = factory.CreateClient();

		// Act
		var response = await client.GetAsync("/cases", cancellationToken);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
	}

	[Fact]
	public async Task Get_list_returns_only_cases_in_the_callers_nation()
	{
		// Arrange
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

		// Act
		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases", cancellationToken));

		// Assert
		var item = body.Items.Should().ContainSingle().Subject;
		item.Id.Should().Be(walesId);
	}

	[Fact]
	public async Task AddNote_returns_not_found_for_a_case_in_another_nation()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: "ENGLAND");
		using var client = factory.CreateClient();
		var id = Ulid.NewUlid().ToString();
		await factory.SeedAsync(
			new Case
			{
				SourceSystemId = Ulid.NewUlid().ToString(),
				CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
				Nation = "SCOTLAND",
				OrgId = "test-org",
				Id = id,
				CaseType = CaseType,
				StateId = "submitted",
				SubmittedBy = "test-client",
			},
			cancellationToken
		);

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/notes",
			new { text = "anything" },
			cancellationToken
		);

		// Assert
		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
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
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-00456", stateId: "submitted", isTerminal: false), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-00789", stateId: "submitted", isTerminal: false), cancellationToken);

		// Act
		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?orgId=org-00456", cancellationToken));

		// Assert
		var item = body.Items.Should().ContainSingle().Subject;
		item.OrgId.Should().Be("org-00456");
	}

	[Fact]
	public async Task Get_list_filters_by_producer_type()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-00456", stateId: "submitted", isTerminal: false, producerType: "DIRECT_PRODUCER"), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-00789", stateId: "submitted", isTerminal: false, producerType: "COMPLIANCE_SCHEME"), cancellationToken);

		// Act
		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?producerType=DIRECT_PRODUCER", cancellationToken));

		// Assert
		var item = body.Items.Should().ContainSingle().Subject;
		item.Should().BeEquivalentTo(new { OrgId = "org-00456", ProducerType = "DIRECT_PRODUCER" });
	}

	[Fact]
	public async Task Get_list_filters_to_concluded_cases()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-00456", stateId: "submitted", isTerminal: false), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-00456", stateId: "approved", isTerminal: true), cancellationToken);

		// Act
		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?isTerminal=true", cancellationToken));

		// Assert
		var item = body.Items.Should().ContainSingle().Subject;
		item.StateId.Should().Be("approved");
	}

	[Fact]
	public async Task Get_list_filters_to_cases_assigned_to_others_relative_to_the_caller()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: "alice-1");
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-alice", stateId: "submitted", isTerminal: false, assignedToId: "alice-1"), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-bob", stateId: "submitted", isTerminal: false, assignedToId: "bob-2"), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-nobody", stateId: "submitted", isTerminal: false), cancellationToken);

		// Act
		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?assignedTo=others", cancellationToken));

		// Assert
		var item = body.Items.Should().ContainSingle().Subject;
		item.Should().BeEquivalentTo(new { OrgId = "org-bob", AssignedToId = "bob-2" });
	}

	[Fact]
	public async Task Get_list_rejects_an_unknown_assignedTo_value_with_400()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		// Act
		var response = await client.GetAsync("/cases?assignedTo=everyone", cancellationToken);

		// Assert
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
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null);
		using var client = factory.CreateClient();

		// Act
		var response = await client.GetAsync($"/cases?assignedTo=nobody&assignedTo={assignedTo}", cancellationToken);

		// Assert
		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		factory.Recording.LastQuery.Should().BeNull();
	}

	[Fact]
	public async Task Get_list_filters_to_unassigned_cases_without_a_user_id()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null);
		using var client = factory.CreateClient();
		await factory.SeedAsync(ListedCase(orgId: "org-bob", stateId: "submitted", isTerminal: false, assignedToId: "bob-2"), cancellationToken);
		await factory.SeedAsync(ListedCase(orgId: "org-nobody", stateId: "submitted", isTerminal: false), cancellationToken);

		// Act
		var body = TestAsserts.NotNull(await client.GetFromJsonAsync<CaseListResponse>("/cases?assignedTo=nobody", cancellationToken));

		// Assert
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
	public async Task Search_returns_a_reopened_CSoC_case_with_the_actions_its_state_allows()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await ReopenedCSoCCaseAsync(client, cancellationToken, "Reopened Search Ltd");

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>("/cases/search?search=reopened%20search", cancellationToken));

		body.Items.Should().ContainSingle().Which.Should().BeEquivalentTo(
			new
			{
				Id = caseId,
				StateId = "REOPENED",
				IsTerminal = false,
				AvailableActions = new[]
				{
					new { ActionId = "cancel", DisplayName = "Cancel" },
					new { ActionId = "close-no-change", DisplayName = "Close with no change" },
				},
			},
			options => options.WithStrictOrdering());
	}

	[Theory]
	[InlineData("cancel", "CANCELLED_AFTER_REOPEN")]
	[InlineData("close-no-change", "CLOSED_NO_CHANGE")]
	public async Task Search_returns_a_CSoC_case_closed_after_reopening_as_terminal_with_no_actions(string actionId, string closedState)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();
		var caseId = await ClosedAfterReopenCSoCCaseAsync(client, actionId, cancellationToken, "Closed Again Search Ltd");

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>("/cases/search?search=CLOSED%20AGAIN", cancellationToken));

		body.Items.Should().ContainSingle().Which.Should().BeEquivalentTo(new
		{
			Id = caseId,
			StateId = closedState,
			IsTerminal = true,
			AvailableActions = Array.Empty<object>(),
		});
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

	// An accepted CSoC case, reopened by the caller, who is then its assignee.
	private static async Task<string> ReopenedCSoCCaseAsync(
		HttpClient client,
		CancellationToken cancellationToken,
		string organisationName = DefaultOrganisationName)
	{
		var caseId = await SubmitClosedCSoCCaseAsync(client, "ACCEPTED", cancellationToken, organisationName);
		var response = await client.PostAsJsonAsync($"/cases/{caseId}/reopen", s_reopenBody, cancellationToken);
		response.EnsureSuccessStatusCode();
		return caseId;
	}

	private static async Task<string> ClosedAfterReopenCSoCCaseAsync(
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
	public async Task Post_returns_problem_when_body_is_not_a_json_object()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var content = new StringContent("[1,2,3]", System.Text.Encoding.UTF8, "application/json");
		var response = await client.PostAsync("/cases", content, cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Submit_rethrows_when_the_engine_throws_an_unhandled_exception()
	{
		// The Submit handler logs the exception at Error level and then
		// rethrows unchanged rather than mapping it to a ProblemDetails —
		// an unexpected engine failure should surface as a 500, not be
		// disguised as a client error.
		var cancellationToken = TestContext.Current.CancellationToken;
		var type = TestCaseType.Create(CaseType, "Test type");
		var registry = new CaseRegistry([type]);
		var engine = Substitute.For<ICaseService>();
		engine
			.SubmitAsync(
				Arg.Any<CaseModuleConfig>(),
				Arg.Any<CaseIntake>(),
				Arg.Any<string?>(),
				Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
				Arg.Any<IReadOnlyDictionary<string, string?>?>(),
				Arg.Any<CancellationToken>()
			)
			.Returns(Task.FromException<CaseActionResult>(new InvalidOperationException("boom")));

		var body = new CaseIntakeRequest(
			CaseType: CaseType,
			SourceSystemId: Ulid.NewUlid().ToString(),
			CompletionEvent: new CompletionEventIntakeRequest(
				CaseTestCompletionEvent.DefaultEventType,
				JsonDocument.Parse(CaseTestCompletionEvent.DefaultSpec.PayloadTemplate.ToJson()).RootElement.Clone()
			),
			Nation: "ENGLAND",
			OrgId: "test-org"
		);
		var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
		{
			User = new System.Security.Claims.ClaimsPrincipal(
				new System.Security.Claims.ClaimsIdentity(authenticationType: "test")
			),
		};

		var act = () =>
			CaseEndpoints.Submit(
				body,
				httpContext,
				registry,
				engine,
				Substitute.For<IStructuredLogger<CaseEndpointsLogger>>(),
				cancellationToken
			);
		await act.Should().ThrowExactlyAsync<InvalidOperationException>();
	}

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
	public async Task Submit_maps_an_unrecognised_failure_code_to_a_generic_400_problem()
	{
		// The only CaseActionFailureCode SubmitAsync can plausibly return
		// is MissingActorIdentity, which has its own named switch arm; this
		// exercises the fallback arm that catches anything else.
		var cancellationToken = TestContext.Current.CancellationToken;
		var type = TestCaseType.Create(CaseType, "Test type");
		var registry = new CaseRegistry([type]);
		var engine = Substitute.For<ICaseService>();
		engine
			.SubmitAsync(
				Arg.Any<CaseModuleConfig>(),
				Arg.Any<CaseIntake>(),
				Arg.Any<string?>(),
				Arg.Any<System.Security.Claims.ClaimsPrincipal>(),
				Arg.Any<IReadOnlyDictionary<string, string?>?>(),
				Arg.Any<CancellationToken>()
			)
			.Returns(
				CaseActionResult.Failure(
					CaseActionFailureCode.UnknownAction,
					"Something else went wrong."
				)
			);

		var body = new CaseIntakeRequest(
			CaseType: CaseType,
			SourceSystemId: Ulid.NewUlid().ToString(),
			CompletionEvent: new CompletionEventIntakeRequest(
				CaseTestCompletionEvent.DefaultEventType,
				JsonDocument.Parse(CaseTestCompletionEvent.DefaultSpec.PayloadTemplate.ToJson()).RootElement.Clone()
			),
			Nation: "ENGLAND",
			OrgId: "test-org"
		);
		var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
		{
			User = new System.Security.Claims.ClaimsPrincipal(
				new System.Security.Claims.ClaimsIdentity(authenticationType: "test")
			),
		};

		var result = await CaseEndpoints.Submit(
			body,
			httpContext,
			registry,
			engine,
			Substitute.For<IStructuredLogger<CaseEndpointsLogger>>(),
			cancellationToken
		);

		var problem = result.Result.Should().BeOfType<ProblemHttpResult>().Subject;
		problem.Should().BeEquivalentTo(
			new
			{
				StatusCode = Microsoft.AspNetCore.Http.StatusCodes.Status400BadRequest,
				ProblemDetails = new { Title = "Invalid request" },
			}
		);
	}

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
		// Arrange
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

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/unassign",
			new { actorName = "Gwŷn Caseworker" },
			cancellationToken
		);

		// Assert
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

	[Fact]
	public async Task AddNote_returns_bad_request_when_body_is_not_a_json_object()
	{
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
			},
			cancellationToken
		);

		var content = new StringContent("[1,2,3]", System.Text.Encoding.UTF8, "application/json");
		var response = await client.PostAsync($"/cases/{id}/notes", content, cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task AddNote_without_a_user_id_returns_401()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(userId: null);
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

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/notes",
			new { text = "Reviewed evidence." },
			cancellationToken
		);

		// Assert
		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
		(await response.Content.ReadAsStringAsync(cancellationToken)).Should().Contain("the request did not include a 'user:id' claim");
	}

	[Fact]
	public async Task AddNote_without_a_nation_returns_403()
	{
		// Arrange
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(nation: null);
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

		// Act
		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/notes",
			new { text = "Reviewed evidence." },
			cancellationToken
		);

		// Assert
		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
		(await response.Content.ReadAsStringAsync(cancellationToken)).Should().Contain("requires a 'user:nation' claim");
	}

	[Fact]
	public async Task AddNote_persists_note_and_returns_updated_response()
	{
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
			},
			cancellationToken
		);

		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/notes",
			new { text = "Reviewed evidence; awaiting confirmation.", actorName = "Alice Example" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		var note = TestAsserts.NotNull(body.Timeline).Should().ContainSingle(a => a.Action == "note-added").Subject;
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(id, cancellationToken));

		using var scope = new AssertionScope();
		note.Should().BeEquivalentTo(new { PerformedById = "alice-1", PerformedByName = "Alice Example" });
		note.Details.Should().Contain("text", "Reviewed evidence; awaiting confirmation.");
		persisted.Timeline.Should().ContainSingle(a => a.Action == "note-added");
		persisted.Version.Should().Be(1);
	}

	[Fact]
	public async Task AddNote_returns_400_when_text_missing()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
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

		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/notes",
			new { text = "   " },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task AddNote_returns_404_when_case_missing()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			$"/cases/{Ulid.NewUlid().ToString()}/notes",
			new { text = "anything" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
	}

	[Fact]
	public async Task AddNote_returns_unauthorized_without_client_id()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory(includeAuthHeader: false);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			$"/cases/{Ulid.NewUlid().ToString()}/notes",
			new { text = "anything" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
	}

	[Fact]
	public async Task Timeline_is_projected_newest_first_on_the_wire()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var id = Ulid.NewUlid().ToString();
		var older = new DateTime(2026, 4, 27, 9, 0, 0, DateTimeKind.Utc);
		var newer = new DateTime(2026, 4, 27, 11, 0, 0, DateTimeKind.Utc);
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
				Timeline =
				{
                    // Insert out of order on purpose so we know the newest-first
                    // ordering on the wire is enforced by the projection rather
                    // than by storage order.
                    new CaseTimelineEntry
					{
						Action = "note-added",
						ActionDisplayName = "Note added",
						PerformedAt = newer,
						PerformedById = "alice-1",
						PerformedByName = "Alice",
					},
					new CaseTimelineEntry
					{
						Action = "task-completed",
						ActionDisplayName = "Task completed",
						Details = new() { ["taskId"] = "check-eligibility" },
						PerformedAt = older,
						PerformedById = "bob-1",
						PerformedByName = "Bob",
					},
				},
			},
			cancellationToken
		);

		var response = await client.GetAsync($"/cases/{id}", cancellationToken);
		response.StatusCode.Should().Be(HttpStatusCode.OK);

		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		TestAsserts.NotNull(body.Timeline).Should().SatisfyRespectively(
			first => first.Should().BeEquivalentTo(new { Action = "note-added", PerformedAt = newer }),
			second =>
			{
				second.Should().BeEquivalentTo(
					new
					{
						Action = "task-completed",
						ActionDisplayName = "Task completed",
						PerformedAt = older,
					}
				);
				second.Details.Should().Contain("taskId", "check-eligibility");
			}
		);
	}

	[Fact]
	public async Task Timeline_preserves_insertion_order_for_entries_with_identical_timestamps()
	{
		// Regression: when two entries share an exact PerformedAt
		// (common under FakeTimeProvider with the clock held still, and
		// possible in production when a single engine call appends two
		// entries back-to-back) the projection must keep their stored
		// insertion order reversed (newest-first) rather than fall back to
		// undefined behaviour from a tied OrderBy (RA-568).
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

		var id = Ulid.NewUlid().ToString();
		var t = new DateTime(2026, 4, 30, 9, 0, 0, DateTimeKind.Utc);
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
				Timeline =
				{
					new CaseTimelineEntry
					{
						Action = "note-added",
						ActionDisplayName = "Note added",
						Details = new() { ["sequence"] = "1" },
						PerformedAt = t,
					},
					new CaseTimelineEntry
					{
						Action = "task-completed",
						ActionDisplayName = "Task completed",
						Details = new() { ["sequence"] = "2" },
						PerformedAt = t,
					},
					new CaseTimelineEntry
					{
						Action = "state-changed",
						ActionDisplayName = "Action applied",
						Details = new() { ["sequence"] = "3" },
						PerformedAt = t,
					},
				},
			},
			cancellationToken
		);

		var response = await client.GetAsync($"/cases/{id}", cancellationToken);
		response.StatusCode.Should().Be(HttpStatusCode.OK);

		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<CaseResponse>(cancellationToken));
		TestAsserts.NotNull(body.Timeline).Select(e => e.Details["sequence"]).Should().Equal("3", "2", "1");
	}

	// ----------------------------------------------------------------
	// ADR-0005: mutation endpoints no longer gate on who submitted the
	// item — every mutation handler must reach the engine regardless of
	// submitter, since authorization is the frontend's responsibility now.
	// ----------------------------------------------------------------

	public static IEnumerable<TheoryDataRow<string, string, object?>> MutationCases() =>
		new TheoryDataRow<string, string, object?>[]
		{
			new("POST", "/cases/{id}/actions/approve", null)
			{
				TestDisplayName = "ApplyAction",
			},
			new("POST", "/cases/{id}/unassign", null) { TestDisplayName = "Unassign" },
			new("POST", "/cases/{id}/notes", new { text = "anything" })
			{
				TestDisplayName = "AddNote",
			},
		};

	[Theory]
	[MemberData(nameof(MutationCases))]
	public async Task Mutation_operates_on_item_regardless_of_submitter(
		string method,
		string pathTemplate,
		object? body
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

	/// <summary>
	/// Test factory backed by ephemeral MongoDB. <see cref="Persistence"/>
	/// is the real <see cref="ICasePersistence"/>; tests use it to
	/// seed and re-fetch documents instead of stubbing call results.
	/// <see cref="Recording"/> exposes the last <see cref="CaseQuery"/>
	/// passed through, for the few tests that need to assert how the
	/// endpoint built it.
	/// </summary>
	private sealed class TestApplicationFactory : WebApplicationFactory<Program>
	{
		private readonly MongoIntegrationFixture _fixture;
		private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName(
			"endpoints"
		);
		private readonly bool _includeAuthHeader;
		private readonly string? _userId;
		private readonly IReadOnlyCollection<CaseState>? _states;
		private readonly string? _nation;

		/// <summary>
		/// The client id allowed to create cases. Defaults to the client
		/// these tests call every endpoint as; set before the first request.
		/// </summary>
		public string IntakeClientId { get; set; } = "test-client";

		public TestApplicationFactory(
			MongoIntegrationFixture fixture,
			bool includeAuthHeader,
			string? userId,
			IReadOnlyCollection<CaseState>? states,
			string? nation
		)
		{
			_nation = nation;
			_fixture = fixture;
			_includeAuthHeader = includeAuthHeader;
			_userId = userId;
			_states = states;
		}

		public ICasePersistence Persistence => Recording.Inner;

		public RecordingPersistence Recording =>
			(RecordingPersistence)Services.GetRequiredService<ICasePersistence>();

		public Task SeedAsync(Case item, CancellationToken cancellationToken) =>
			Services
				.GetRequiredService<IMongoDbClientFactory>()
				.GetCollection<Case>("cases")
				.InsertOneAsync(item, cancellationToken: cancellationToken);

		/// <summary>
		/// Assigns a case straight in the store, leaving its version, timeline
		/// and audit events as they were, so a test can act as the assignee.
		/// </summary>
		public Task<UpdateResult> AssignInStoreAsync(string caseId, string userId, CancellationToken cancellationToken) =>
			Services
				.GetRequiredService<IMongoDbClientFactory>()
				.GetCollection<Case>("cases")
				.UpdateOneAsync(
					Builders<Case>.Filter.Eq(c => c.Id, caseId),
					Builders<Case>.Update.Set(c => c.AssignedToId, userId),
					cancellationToken: cancellationToken
				);

		public async Task<List<Case>> AllItemsAsync(CancellationToken cancellationToken)
		{
			var page = await Persistence.QueryAsync(
				new CaseQuery(Page: 1, PageSize: 100),
				cancellationToken
			);
			return page.Items.ToList();
		}

		public async Task<CaseCompletionEnvelope> LatestCompletionEnvelopeAsync(CancellationToken cancellationToken)
		{
			var auditEvents = Services
				.GetRequiredService<IMongoDbClientFactory>()
				.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName);
			var doc = await auditEvents
				.Find(e => e.CompletionEnvelope != null)
				.SortByDescending(e => e.Sequence)
				.FirstOrDefaultAsync(cancellationToken);
			return TestAsserts.NotNull(doc.CompletionEnvelope);
		}

		public async Task<List<AuditEvent>> AuditEventsForAsync(string caseId, CancellationToken cancellationToken) =>
			await Services
				.GetRequiredService<IMongoDbClientFactory>()
				.GetCollection<AuditEvent>(AuditEventService.AuditEventCollectionName)
				.Find(e => e.EntityId == $"case_{caseId}")
				.SortBy(e => e.Sequence)
				.ToListAsync(cancellationToken);

		protected override void ConfigureWebHost(IWebHostBuilder builder)
		{
			builder.UseSetting(CaseIntakePolicy.ClientIdKey, IntakeClientId);
			builder.ConfigureServices(services =>
			{
				services.RemoveAll<ICasePersistence>();
				services.RemoveAll<WasteRegulatorCaseManagement.Utils.Mongo.IMongoDbClientFactory>();
				var clientFactory = new TestMongoDbClientFactory(
					_fixture.ConnectionString,
					_databaseName
				);
				services.AddSingleton<WasteRegulatorCaseManagement.Utils.Mongo.IMongoDbClientFactory>(
					clientFactory
				);
				// The real CasePersistence is wrapped with a recording
				// layer so query-capture tests can observe the
				// CaseQuery the endpoint built. Behaviour is
				// otherwise end-to-end against ephemeral Mongo.
				services.AddSingleton<ICasePersistence>(sp => new RecordingPersistence(
					new CasePersistence(
						clientFactory,
						sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
						sp.GetRequiredService<CaseRegistry>(), new AuditEventService(clientFactory, TimeProvider.System))
				));
				services.UseCaseModuleConfigs(
					TestCaseType.Create(
						CaseType,
						"Test type",
						states: _states
					),
					TestCaseType.Reopenable(ReopenableCaseType)
				);
			});
		}

		protected override void ConfigureClient(HttpClient client)
		{
			base.ConfigureClient(client);
			if (_includeAuthHeader)
			{
				client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, "test-client");
			}
			if (_userId is not null)
			{
				client.DefaultRequestHeaders.Add("x-cdp-user-id", _userId);
			}
			if (_nation is not null)
			{
				client.DefaultRequestHeaders.Add("x-cdp-user-nation", _nation);
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				try
				{
					var clientFactory =
						Services.GetRequiredService<WasteRegulatorCaseManagement.Utils.Mongo.IMongoDbClientFactory>();
					clientFactory.GetClient().DropDatabase(_databaseName);
				}
				catch
				{
					// Best-effort cleanup; ephemeral instance dies with the
					// fixture anyway.
				}
			}
			base.Dispose(disposing);
		}
	}

	/// <summary>
	/// Pass-through wrapper around <see cref="ICasePersistence"/>
	/// that records the last <see cref="CaseQuery"/> the endpoint
	/// built. Behaviour is otherwise identical to the wrapped
	/// persistence — tests still go end-to-end against ephemeral Mongo.
	/// </summary>
	public sealed class RecordingPersistence(ICasePersistence inner) : ICasePersistence
	{
		public ICasePersistence Inner { get; } = inner;
		public CaseQuery? LastQuery { get; private set; }

		public Task CreateAsync(Case caseRecord, CancellationToken cancellationToken = default) =>
			Inner.CreateAsync(caseRecord, cancellationToken);

		public Task<Case?> GetByIdAsync(
			string id,
			CancellationToken cancellationToken = default
		) => Inner.GetByIdAsync(id, cancellationToken);

		public Task<Case?> FindBySourceSystemIdAsync(
			string caseType,
			string sourceSystemId,
			CancellationToken cancellationToken = default
		) => Inner.FindBySourceSystemIdAsync(caseType, sourceSystemId, cancellationToken);

		public Task<CasePage> QueryAsync(
			CaseQuery query,
			CancellationToken cancellationToken = default
		)
		{
			LastQuery = query;
			return Inner.QueryAsync(query, cancellationToken);
		}

		/// <summary>Awaited before each replace, so a test can line up concurrent writes.</summary>
		public Func<Task>? BeforeReplace { get; set; }

		public async Task ReplaceAsync(
			Case caseRecord,
			CaseCompletionEnvelopeContent? completionContent = null,
			CancellationToken cancellationToken = default
		)
		{
			if (BeforeReplace is { } beforeReplace)
			{
				await beforeReplace();
			}
			await Inner.ReplaceAsync(caseRecord, completionContent, cancellationToken);
		}
	}
}
