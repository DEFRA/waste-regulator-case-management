using System.Net;
using System.Net.Http.Json;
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

public class CaseSearchEndpointsTests
{
	private const string CaseType = "CSoC";
	private readonly MongoIntegrationFixture _fixture;

	public CaseSearchEndpointsTests(MongoIntegrationFixture fixture) => _fixture = fixture;

	[Fact]
	public async Task Search_matches_organisation_name_partially_and_ignoring_case()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		var match = SearchableCase("Halton Foods Ltd", "100245");
		await factory.SeedAsync(match, cancellationToken);
		await factory.SeedAsync(SearchableCase("Other Producer Ltd", "100999"), cancellationToken);

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				"/cases/search?caseType=CSoC&producerType=DIRECT_PRODUCER&search=HALTON&relevantYear=2026",
				cancellationToken
			)
		);

		var item = body.Items.Should().ContainSingle().Subject;
		using var scope = new AssertionScope();
		item.Id.Should().Be(match.Id);
		item.DisplayData["organisationName"].Value.Should().Be("Halton Foods Ltd");
		item.DisplayData["organisationReference"].Value.Should().Be("100245");
		item.StateId.Should().Be("submitted");
		item.AssignedToName.Should().BeNull();
		item.ClosedByName.Should().BeNull();
	}

	[Fact]
	public async Task Search_matches_organisation_id_partially()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		var match = SearchableCase("Halton Foods Ltd", "100245");
		await factory.SeedAsync(match, cancellationToken);
		await factory.SeedAsync(SearchableCase("Other Producer Ltd", "200245"), cancellationToken);

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				"/cases/search?search=10024&relevantYear=2026",
				cancellationToken
			)
		);

		body.Items.Should().ContainSingle().Which.Id.Should().Be(match.Id);
	}

	[Fact]
	public async Task Search_returns_only_the_requested_producer_type()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		var producer = SearchableCase("Shared Name Direct Ltd", "100601", producerType: "DIRECT_PRODUCER");
		await factory.SeedAsync(producer, cancellationToken);
		await factory.SeedAsync(
			SearchableCase("Shared Name Scheme Ltd", "200601", producerType: "COMPLIANCE_SCHEME"),
			cancellationToken
		);

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				"/cases/search?producerType=DIRECT_PRODUCER&search=Shared%20Name&relevantYear=2026",
				cancellationToken
			)
		);

		body.Items.Should().ContainSingle().Which.Id.Should().Be(producer.Id);
	}

	[Fact]
	public async Task Search_returns_only_the_callers_nation()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		var england = SearchableCase("Nation Filter EA Ltd", "100603");
		await factory.SeedAsync(england, cancellationToken);
		await factory.SeedAsync(
			SearchableCase("Nation Filter SEPA Ltd", "100604", nation: "SCOTLAND"),
			cancellationToken
		);

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				"/cases/search?search=Nation%20Filter&relevantYear=2026",
				cancellationToken
			)
		);

		body.Items.Should().ContainSingle().Which.Id.Should().Be(england.Id);
	}

	[Fact]
	public async Task Search_returns_only_the_requested_obligation_year()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		var current = SearchableCase("Year Filter Current Ltd", "100801", obligationYear: "2026");
		await factory.SeedAsync(current, cancellationToken);
		await factory.SeedAsync(
			SearchableCase("Year Filter Previous Ltd", "100802", obligationYear: "2025"),
			cancellationToken
		);

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				"/cases/search?search=Year%20Filter&relevantYear=2026",
				cancellationToken
			)
		);

		body.Items.Should().ContainSingle().Which.Id.Should().Be(current.Id);
	}

	[Fact]
	public async Task Search_returns_closed_by_name_for_a_concluded_case()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		var closed = SearchableCase("Closed Producer Ltd", "100901");
		closed.StateId = "approved";
		closed.IsTerminal = true;
		closed.ClosedByName = "Alex Regulator";
		await factory.SeedAsync(closed, cancellationToken);

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				"/cases/search?search=Closed%20Producer&relevantYear=2026",
				cancellationToken
			)
		);

		body.Items.Should().ContainSingle().Which.ClosedByName.Should().Be("Alex Regulator");
	}

	[Fact]
	public async Task Search_requires_search()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();

		var response = await client.GetAsync("/cases/search?relevantYear=2026", cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		using var scope = new AssertionScope();
		problem.Title.Should().Be("Invalid request");
		problem.Detail.Should().Be("'search' is required and must be a non-empty string.");
	}

	[Fact]
	public async Task Search_rejects_whitespace_only_search()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();

		var response = await client.GetAsync("/cases/search?search=%20%20%20&relevantYear=2026", cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		problem.Title.Should().Be("Invalid request");
	}

	[Fact]
	public async Task Search_requires_a_nation()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture, nation: null);
		using var client = factory.CreateClient();

		var response = await client.GetAsync("/cases/search?search=Halton&relevantYear=2026", cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		using var scope = new AssertionScope();
		problem.Title.Should().Be("Not authorised");
		problem.Detail.Should().Contain("requires a 'user:nation' claim");
	}

	[Theory]
	[InlineData("", false)]
	[InlineData("&sort=date", false)]
	[InlineData("&sort=date&dir=desc", false)]
	[InlineData("&sort=date&dir=asc", true)]
	[InlineData("&dir=asc", true)]
	[InlineData("&sort=unknown&dir=asc", true)]
	public async Task Search_orders_by_submitted_date_newest_first_unless_ascending(string sort, bool expectOldestFirst)
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		var middle = SearchableCase(
			"Sort Order Middle Ltd", "100701", submittedAt: new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc));
		var newer = SearchableCase(
			"Sort Order Newer Ltd", "100702", submittedAt: new DateTime(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc));
		var older = SearchableCase(
			"Sort Order Older Ltd", "100703", submittedAt: new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc));
		foreach (var item in new[] { middle, newer, older })
		{
			await factory.SeedAsync(item, cancellationToken);
		}

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				$"/cases/search?search=Sort%20Order&relevantYear=2026{sort}",
				cancellationToken
			)
		);

		string[] newestFirst = [newer.Id, middle.Id, older.Id];
		body.Items.Select(i => i.Id).Should().Equal(expectOldestFirst ? newestFirst.Reverse() : newestFirst);
	}

	[Fact]
	public async Task Search_returns_pagination_metadata()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		for (var i = 0; i < 3; i++)
		{
			await factory.SeedAsync(
				SearchableCase($"Page Meta {i} Ltd", $"10075{i}"),
				cancellationToken
			);
		}

		var body = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				"/cases/search?search=Page%20Meta&relevantYear=2026&page=2&pageSize=2",
				cancellationToken
			)
		);

		using var scope = new AssertionScope();
		body.Items.Should().ContainSingle();
		body.Should().BeEquivalentTo(new { TotalCount = 3L, Page = 2, PageSize = 2 });
	}

	[Fact]
	public async Task Search_rejects_page_above_cap()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();

		var response = await client.GetAsync(
			$"/cases/search?search=Acme&relevantYear=2026&page={CaseQuery.MaxPage + 1}",
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
		var problem = TestAsserts.NotNull(await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken));
		using var scope = new AssertionScope();
		problem.Title.Should().Be("Page out of range");
		problem.Detail.Should().Be($"'page' must be <= {CaseQuery.MaxPage}.");
	}

	[Fact]
	public async Task List_search_still_matches_the_start_of_the_case_id()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new SearchFactory(_fixture);
		using var client = factory.CreateClient();
		var listed = SearchableCase("Halton Foods Ltd", "100245");
		await factory.SeedAsync(listed, cancellationToken);

		var byName = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>("/cases?search=Halton", cancellationToken)
		);
		var byId = TestAsserts.NotNull(
			await client.GetFromJsonAsync<CaseListResponse>(
				$"/cases?search={listed.Id[..8]}",
				cancellationToken
			)
		);

		using var scope = new AssertionScope();
		byName.Items.Should().BeEmpty();
		byId.Items.Should().ContainSingle().Which.Id.Should().Be(listed.Id);
	}

	[Fact]
	public async Task Search_returns_a_reopened_CSoC_case_with_the_actions_its_state_allows()
	{
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = new CaseEndpointsTestFactory(_fixture);
		using var client = factory.CreateClient();
		var caseId = await CaseEndpointsTestBase.ReopenedCSoCCaseAsync(client, cancellationToken, "Reopened Search Ltd");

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
		await using var factory = new CaseEndpointsTestFactory(_fixture);
		using var client = factory.CreateClient();
		var caseId = await CaseEndpointsTestBase.ClosedAfterReopenCSoCCaseAsync(client, actionId, cancellationToken, "Closed Again Search Ltd");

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

	private static Case SearchableCase(
		string organisationName,
		string organisationReference,
		string producerType = "DIRECT_PRODUCER",
		string nation = "ENGLAND",
		string obligationYear = "2026",
		DateTime? submittedAt = null
	)
	{
		var at = submittedAt ?? DateTime.UtcNow;
		var display = new Dictionary<string, CaseDisplayField>
		{
			["organisationName"] = new(organisationName, "string"),
			["organisationReference"] = new(organisationReference, "string"),
			["obligationYear"] = new(obligationYear, "number"),
		};

		return new()
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = nation,
			OrgId = Ulid.NewUlid().ToString(),
			Id = Ulid.NewUlid().ToString(),
			CaseType = CaseType,
			StateId = "submitted",
			SubmittedAt = at,
			LastModifiedAt = at,
			SubmittedBy = "test-client",
			ProducerType = producerType,
			DisplayData = display,
		};
	}

	private sealed class SearchFactory : WebApplicationFactory<Program>
	{
		private readonly MongoIntegrationFixture _fixture;
		private readonly string _databaseName = MongoIntegrationFixture.NewDatabaseName("search");
		private readonly string? _nation;

		public SearchFactory(MongoIntegrationFixture fixture, string? nation = "ENGLAND")
		{
			_fixture = fixture;
			_nation = nation;
		}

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
				services.AddSingleton<ICasePersistence>(sp =>
					new CasePersistence(
						clientFactory,
						sp.GetRequiredService<ILoggerFactory>(),
						sp.GetRequiredService<CaseRegistry>(),
						new AuditEventService(clientFactory, TimeProvider.System)
					)
				);
				services.UseCaseModuleConfigs(
					TestCaseType.Create(
						CaseType,
						"CSoC",
						states:
						[
							new CaseState("submitted", "Submitted"),
							new CaseState("approved", "Approved", IsTerminal: true),
						]
					)
				);
			});
		}

		protected override void ConfigureClient(HttpClient client)
		{
			base.ConfigureClient(client);
			client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultHeaderName, TestCaseworkerClaims.ClientId);
			client.DefaultRequestHeaders.Add(ClientIdDefaults.DefaultUserIdHeaderName, TestCaseworkerClaims.UserId);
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
					// Best-effort cleanup; the ephemeral instance dies with the fixture.
				}
			}
			base.Dispose(disposing);
		}
	}
}
