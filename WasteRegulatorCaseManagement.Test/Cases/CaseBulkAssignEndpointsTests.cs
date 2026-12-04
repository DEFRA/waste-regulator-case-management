using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NUlid;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Auth;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Mongo;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// End-to-end HTTP tests for <c>POST /cases/assign</c> against ephemeral MongoDB.
/// </summary>
public class CaseBulkAssignEndpointsTests
{
	private readonly MongoIntegrationFixture _fixture;

	public CaseBulkAssignEndpointsTests(MongoIntegrationFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task Bulk_assign_assigns_ten_mixed_producer_type_csoc_cases_in_one_request()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "alice-1");
		using var client = factory.CreateClient();

		var caseIds = new List<string>();
		for (var i = 0; i < 10; i++)
		{
			var producerType = i % 2 == 0 ? "DIRECT_PRODUCER" : "COMPLIANCE_SCHEME";
			var caseRecord = NewCsocCase(producerType: producerType);
			await factory.SeedAsync(caseRecord, ct);
			caseIds.Add(caseRecord.Id);
		}

		var response = await client.PostAsJsonAsync(
			"/cases/assign",
			new
			{
				caseIds,
				assigneeId = "alice-1",
				assigneeName = "Alice Example",
				actorName = "Alice Example",
				onlyIfUnassigned = true,
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var rawJson = await response.Content.ReadAsStringAsync(ct);
		var body = TestAsserts.NotNull(JsonSerializer.Deserialize<BulkAssignCasesResponse>(rawJson, JsonSerializerOptions.Web));

		using var scope = new AssertionScope();
		body.Assigned.Should().HaveCount(10);
		body.Failed.Should().BeEmpty();
		body.Assigned.Select(c => c.Id).Should().Equal(caseIds);
		body.Assigned.Should().AllSatisfy(c =>
		{
			c.Should().BeEquivalentTo(new
			{
				AssignedToId = "alice-1",
				AssignedToName = "Alice Example",
				AssignedBy = "alice-1",
			});
			c.AssignedAt.Should().NotBeNull();
		});

		using var doc = JsonDocument.Parse(rawJson);
		foreach (var item in doc.RootElement.GetProperty("assigned").EnumerateArray())
		{
			item.TryGetProperty("timeline", out _).Should().BeFalse();
			item.TryGetProperty("decision", out _).Should().BeFalse();
		}
	}

	[Fact]
	public async Task Bulk_assign_returns_partial_success_when_some_cases_are_already_assigned()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "alice-1");
		using var client = factory.CreateClient();

		var first = NewCsocCase();
		var second = NewCsocCase();
		var alreadyTaken = NewCsocCase(configure: c =>
		{
			c.AssignedToId = "jason-1";
			c.AssignedToName = "Jason Smith";
			c.AssignedBy = "jason-1";
		});

