using System.Net;
using System.Net.Http.Json;
using AwesomeAssertions.Execution;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>POST /cases/{id}/notes</c> against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseNoteEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
	[Fact]
	public async Task AddNote_returns_not_found_for_a_case_in_another_nation()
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
				Nation = "SCOTLAND",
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
			new { text = "anything" },
			cancellationToken
		);

		response.StatusCode.Should().Be(HttpStatusCode.NotFound);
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

		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/notes",
			new { text = "Reviewed evidence." },
			cancellationToken
		);

		using var scope = new AssertionScope();
		response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
		(await response.Content.ReadAsStringAsync(cancellationToken)).Should().Contain("the request did not include a 'user:id' claim");
	}

	[Fact]
	public async Task AddNote_without_a_nation_returns_403()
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

		var response = await client.PostAsJsonAsync(
			$"/cases/{id}/notes",
			new { text = "Reviewed evidence." },
			cancellationToken
		);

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
}
