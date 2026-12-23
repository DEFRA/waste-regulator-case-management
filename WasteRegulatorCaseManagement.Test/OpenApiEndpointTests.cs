using AwesomeAssertions.Execution;
using WasteRegulatorCaseManagement.Test.TestSupport;
using System.Net;
using System.Text.Json;
using WasteRegulatorCaseManagement.Utils.Mongo;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace WasteRegulatorCaseManagement.Test;

public class OpenApiEndpointTests
{
	[Fact]
	public async Task OpenApi_document_is_served_at_conventional_route_without_auth()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new OpenApiFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync("/openapi/v1.json", ct);

		response.StatusCode.Should().Be(HttpStatusCode.OK);

		var body = await response.Content.ReadAsStringAsync(ct);
		using var document = JsonDocument.Parse(body);

		// Document must be a valid OpenAPI doc and include at least one
		// of the existing endpoints (a case framework route under
		// /cases is registered by MapCaseFrameworkEndpoints).
		document.RootElement.TryGetProperty("openapi", out _).Should().BeTrue();
		document.RootElement.TryGetProperty("paths", out var paths).Should().BeTrue();
		paths.ValueKind.Should().Be(JsonValueKind.Object);
		var pathNames = paths.EnumerateObject().Select(p => p.Name).ToArray();
		using var scope = new AssertionScope();
		pathNames.Should().NotBeEmpty();
		pathNames.Should().Contain(p => p.StartsWith("/cases", StringComparison.Ordinal));
	}

	[Theory]
	[InlineData("SubmitCase")]
	[InlineData("AssignCase")]
	[InlineData("AssignCases")]
	[InlineData("UnassignCases")]
	[InlineData("AddCaseNote")]
	[InlineData("ApplyCaseAction")]
	[InlineData("ApplySourceChange")]
	[InlineData("ReopenCase")]
	public async Task Request_body_example_is_present_for_known_operation(string operationId)
	{
		// Drift guard for CaseOpenApiExampleTransformer: if an
		// endpoint's .WithName(...) is renamed without updating the
		// transformer's lookup table, the example silently disappears
		// from the rendered Swagger UI. Asserting at the document level
		// catches both the rename-only and the example-removal cases.
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new OpenApiFactory();
		using var client = factory.CreateClient();

		var response = await client.GetAsync("/openapi/v1.json", ct);
		var body = await response.Content.ReadAsStringAsync(ct);
		using var document = JsonDocument.Parse(body);

		var found = false;
		foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject())
		{
			foreach (var op in path.Value.EnumerateObject())
			{
				if (!op.Value.TryGetProperty("operationId", out var opIdEl) ||
					opIdEl.GetString() != operationId)
				{
					continue;
				}

				op.Value.TryGetProperty("requestBody", out var requestBody).Should().BeTrue(
					$"Operation '{operationId}' must declare a requestBody");
				var json = requestBody.GetProperty("content").GetProperty("application/json");
				json.TryGetProperty("example", out _).Should().BeTrue(
					$"Operation '{operationId}' must have a request-body example wired " +
					"in CaseOpenApiExampleTransformer");
				found = true;
			}
		}

		found.Should().BeTrue($"Operation id '{operationId}' was not found in the OpenAPI document. " +
			"Either the endpoint was renamed or removed — update CaseOpenApiExampleTransformer " +
			"to match.");
	}

	[Fact]
	public async Task Apply_case_action_example_carries_the_actor_name_and_email()
	{
		// The CSoC completion event renders the actor's name and email from
		// the request body, so executing the pre-filled example in Swagger
		// UI's Try it out fails with 400 unless the example carries both.
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new OpenApiFactory();
		using var client = factory.CreateClient();

		var body = await client.GetStringAsync("/openapi/v1.json", ct);
		using var document = JsonDocument.Parse(body);

		var example = document.RootElement.GetProperty("paths").EnumerateObject()
			.SelectMany(path => path.Value.EnumerateObject())
			.Single(op => op.Value.TryGetProperty("operationId", out var id) &&
				id.GetString() == "ApplyCaseAction")
			.Value.GetProperty("requestBody").GetProperty("content")
			.GetProperty("application/json").GetProperty("example");

		example.GetProperty("actorName").GetString().Should().NotBeNullOrWhiteSpace();
		example.GetProperty("actorEmail").GetString().Should().NotBeNullOrWhiteSpace();
	}

	private sealed class OpenApiFactory : WebApplicationFactory<Program>
	{
		protected override void ConfigureWebHost(IWebHostBuilder builder)
		{
			builder.ConfigureServices(services =>
			{
				services.UseCaseModuleConfigs();
				// OpenAPI generation does not need a live Mongo client, but
				// the host wires one up. Stub it so the factory boots.
				services.RemoveAll<IMongoDbClientFactory>();
				services.AddSingleton(Substitute.For<IMongoDbClientFactory>());
			});
		}
	}
}
