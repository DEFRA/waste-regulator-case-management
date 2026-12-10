using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Mvc;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// End-to-end HTTP tests for <c>POST /cases/unassign</c> against ephemeral MongoDB.
/// </summary>
public class CaseBulkUnassignEndpointsTests
{
	private static readonly string[] s_singleCaseId = ["id-1"];
	private static readonly string[] s_caseIdsWithBlank = ["id-1", "  "];

	private readonly MongoIntegrationFixture _fixture;

	public CaseBulkUnassignEndpointsTests(MongoIntegrationFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task Bulk_unassign_unassigns_ten_mixed_producer_type_csoc_cases_in_one_request()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "bulkunassignep", userId: "alice-1");
		using var client = factory.CreateClient();

		var caseIds = new List<string>();
		for (var i = 0; i < 10; i++)
		{
			var producerType = i % 2 == 0 ? "DIRECT_PRODUCER" : "COMPLIANCE_SCHEME";
			var caseRecord = CaseAssignEndpointTestFactory.NewCsocCase(
				producerType: producerType,
				configure: c =>
				{
					c.AssignedToId = "alice-1";
					c.AssignedToName = "Alice Example";
					c.AssignedAt = DateTime.UtcNow.AddMinutes(-10);
					c.AssignedBy = "alice-1";
				}
			);
			await factory.SeedAsync(caseRecord, ct);
			caseIds.Add(caseRecord.Id);
		}

		var response = await client.PostAsJsonAsync(
			"/cases/unassign",
			new
			{
				caseIds,
				actorName = "Alice Example",
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var rawJson = await response.Content.ReadAsStringAsync(ct);
		var body = TestAsserts.NotNull(
			JsonSerializer.Deserialize<BulkUnassignCasesResponse>(rawJson, JsonSerializerOptions.Web)
		);

		using var scope = new AssertionScope();
		body.Unassigned.Should().HaveCount(10);
		body.Failed.Should().BeEmpty();
		body.Unassigned.Select(c => c.Id).Should().Equal(caseIds);
		body.Unassigned.Should().AllSatisfy(c => c.Should().BeEquivalentTo(new
		{
			AssignedToId = (string?)null,
			AssignedToName = (string?)null,
			AssignedAt = (DateTime?)null,
			AssignedBy = (string?)null,
		}));

		using var doc = JsonDocument.Parse(rawJson);
		foreach (var item in doc.RootElement.GetProperty("unassigned").EnumerateArray())
		{
			item.TryGetProperty("timeline", out _).Should().BeFalse();
			item.TryGetProperty("decision", out _).Should().BeFalse();
		}

		foreach (var id in caseIds)
		{
			var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(id, ct));
			var entry = persisted.Timeline.Should().ContainSingle(e => e.Action == "unassigned").Subject;
			entry.Details.Should().BeEquivalentTo(new Dictionary<string, string?>
			{
				["previousAssigneeId"] = "alice-1",
				["previousAssigneeName"] = "Alice Example",
			});
		}
	}

