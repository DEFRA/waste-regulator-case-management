using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace WasteRegulatorCaseManagement.Config;

/// <summary>
/// Document transformer that injects concrete request-body examples into the
/// generated OpenAPI document. Runs last in the pipeline (after operation and
/// schema transformers) so examples are present in the final serialised output.
/// See RA-124.
/// </summary>
internal sealed class CaseOpenApiExampleTransformer : IOpenApiDocumentTransformer
{
	/// <summary>
	/// Maps each endpoint's <c>operationId</c> (set via <c>.WithName(...)</c>)
	/// to a ready-to-use example <see cref="JsonNode"/>.
	/// </summary>
	private static readonly IReadOnlyDictionary<string, JsonNode?> s_examples =
		new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase)
		{
			["SubmitCase"] = JsonNode.Parse("""
                {
                    "caseType": "CSoC",
                    "sourceSystemId": "csoc-2024-eng-00123",
                    "completionEvent": {
                        "eventType": "csoc.case.concluded",
                        "payload": {
                            "status": "{{state.callbackStatus}}",
                            "reason": "{{decision.reason}}",
                            "user": {
                                "id": "{{actor.id}}",
                                "email": "{{actor.email}}",
                                "name": "{{actor.name}}"
                            }
                        }
                    },
                    "nation": "ENGLAND",
                    "orgId": "org-00456",
                    "producerType": "DIRECT_PRODUCER",
                    "displayData": {
                        "organisationName": { "value": "Acme Packaging Ltd", "type": "string" },
                        "percentageMet": { "value": "87.3", "type": "number" },
                        "dateSubmitted": { "value": "2024-11-01T10:32:00Z", "type": "date" }
                    }
                }
                """),

			// The CSoC completion event renders the actor's name and email, so
			// the action example must carry both or Try it out fails with 400.
			["ApplyCaseAction"] = JsonNode.Parse("""
                {
                    "decision": { "reason": "Submitted against the wrong obligation year." },
                    "actorName": "Jane Smith",
                    "actorEmail": "jane.smith@example.com"
                }
                """),

			["ApplySourceChange"] = JsonNode.Parse("""
				{
					"caseType": "CSoC",
					"sourceSystemId": "csoc-2024-eng-00123",
					"submissionState": "CANCELLED",
					"reason": "Submitted against the wrong obligation year.",
					"changedById": "caseworker-abc123",
					"changedByName": "Jane Smith",
					"changedAt": "2024-11-05T14:30:00Z"
				}
				"""),

			["ReopenCase"] = JsonNode.Parse(
				"""{ "reason": "CSoC reopened", "actorName": "Jane Smith", "actorEmail": "jane.smith@example.com" }"""),

			["AssignCase"] = JsonNode.Parse(
				"""{ "assigneeId": "caseworker-abc123", "assigneeName": "Jane Smith", "actorName": "Jane Smith" }"""),

			["AssignCases"] = JsonNode.Parse("""
				{
					"caseIds": ["01JDF8Q4R7S2T3V4W5X6Y7Z8A9", "01JDF8Q4R7S2T3V4W5X6Y7Z8B0"],
					"assigneeId": "caseworker-abc123",
					"assigneeName": "Jane Smith",
					"actorName": "Jane Smith",
					"onlyIfUnassigned": true
				}
				"""),

			["UnassignCases"] = JsonNode.Parse("""
				{
					"caseIds": ["01JDF8Q4R7S2T3V4W5X6Y7Z8A9", "01JDF8Q4R7S2T3V4W5X6Y7Z8B0"],
					"actorName": "Jane Smith"
				}
				"""),

			["AddCaseNote"] = JsonNode.Parse(
				"""{ "text": "Organisation details verified against Companies House. All directors confirmed active.", "actorName": "Jane Smith" }"""),
		};

	public Task TransformAsync(
		OpenApiDocument document,
		OpenApiDocumentTransformerContext context,
		CancellationToken cancellationToken)
	{
		foreach (var operation in document.Paths.Values
			.Where(pathItem => pathItem.Operations is not null)
			.SelectMany(pathItem => pathItem.Operations!.Values))
		{
			if (operation.OperationId is null ||
				!s_examples.TryGetValue(operation.OperationId, out var example))
			{
				continue;
			}

			if (operation.RequestBody?.Content?.TryGetValue(
					"application/json", out var mediaType) == true)
			{
				mediaType.Example = example;
			}
		}

		return Task.CompletedTask;
	}
}