		await factory.SeedAsync(first, ct);
		await factory.SeedAsync(alreadyTaken, ct);
		await factory.SeedAsync(second, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/assign",
			new
			{
				caseIds = new[] { first.Id, alreadyTaken.Id, second.Id },
				assigneeId = "alice-1",
				assigneeName = "Alice Example",
				actorName = "Alice Example",
				onlyIfUnassigned = true,
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<BulkAssignCasesResponse>(ct));

		using var scope = new AssertionScope();
		body.Assigned.Select(c => c.Id).Should().Equal(first.Id, second.Id);
		body.Failed.Should().BeEquivalentTo([
			new
			{
				CaseId = alreadyTaken.Id,
				Reason = BulkAssignFailureReasons.AlreadyAssigned,
			},
		]);

		var persistedTaken = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(alreadyTaken.Id, ct));
		persistedTaken.Should().BeEquivalentTo(new
		{
			AssignedToId = "jason-1",
			AssignedToName = "Jason Smith",
			Version = 0,
		});
	}

	[Fact]
	public async Task Bulk_assign_returns_200_with_empty_assigned_when_all_cases_are_ineligible()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "alice-1", nation: "ENGLAND");
		using var client = factory.CreateClient();

		var otherNation = NewCsocCase(nation: "WALES");
		var concluded = NewCsocCase(configure: c =>
		{
			c.StateId = "ACCEPTED";
			c.IsTerminal = true;
		});
		await factory.SeedAsync(otherNation, ct);
		await factory.SeedAsync(concluded, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/assign",
			new
			{
				caseIds = new[] { otherNation.Id, concluded.Id },
				assigneeId = "alice-1",
				assigneeName = "Alice Example",
				actorName = "Alice Example",
				onlyIfUnassigned = true,
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<BulkAssignCasesResponse>(ct));

		using var scope = new AssertionScope();
		body.Assigned.Should().BeEmpty();
		body.Failed.Should().BeEquivalentTo([
			new { CaseId = otherNation.Id, Reason = BulkAssignFailureReasons.NotFound },
			new { CaseId = concluded.Id, Reason = BulkAssignFailureReasons.TerminalState },
		]);
	}

	[Theory]
	[InlineData(false, "alice-1", "ENGLAND", HttpStatusCode.Unauthorized)]
	[InlineData(true, null, "ENGLAND", HttpStatusCode.Unauthorized)]
	[InlineData(true, "alice-1", null, HttpStatusCode.Forbidden)]
	public async Task Bulk_assign_enforces_client_id_user_id_and_nation_headers(
		bool includeClientId,
		string? userId,
		string? nation,
		HttpStatusCode expectedStatus
	)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, includeClientId, userId, nation);
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases/assign",
			new
			{
				caseIds = new[] { Ulid.NewUlid().ToString() },
				assigneeId = "alice-1",
			},
			ct
		);

		response.StatusCode.Should().Be(expectedStatus);
	}

	[Fact]
	public async Task Bulk_assign_omitted_onlyIfUnassigned_defaults_to_false_and_reassigns()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "alice-1");
		using var client = factory.CreateClient();

		var existing = NewCsocCase(configure: c =>
		{
			c.AssignedToId = "jason-1";
			c.AssignedToName = "Jason Smith";
			c.AssignedBy = "jason-1";
		});
		await factory.SeedAsync(existing, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/assign",
			new
			{
				caseIds = new[] { existing.Id },
				assigneeId = "alice-1",
				assigneeName = "Alice Example",
				actorName = "Alice Example",
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<BulkAssignCasesResponse>(ct));

		using var scope = new AssertionScope();
		body.Failed.Should().BeEmpty();
		body.Assigned.Should().BeEquivalentTo([
			new
			{
				Id = existing.Id,
				AssignedToId = "alice-1",
				AssignedToName = "Alice Example",
				AssignedBy = "alice-1",
			},
		]);
	}

	public static IEnumerable<TheoryDataRow<object>> InvalidPayloadCases()
	{
		var tooManyIds = Enumerable.Range(0, CaseService.MaxBulkAssignCount + 1)
			.Select(_ => Ulid.NewUlid().ToString())
			.ToArray();
		var overLengthAssigneeId = new string('a', CaseService.MaxAssigneeIdLength + 1);
		var overLengthName = new string('x', CaseService.MaxActorNameLength + 1);

		return
		[
			new(new { assigneeId = "alice-1" }) { TestDisplayName = "Missing caseIds" },
			new(new { caseIds = Array.Empty<string>(), assigneeId = "alice-1" }) { TestDisplayName = "Empty caseIds" },
			new(new { caseIds = tooManyIds, assigneeId = "alice-1" }) { TestDisplayName = "Over 100 caseIds" },
			new(new { caseIds = new[] { "id-1", "  " }, assigneeId = "alice-1" }) { TestDisplayName = "Blank entry in caseIds" },
			new(new { caseIds = new[] { "id-1" }, assigneeId = "  " }) { TestDisplayName = "Blank assigneeId" },
			new(new { caseIds = new[] { "id-1" }, assigneeId = overLengthAssigneeId }) { TestDisplayName = "AssigneeId over 128" },
			new(new { caseIds = new[] { "id-1" }, assigneeId = "alice-1", actorName = overLengthName }) { TestDisplayName = "ActorName over 256" },
			new(new { caseIds = new[] { "id-1" }, assigneeId = "alice-1", assigneeName = overLengthName }) { TestDisplayName = "AssigneeName over 256" },
		];
	}

	[Theory]
	[MemberData(nameof(InvalidPayloadCases))]
	public async Task Bulk_assign_returns_400_for_invalid_request_payload(object payload)
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "alice-1");
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync("/cases/assign", payload, ct);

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

	[Fact]
	public async Task Bulk_assign_returns_400_for_malformed_json()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "alice-1");
		using var client = factory.CreateClient();

		var response = await client.PostAsync(
			"/cases/assign",
			new StringContent("{ \"caseIds\": [", Encoding.UTF8, "application/json"),
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Bulk_assign_returns_bad_request_when_body_is_not_a_json_object()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "alice-1");
		using var client = factory.CreateClient();

		var response = await client.PostAsync(
			"/cases/assign",
			new StringContent("[1,2,3]", Encoding.UTF8, "application/json"),
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Bulk_assign_rejects_a_non_string_assigneeName()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "alice-1");
		using var client = factory.CreateClient();

		var response = await client.PostAsJsonAsync(
			"/cases/assign",
			new { caseIds = new[] { Ulid.NewUlid().ToString() }, assigneeId = "alice-1", assigneeName = 42 },
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
	}

	[Fact]
	public async Task Bulk_assign_records_the_actor_name_from_the_body_on_the_timeline()
	{
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "actor-1");
		using var client = factory.CreateClient();

		var seeded = NewCsocCase();
		await factory.SeedAsync(seeded, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/assign",
			new
			{
				caseIds = new[] { seeded.Id },
				assigneeId = "alice-1",
				assigneeName = "Alice Example",
				actorName = "Gwŷn Caseworker",
			},
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var persisted = TestAsserts.NotNull(await factory.Persistence.GetByIdAsync(seeded.Id, ct));
		persisted.Timeline.Should().ContainSingle(e => e.Action == "assigned")
			.Which.Should().BeEquivalentTo(new { PerformedById = "actor-1", PerformedByName = "Gwŷn Caseworker" });
	}

	[Fact]
	public async Task Bulk_assign_operates_on_item_regardless_of_submitter()
	{
		// ADR-0005: authorization is the frontend's responsibility, so the
		// backend must accept any authenticated caller regardless of who
		// submitted the case.
		var ct = TestContext.Current.CancellationToken;
		await using var factory = new BulkAssignFactory(_fixture, userId: "actor-1");
		using var client = factory.CreateClient();

		var seeded = NewCsocCase(submittedBy: "other-tenant");
		await factory.SeedAsync(seeded, ct);

		var response = await client.PostAsJsonAsync(
			"/cases/assign",
			new { caseIds = new[] { seeded.Id }, assigneeId = "alice-1", assigneeName = "Alice" },
			ct
		);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		var body = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<BulkAssignCasesResponse>(ct));
		body.Assigned.Should().ContainSingle(c => c.Id == seeded.Id && c.AssignedToId == "alice-1");
	}

	private static Case NewCsocCase(
		string producerType = "DIRECT_PRODUCER",
		string nation = "ENGLAND",
		string submittedBy = "case-intake-processor",
		Action<Case>? configure = null
	)
	{
		var caseRecord = new Case
		{
			Id = Ulid.NewUlid().ToString(),
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = nation,
			OrgId = "org-00456",
			ProducerType = producerType,
			CaseType = "CSoC",
			StateId = "SUBMITTED",
			SubmittedBy = submittedBy,
		};
		configure?.Invoke(caseRecord);
		return caseRecord;
	}

	private sealed class BulkAssignFactory : WebApplicationFactory<Program>
	{
		private readonly MongoIntegrationFixture _fixture;
		private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("bulkep");
		private readonly bool _includeClientId;
		private readonly string? _userId;
		private readonly string? _nation;

		public BulkAssignFactory(
			MongoIntegrationFixture fixture,
			bool includeClientId = true,
			string? userId = "test-user",
			string? nation = "ENGLAND"
		)
		{
			_fixture = fixture;
			_includeClientId = includeClientId;
			_userId = userId;
			_nation = nation;
		}

		public ICasePersistence Persistence => Services.GetRequiredService<ICasePersistence>();

		public Task SeedAsync(Case item, CancellationToken cancellationToken) =>
			Services
				.GetRequiredService<IMongoDbClientFactory>()
				.GetCollection<Case>("cases")
				.InsertOneAsync(item, cancellationToken: cancellationToken);

		protected override void ConfigureWebHost(IWebHostBuilder builder)
		{
			builder.ConfigureServices(services =>
			{
				services.RemoveAll<ICasePersistence>();
				services.RemoveAll<IMongoDbClientFactory>();
				var clientFactory = new TestMongoDbClientFactory(_fixture.ConnectionString, _databaseName);
				services.AddSingleton<IMongoDbClientFactory>(clientFactory);
				services.AddSingleton<ICasePersistence>(sp => new CasePersistence(
					clientFactory,
					sp.GetRequiredService<ILoggerFactory>(),
					sp.GetRequiredService<CaseRegistry>(),
					new AuditEventService(clientFactory, TimeProvider.System)
				));
				services.UseCaseModuleConfigs();
			});
		}

		protected override void ConfigureClient(HttpClient client)
		{
			base.ConfigureClient(client);
			if (_includeClientId)
			{
				client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, "frontend");
			}
			if (_userId is not null)
			{
				client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultUserIdHeaderName, _userId);
			}
			if (_nation is not null)
			{
				client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultNationHeaderName, _nation);
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				try
				{
					var clientFactory = Services.GetRequiredService<IMongoDbClientFactory>();
					clientFactory.GetClient().DropDatabase(_databaseName);
				}
				catch
				{
					// Best-effort.
				}
			}
			base.Dispose(disposing);
		}
	}
}
