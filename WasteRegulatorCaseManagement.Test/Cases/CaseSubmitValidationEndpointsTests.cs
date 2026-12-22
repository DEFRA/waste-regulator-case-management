using System.Net;
using System.Net.Http.Json;
using System.Text;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Mvc;
using NUlid;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>POST /cases</c>: refusing an invalid or unauthorised request, against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseSubmitValidationEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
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
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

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

		var response = await client.PostAsync(
			"/cases",
			new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		(await factory.AllItemsAsync(cancellationToken)).Should().BeEmpty();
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

		var response = await client.PostAsync(
			"/cases",
			new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
			cancellationToken
		);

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

		var response = await client.PostAsync(
			"/cases",
			new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Detail.Should().Be(expectedDetail);
	}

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
}
