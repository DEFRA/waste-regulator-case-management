using System.Net;
using System.Net.Http.Json;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>GET /cases/{id}</c> against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseGetByIdEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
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

		var response = await client.GetAsync($"/cases/{id}", cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
	}

	[Fact]
	public async Task Get_by_id_is_forbidden_to_a_caller_without_a_nation()
	{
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

		var response = await client.GetAsync($"/cases/{id}", cancellationToken);

		response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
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
}
