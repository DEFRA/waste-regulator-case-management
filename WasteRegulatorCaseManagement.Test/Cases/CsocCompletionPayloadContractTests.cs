using System.Text.Json;
using AwesomeAssertions.Execution;
using MongoDB.Bson;
using WasteRegulatorCaseManagement.Cases;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Mirrors the Waste Obligations API <c>UpdateComplianceDeclarationRequest</c>
/// shape without taking a project reference — ensures rendered CSoC payloads
/// stay compatible with the downstream consumer.
/// </summary>
public sealed class CsocCompletionPayloadContractTests
{
	private static readonly BsonDocument CsOcTemplate = BsonDocument.Parse(
		"""
		{
		  "status": "{{state.callbackStatus}}",
		  "reason": "{{decision.reason}}",
		  "user": {
		    "id": "{{actor.id}}",
		    "email": "{{actor.email}}",
		    "name": "{{actor.name}}"
		  }
		}
		"""
	);

	[Fact]
	public void Accept_rendered_payload_deserializes_to_wo_update_compliance_declaration_shape()
	{
		var rendered = CaseEventPayload.Render(
			CsOcTemplate,
			new Dictionary<string, string?>
			{
				["state.callbackStatus"] = "Accepted",
				["actor.id"] = "ae5cf737-333a-4af0-8d91-18f7768ceb96",
				["actor.email"] = "caseworker@regulator.example",
				["actor.name"] = "Casey Worker",
			}
		);

		var dto = JsonSerializer.Deserialize<UpdateComplianceDeclarationRequest>(
			rendered.ToJson(),
			s_jsonOptions
		);

		dto.Should().BeEquivalentTo(
			new UpdateComplianceDeclarationRequest
			{
				Status = "Accepted",
				Reason = null,
				User = new ComplianceDeclarationUser
				{
					Id = "ae5cf737-333a-4af0-8d91-18f7768ceb96",
					Email = "caseworker@regulator.example",
					Name = "Casey Worker",
				},
			}
		);
	}

	[Fact]
	public void Cancel_rendered_payload_deserializes_to_wo_update_compliance_declaration_shape()
	{
		var rendered = CaseEventPayload.Render(
			CsOcTemplate,
			new Dictionary<string, string?>
			{
				["state.callbackStatus"] = "Cancelled",
				["decision.reason"] = "Submitted against the wrong obligation year.",
				["actor.id"] = "ae5cf737-333a-4af0-8d91-18f7768ceb96",
				["actor.email"] = "caseworker@regulator.example",
				["actor.name"] = "Casey Worker",
			}
		);

		var dto = JsonSerializer.Deserialize<UpdateComplianceDeclarationRequest>(
			rendered.ToJson(),
			s_jsonOptions
		);

		ArgumentNullException.ThrowIfNull(dto);
		dto.Reason.Should().Be("Submitted against the wrong obligation year.");
		dto.Status.Should().Be("Cancelled");
	}

	[Fact]
	public void Cancel_after_reopen_rendered_payload_deserializes_to_wo_update_compliance_declaration_shape()
	{
		// Rendered from the embedded CSoC configuration, so the status comes
		// from its CANCELLED_AFTER_REOPEN state.
		var csoc = CaseModuleConfigLoader.EmbeddedConfigs().Single(config => config.CaseType == "CSoC");
		var caseRecord = new Case
		{
			Id = "01JF0K3M0000000000000000AA",
			CaseType = "CSoC",
			StateId = "REOPENED",
			SourceSystemId = "compliance-declaration-1",
			OrgId = "org-1",
			Nation = "ENGLAND",
			CompletionEvent = new CompletionEventSpec { EventType = "csoc.case.concluded", PayloadTemplate = CsOcTemplate },
		};
		var occurredAt = new DateTime(2026, 12, 21, 9, 41, 5, DateTimeKind.Utc);

		var content = CaseCompletionRenderer.Build(
			caseRecord,
			CaseTemplateSnapshot.Capture(csoc),
			"CANCELLED_AFTER_REOPEN",
			new Dictionary<string, string> { ["reason"] = "Producer's evidence found to be invalid on audit" },
			new CompletionActor("ae5cf737-333a-4af0-8d91-18f7768ceb96", "Casey Worker", "caseworker@regulator.example"),
			occurredAt
		);

		var dto = JsonSerializer.Deserialize<UpdateComplianceDeclarationRequest>(
			content.Payload.ToJson(),
			s_jsonOptions
		);

		using var scope = new AssertionScope();
		content.Should().BeEquivalentTo(new
		{
			CaseId = caseRecord.Id,
			CaseType = "CSoC",
			SourceSystemId = "compliance-declaration-1",
			OrgId = "org-1",
			StateId = "CANCELLED_AFTER_REOPEN",
			OccurredAt = occurredAt,
			EventType = "csoc.case.concluded",
		});
		dto.Should().BeEquivalentTo(
			new UpdateComplianceDeclarationRequest
			{
				Status = "Cancelled",
				Reason = "Producer's evidence found to be invalid on audit",
				User = new ComplianceDeclarationUser
				{
					Id = "ae5cf737-333a-4af0-8d91-18f7768ceb96",
					Email = "caseworker@regulator.example",
					Name = "Casey Worker",
				},
			}
		);
	}

	private static readonly JsonSerializerOptions s_jsonOptions = new()
	{
		PropertyNameCaseInsensitive = true,
	};

	private sealed class UpdateComplianceDeclarationRequest
	{
		public string? Status { get; init; }
		public string? Reason { get; init; }
		public ComplianceDeclarationUser? User { get; init; }
	}

	private sealed class ComplianceDeclarationUser
	{
		public string? Id { get; init; }
		public string? Email { get; init; }
		public string? Name { get; init; }
	}
}
