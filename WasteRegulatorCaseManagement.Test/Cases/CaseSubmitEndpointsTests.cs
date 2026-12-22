using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AwesomeAssertions.Execution;
using Microsoft.AspNetCore.Http.HttpResults;
using MongoDB.Bson;
using MongoDB.Driver;
using NSubstitute;
using NUlid;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;
using WasteRegulatorCaseManagement.Utils.Logging;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Tests for <c>POST /cases</c>: creating a case and what it records, against ephemeral MongoDB, through <see cref="CaseEndpointsTestFactory"/>.
/// </summary>
public class CaseSubmitEndpointsTests(MongoIntegrationFixture fixture)
	: CaseEndpointsTestBase(fixture)
{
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
		var cancellationToken = TestContext.Current.CancellationToken;
		await using var factory = NewFactory();
		using var client = factory.CreateClient();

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
}