	[Fact]
	public async Task Bulk_unassign_returns_partial_success_for_mixed_cases()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "bulkunassignep", userId: "alice-1");
		using var client = factory.CreateClient();

		var assigned = CaseAssignEndpointTestFactory.NewCsocCase(configure: c =>
		{
			c.AssignedToId = "alice-1";
			c.AssignedToName = "Alice Example";
			c.AssignedBy = "alice-1";
		});
		var alreadyOpen = CaseAssignEndpointTestFactory.NewCsocCase();
		var crossNation = CaseAssignEndpointTestFactory.NewCsocCase(
			nation: "WALES",
			configure: c =>
			{
				c.AssignedToId = "welsh-user";
				c.AssignedToName = "Welsh User";
				c.AssignedBy = "welsh-user";
			}
		);
		var concluded = CaseAssignEndpointTestFactory.NewCsocCase(configure: c =>
		{
			c.StateId = "ACCEPTED";
			c.IsTerminal = true;
			c.AssignedToId = "alice-1";
			c.AssignedToName = "Alice Example";
			c.AssignedBy = "alice-1";
		});

		await factory.SeedAsync(assigned, ct);
		await factory.SeedAsync(alreadyOpen, ct);
		await factory.SeedAsync(crossNation, ct);
		await factory.SeedAsync(concluded, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/unassign",
			new
			{
				caseIds = new[] { assigned.Id, alreadyOpen.Id, crossNation.Id, concluded.Id },
				actorName = "Alice Example",
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<BulkUnassignCasesResponse>(ct));

		using var scope = new AssertionScope();
		body.Unassigned.Select(c => c.Id).Should().Equal(assigned.Id, alreadyOpen.Id);
		body.Failed.Should().BeEquivalentTo([
			new { CaseId = crossNation.Id, Reason = BulkUnassignFailureReasons.NotFound },
			new { CaseId = concluded.Id, Reason = BulkUnassignFailureReasons.TerminalState },
		]);

		var persistedAlreadyOpen = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(alreadyOpen.Id, ct));
		persistedAlreadyOpen.Version.Should().Be(0);
		persistedAlreadyOpen.Timeline.Should().BeEmpty();
	}

	[Fact]
	public async Task Bulk_unassign_returns_200_with_empty_unassigned_when_all_cases_are_ineligible()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(
			_fixture,
			"bulkunassignep",
			userId: "alice-1",
			nation: "ENGLAND"
		);
		using var client = factory.CreateClient();

		var otherNation = CaseAssignEndpointTestFactory.NewCsocCase(nation: "WALES");
		var concluded = CaseAssignEndpointTestFactory.NewCsocCase(configure: c =>
		{
			c.StateId = "ACCEPTED";
			c.IsTerminal = true;
		});
		await factory.SeedAsync(otherNation, ct);
		await factory.SeedAsync(concluded, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/unassign",
			new
			{
				caseIds = new[] { otherNation.Id, concluded.Id },
				actorName = "Alice Example",
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<BulkUnassignCasesResponse>(ct));

		using var scope = new AssertionScope();
		body.Unassigned.Should().BeEmpty();
		body.Failed.Should().BeEquivalentTo([
			new { CaseId = otherNation.Id, Reason = BulkUnassignFailureReasons.NotFound },
			new { CaseId = concluded.Id, Reason = BulkUnassignFailureReasons.TerminalState },
		]);
	}

	[Theory]
	[InlineData(false, "alice-1", "ENGLAND", HttpStatusCode.Unauthorized)]
	[InlineData(true, null, "ENGLAND", HttpStatusCode.Unauthorized)]
	[InlineData(true, "alice-1", null, HttpStatusCode.Forbidden)]
	public async Task Bulk_unassign_enforces_client_id_user_id_and_nation_headers(
		bool includeClientId,
		string? userId,
		string? nation,
		HttpStatusCode expectedStatus
	)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(
			_fixture,
			"bulkunassignep",
			includeClientId,
			userId,
			nation
		);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases/unassign",
			new { caseIds = new[] { Ulid.NewUlid().ToString() } },
			ct
		);

		response.StatusCode.Should().Be(expectedStatus);
	}

	public static IEnumerable<TheoryDataRow<string>> InvalidPayloadCases()
	{
		var tooManyIds = Enumerable.Range(0, CaseService.MaxBulkUnassignCount + 1)
			.Select(_ => Ulid.NewUlid().ToString())
			.ToArray();
		var overLengthCaseId = new string('i', CaseService.MaxCaseIdLength + 1);
		var overLengthName = new string('x', CaseService.MaxActorNameLength + 1);

		return
		[
			new(JsonSerializer.Serialize(new { actorName = "Alice" })) { TestDisplayName = "Missing caseIds" },
			new(JsonSerializer.Serialize(new { caseIds = Array.Empty<string>() })) { TestDisplayName = "Empty caseIds" },
			new(JsonSerializer.Serialize(new { caseIds = tooManyIds })) { TestDisplayName = "Over 100 caseIds" },
			new(JsonSerializer.Serialize(new { caseIds = s_caseIdsWithBlank })) { TestDisplayName = "Blank entry in caseIds" },
			new(JsonSerializer.Serialize(new { caseIds = new[] { overLengthCaseId } })) { TestDisplayName = "CaseId over 128" },
			new(JsonSerializer.Serialize(new { caseIds = s_singleCaseId, actorName = overLengthName })) { TestDisplayName = "ActorName over 256" },
		];
	}

	[Theory]
	[MemberData(nameof(InvalidPayloadCases))]
	public async Task Bulk_unassign_returns_400_for_invalid_request_payload(string payloadJson)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "bulkunassignep", userId: "alice-1");
		using var client = factory.CreateClient();

		var response = await client.PostAsync(
			"/cases/unassign",
			new StringContent(payloadJson, Encoding.UTF8, "application/json"),
			ct
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(ct));
		problem.Should().BeEquivalentTo(new
		{
			Status = 400,
			Title = "Invalid action",
		});
		problem.Detail.Should().NotBeNullOrWhiteSpace();
	}

	[Theory]
	[InlineData("{ \"caseIds\": [")]
	[InlineData("[1,2,3]")]
	[InlineData("{ \"caseIds\": [\"01JDF8Q4R7S2T3V4W5X6Y7Z8A9\"], \"actorName\": 42 }")]
	public async Task Bulk_unassign_returns_400_for_malformed_or_untyped_json(string rawJson)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "bulkunassignep", userId: "alice-1");
		using var client = factory.CreateClient();

		var response = await client.PostAsync(
			"/cases/unassign",
			new StringContent(rawJson, Encoding.UTF8, "application/json"),
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Bulk_unassign_records_the_actor_name_from_the_body_on_the_timeline()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "bulkunassignep", userId: "actor-1");
		using var client = factory.CreateClient();

		var seeded = CaseAssignEndpointTestFactory.NewCsocCase(configure: c =>
		{
			c.AssignedToId = "alice-1";
			c.AssignedToName = "Alice Example";
			c.AssignedBy = "alice-1";
		});
		await factory.SeedAsync(seeded, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/unassign",
			new
			{
				caseIds = new[] { seeded.Id },
				actorName = "Gwŷn Caseworker",
			},
			ct
		);

		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(seeded.Id, ct));
		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		persisted.Timeline.Should().ContainSingle(e => e.Action == "unassigned")
			.Which.Should().BeEquivalentTo(new { PerformedById = "actor-1", PerformedByName = "Gwŷn Caseworker" });
	}

	[Fact]
	public async Task Bulk_unassign_operates_on_item_regardless_of_submitter()
	{
		// ADR-0005: authorization is the frontend's responsibility, so the
		// backend must accept any authenticated caller regardless of who
		// submitted the case.
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new CaseAssignEndpointTestFactory(_fixture, "bulkunassignep", userId: "actor-1");
		using var client = factory.CreateClient();

		var seeded = CaseAssignEndpointTestFactory.NewCsocCase(
			submittedBy: "other-tenant",
			configure: c =>
			{
				c.AssignedToId = "alice-1";
				c.AssignedToName = "Alice";
				c.AssignedBy = "alice-1";
			}
		);
		await factory.SeedAsync(seeded, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/unassign",
			new { caseIds = new[] { seeded.Id } },
			ct
		);

		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<BulkUnassignCasesResponse>(ct));
		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.OK);
		body.Failed.Should().BeEmpty();
		body.Unassigned.Should().BeEquivalentTo([new { Id = seeded.Id, AssignedToId = (string?)null }]);
	}
}
