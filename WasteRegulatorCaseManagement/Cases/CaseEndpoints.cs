using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using MongoDB.Bson;
using WasteRegulatorCaseManagement.Auth;
using WasteRegulatorCaseManagement.Utils.Logging;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace WasteRegulatorCaseManagement.Cases;

// Marker type for IStructuredLogger category — CaseEndpoints is a
// static class and therefore cannot itself be used as a type argument.
internal sealed class CaseEndpointsLogger
{
	public CaseEndpointsLogger() { }
}

/// <summary>
/// HTTP endpoints for ingesting, listing and progressing cases of every
/// case type.
/// </summary>
public static class CaseEndpoints
{
	private const string AbsentValue = "(absent)";
	private const string CallerClientIdField = "caller.client_id";
	private const string ErrorMessageField = "error.message";
	private const string InvalidRequestTitle = "Invalid request";
	private const string CaseTypeField = "case.case_type";

	// Request body size caps. The case endpoints all parse
	// their JSON body manually after .DisableValidation(), so without an
	// explicit cap an attacker can POST arbitrarily large payloads and
	// force in-memory JSON / BSON parsing before any size guard fires.
	// The caps are deliberately generous for the legitimate use cases
	// (a real submission payload is well under 1 MB; a note or an action's
	// decision is well under 100 KB; assign and unassign carry only a few
	// short user fields at 10 KB; bulk assign and bulk unassign carry up to
	// 100 case ids plus optional user fields at 25 KB).
	public const long MaxSubmitBodyBytes = 1 * 1024 * 1024; // 1 MB
	public const long MaxNoteBodyBytes = 100 * 1024; // 100 KB
	public const long MaxActionBodyBytes = 100 * 1024; // 100 KB
	public const long MaxAssignBodyBytes = 10 * 1024; // 10 KB
	public const long MaxUnassignBodyBytes = 10 * 1024; // 10 KB
	public const long MaxBulkAssignBodyBytes = 25 * 1024; // 25 KB
	public const long MaxBulkUnassignBodyBytes = 25 * 1024; // 25 KB

	[ExcludeFromCodeCoverage]
	public static IEndpointRouteBuilder MapCaseFrameworkEndpoints(
		this IEndpointRouteBuilder app
	)
	{
		var group = app.MapGroup("/cases").WithTags("Cases");

		group
			.MapPost(string.Empty, Submit)
			.WithName("SubmitCase")
			.WithSummary("Create a case for a submission")
			.WithDescription(
				"Called by the Case Intake Processor only; any other caller gets 403. Creates a case of `caseType` "
					+ "in the case type's initial state and returns it with 201. If a case of `caseType` already "
					+ "exists for `sourceSystemId`, returns that case with 200 and `X-Idempotent-Replay: true`, so a resent "
					+ "submission can be discarded. `initialState`, `createdAt` and the `closed*` fields are for "
					+ "the bulk load of existing submissions."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.DisableValidation()
			.WithMetadata(new RequestSizeLimitAttribute(MaxSubmitBodyBytes))
			.RequireAuthorization(CaseIntakePolicy.Name);

		group
			.MapPost("/source-changes", ApplySourceChange)
			.WithName("ApplySourceChange")
			.WithSummary("Apply a change made to a submission in the source system")
			.WithDescription(
				"Called by the Case Intake Processor only; any other caller gets 403. Moves the case of "
					+ "`sourceSystemId` to the state its case type sets for `submissionState`, such as `ACCEPTED`, whoever it "
					+ "is assigned to, clears its assignee and writes one `state-changed` timeline entry. No completion "
					+ "event is sent. A removed submission's case is hidden from caseworkers afterwards. If the case's "
					+ "state has no move for `submissionState`, such as for a repeated or late change, the case is "
					+ "returned unchanged with `X-Idempotent-Replay: true`. A submission without a case "
					+ "returns 404, and a concurrent change 409."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound)
			.ProducesProblem(StatusCodes.Status409Conflict)
			.DisableValidation()
			.WithMetadata(new RequestSizeLimitAttribute(MaxActionBodyBytes))
			.RequireAuthorization(CaseIntakePolicy.Name);

		group
			.MapGet("/search", Search)
			.WithName("SearchCases")
			.WithSummary("Search the cases in the caller's nation")
			.WithDescription(
				"Returns a page of the caller's nation whose organisation name or organisation ID contains "
					+ "`search`, ignoring case. `search` is required. Filters combine: a case is returned only if it "
					+ "matches every filter supplied. `relevantYear` keeps cases for that obligation year. "
					+ "Results are ordered by when they were submitted (`sort=date`), newest first unless `dir=asc`."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.RequireAuthorization();

		group
			.MapGet("/{id}", GetById)
			.WithName("GetCaseById")
			.WithSummary("Get a case")
			.WithDescription(
				"Returns the case with its timeline, newest entry first, and the actions its current state "
					+ "allows. A case in another nation, or one removed in the source system, returns 404, as if it "
					+ "did not exist."
			)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound)
			.RequireAuthorization();

		group
			.MapGet(string.Empty, GetAll)
			.WithName("ListCases")
			.WithSummary("List the cases in the caller's nation")
			.WithDescription(
				"Returns a page of the cases in the caller's nation, without their timelines, newest "
					+ "submission first unless `sort` is given. Filters combine: a case is listed only if it "
					+ "matches every filter supplied. `assignedTo=self` and `assignedTo=others` are relative to "
					+ "the caller's user id, and return 400 without one."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.RequireAuthorization();

		group
			.MapPost("/{id}/actions/{actionId}", ApplyAction)
			.WithName("ApplyCaseAction")
			.WithSummary("Apply an action to a case")
			.WithDescription(
				"Moves the case along the transition named `actionId`, such as `accept` or `cancel`, when its "
					+ "current state allows it. A transition that requires decision fields, such as CSoC "
					+ "`cancel` and its `reason`, needs them in `decision`. When the new state concludes the case, "
					+ "the case moves to its new state immediately and a completion event is written to the outbox for "
					+ "async delivery to the source system, unless the state does not publish one, such as CSoC "
					+ "`CLOSED_NO_CHANGE`. If the action is invalid, the case keeps its state and the response "
					+ "is 502. A concluded case returns 409. Only the caseworker the case is assigned to can apply "
					+ "an action: anyone else gets 409 with the title `Not assigned to caller`."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound)
			.ProducesProblem(StatusCodes.Status409Conflict)
			.ProducesProblem(StatusCodes.Status502BadGateway)
			.WithMetadata(new RequestSizeLimitAttribute(MaxActionBodyBytes))
			.RequireAuthorization();

		group
			.MapPost("/{id}/reopen", Reopen)
			.WithName("ReopenCase")
			.WithSummary("Reopen a closed case")
			.WithDescription(
				"Reopens a closed case through its case type's reopen workflow, such as an accepted CSoC case. "
					+ "The case moves to the workflow's reopened state, such as `REOPENED`, and is assigned to the "
					+ "caller. Who closed it, when, and its decision are cleared; they stay on the timeline. A "
					+ "`reopened` timeline entry records the caller, the previous state and `reason`, and no "
					+ "completion event is sent. Any caseworker in the case's nation can reopen it. An open case or a "
					+ "case type without a reopen workflow returns 400, as does a missing `reason`. A case closed in a "
					+ "state the workflow does not reopen from, such as `CANCELLED`, returns 409, as does a concurrent "
					+ "change."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound)
			.ProducesProblem(StatusCodes.Status409Conflict)
			.WithMetadata(new RequestSizeLimitAttribute(MaxActionBodyBytes))
			.RequireAuthorization();

		group
			.MapPost("/assign", AssignMany)
			.WithName("AssignCases")
			.WithSummary("Assign multiple cases to a caseworker")
			.WithDescription(
				"Assigns up to 100 cases in one request, applying each case in its own transaction. "
					+ "When `onlyIfUnassigned` is true, cases that already have an assignee are left unchanged "
					+ "and reported in `failed` with reason `already_assigned`. Missing, cross-nation or removed cases are "
					+ "reported as `not_found`, concluded cases as `terminal_state`, and concurrent update races "
					+ "as `concurrency_conflict`."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.DisableValidation()
			.WithMetadata(new RequestSizeLimitAttribute(MaxBulkAssignBodyBytes))
			.RequireAuthorization();

		group
			.MapPost("/{id}/assign", Assign)
			.WithName("AssignCase")
			.WithSummary("Assign a case to a caseworker")
			.WithDescription(
				"Assigns or reassigns the case. Assigning it to its current assignee changes nothing and "
					+ "returns `X-Idempotent-Replay: true`. A concluded case cannot be assigned and returns 409."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound)
			.ProducesProblem(StatusCodes.Status409Conflict)
			.DisableValidation()
			.WithMetadata(new RequestSizeLimitAttribute(MaxAssignBodyBytes))
			.RequireAuthorization();

		group
			.MapPost("/unassign", UnassignMany)
			.WithName("UnassignCases")
			.WithSummary("Unassign multiple cases")
			.WithDescription(
				"Unassigns up to 100 cases in one request, applying each case in its own transaction. "
					+ "Cases that are already unassigned are left unchanged and returned in `unassigned` "
					+ "without writing a timeline entry. Missing, cross-nation or removed cases are reported in "
					+ "`failed` as `not_found`, concluded cases as `terminal_state`, and concurrent update "
					+ "races as `concurrency_conflict`."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.DisableValidation()
			.WithMetadata(new RequestSizeLimitAttribute(MaxBulkUnassignBodyBytes))
			.RequireAuthorization();

		group
			.MapPost("/{id}/unassign", Unassign)
			.WithName("UnassignCase")
			.WithSummary("Unassign a case")
			.WithDescription(
				"Removes the case's assignee. Unassigning a case with no assignee changes nothing and returns "
					+ "`X-Idempotent-Replay: true`. A concluded case cannot be unassigned and returns 409."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound)
			.ProducesProblem(StatusCodes.Status409Conflict)
			.WithMetadata(new RequestSizeLimitAttribute(MaxUnassignBodyBytes))
			.RequireAuthorization();

		group
			.MapPost("/{id}/notes", AddNote)
			.WithName("AddCaseNote")
			.WithSummary("Add a note to a case")
			.WithDescription(
				"Adds the note to the case's timeline as a `note-added` entry. Notes cannot be edited or "
					+ "deleted."
			)
			.ProducesProblem(StatusCodes.Status400BadRequest)
			.ProducesProblem(StatusCodes.Status401Unauthorized)
			.ProducesProblem(StatusCodes.Status403Forbidden)
			.ProducesProblem(StatusCodes.Status404NotFound)
			.ProducesProblem(StatusCodes.Status409Conflict)
			.DisableValidation()
			.WithMetadata(new RequestSizeLimitAttribute(MaxNoteBodyBytes))
			.RequireAuthorization();

		return app;
	}

	internal static async Task<Results<CreatedAtRoute<CaseResponse>, Ok<CaseResponse>, ProblemHttpResult>> Submit(
		CaseIntakeRequest body,
		HttpContext httpContext,
		[FromServices] CaseRegistry registry,
		[FromServices] ICaseService engine,
		[FromServices] IStructuredLogger<CaseEndpointsLogger> log,
		CancellationToken cancellationToken
	)
	{
		var req = httpContext.Request;
		log.Log(
			LogLevel.Information,
			"Case submission received",
			new Dictionary<string, object?>
			{
				["http.request.method"] = req.Method,
				["url.path"] = req.Path.Value,
				[CallerClientIdField] = req.Headers.TryGetValue(
					"x-cdp-client-id",
					out var cid
				)
					? cid.ToString()
					: AbsentValue,
				["caller.user_id"] = req.Headers.TryGetValue("x-cdp-user-id", out var uid)
					? uid.ToString()
					: AbsentValue,
				["http.request.mime_type"] = req.ContentType ?? AbsentValue,
				["http.request.body.bytes"] = req.ContentLength?.ToString() ?? AbsentValue,
			}
		);

		if (string.IsNullOrWhiteSpace(body.CaseType))
		{
			log.Log(
				LogLevel.Warning,
				"Case submission rejected: missing or empty caseType",
				new Dictionary<string, object?>()
			);
			return BadRequest(
				InvalidRequestTitle,
				"'caseType' is required and must be a non-empty string."
			);
		}

		var caseType = body.CaseType;
		var type = registry.Find(caseType);
		if (type is null)
		{
			log.Log(
				LogLevel.Warning,
				"Case submission rejected: unknown caseType",
				new Dictionary<string, object?> { [CaseTypeField] = caseType }
			);
			return BadRequest(
				"Unknown case type",
				$"No case type is registered with id '{caseType}'."
			);
		}

		if (CaseIntakeBinding.TryRead(body, out var intakeOrNull) is { } intakeError)
		{
			log.Log(
				LogLevel.Warning,
				"Case submission rejected: invalid intake fields",
				new Dictionary<string, object?>
				{
					[CaseTypeField] = caseType,
					[ErrorMessageField] = intakeError,
				}
			);
			return BadRequest(InvalidRequestTitle, intakeError);
		}

		var intake = intakeOrNull
			?? throw new InvalidOperationException("Intake was validated but not assigned.");
		if (IntakeStateError(intake, type, caseType) is { } stateError)
		{
			return BadRequest(InvalidRequestTitle, stateError);
		}

		var submittedBy =
			httpContext.User.FindFirstValue("client_id")
			?? httpContext.User.FindFirstValue(ClaimTypes.NameIdentifier);

		// RA-126: optional caller-supplied audit context.
		var submissionMetadata = body.Source is null
			? null
			: new Dictionary<string, string?>(StringComparer.Ordinal) { ["source"] = body.Source };

		// Routed through the engine so the framework owns audit-log
		// composition for the birth event in the same place it owns every
		// other state-changing entry. The engine writes the document and
		// its first 'case-created' audit entry in a single
		// CreateAsync call.
		CaseActionResult result;
		try
		{
			result = await engine.SubmitAsync(
				type,
				intake,
				submittedBy,
				httpContext.User,
				submissionMetadata,
				cancellationToken
			);
		}
		catch (Exception ex)
		{
			log.Log(
				LogLevel.Error,
				"Case submission threw an unhandled exception",
				new Dictionary<string, object?>
				{
					[CaseTypeField] = caseType,
					[CallerClientIdField] = submittedBy ?? "(unknown)",
					["error.type"] = ex.GetType().FullName,
					[ErrorMessageField] = ex.Message,
				},
				ex
			);
			throw;
		}

		if (!result.IsSuccess)
		{
			log.Log(
				LogLevel.Warning,
				"Case submission failed",
				new Dictionary<string, object?>
				{
					[CaseTypeField] = caseType,
					[CallerClientIdField] = submittedBy ?? "(unknown)",
					["error.code"] = result.FailureCode.ToString(),
					[ErrorMessageField] = result.Message,
				}
			);
			return result.FailureCode switch
			{
				CaseActionFailureCode.MissingActorIdentity => TypedResults.Problem(
					title: "Authentication required",
					detail: result.Message,
					statusCode: StatusCodes.Status401Unauthorized
				),
				_ => TypedResults.Problem(
					title: InvalidRequestTitle,
					detail: result.Message,
					statusCode: StatusCodes.Status400BadRequest
				),
			};
		}

		var caseRecord = result.Case;
		log.Log(
			LogLevel.Information,
			result.IsIdempotentReplay
				? "Case submission matched an existing case"
				: "Case submission succeeded",
			new Dictionary<string, object?>
			{
				["case.id"] = caseRecord.Id,
				[CaseTypeField] = caseType,
				[CallerClientIdField] = submittedBy ?? "(unknown)",
			}
		);
		var response = CaseWireProjection.ToDetailResponse(engine.Project(caseRecord));
		// A resent submission gets the case it already created, flagged with
		// the same header the other idempotent mutations use, so the Case
		// Intake Processor can discard the event.
		if (result.IsIdempotentReplay)
		{
			httpContext.Response.Headers[IdempotentReplayHeader] = "true";
			return TypedResults.Ok(response);
		}
		return TypedResults.CreatedAtRoute(response, "GetCaseById", new { id = caseRecord.Id });
	}

	// The bulk-load fields that depend on the case type: the starting state must
	// be one of its states, main or reopen, and closure details need a terminal
	// starting state.
	private static string? IntakeStateError(CaseIntake intake, CaseModuleConfig type, string caseType)
	{
		var startState = intake.InitialStateId is { } initialStateId
			? type.AllStates().FirstOrDefault(s => string.Equals(s.Id, initialStateId, StringComparison.Ordinal))
			: type.InitialState;
		if (startState is null)
		{
			return $"'initialState' must be a state of case type '{caseType}'.";
		}
		var hasClosure = intake.ClosedById is not null || intake.ClosedByName is not null || intake.ClosedAt is not null;
		return hasClosure && !startState.IsTerminal
			? "'closedById', 'closedByName' and 'closedAt' are only accepted for a case that starts in a terminal state."
			: null;
	}

	internal static async Task<Results<Ok<CaseResponse>, NotFound, ProblemHttpResult>> ApplySourceChange(
		CaseSourceChangeRequest body,
		HttpContext httpContext,
		[FromServices] CaseRegistry registry,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		if (!CaseSourceChangeBinding.TryRead(body, registry, out var type, out var change, out var error))
		{
			return BadRequest(InvalidRequestTitle, error);
		}

		var result = await engine.ApplySourceChangeAsync(type, change, httpContext.User, cancellationToken);
		if (result.IsIdempotentReplay)
		{
			httpContext.Response.Headers[IdempotentReplayHeader] = "true";
		}
		return ToHttpResult(result, engine);
	}

	private static ProblemHttpResult NationRequired() =>
		TypedResults.Problem(
			title: "Not authorised",
			detail: "Reading cases requires a 'user:nation' claim scoping the caller to a nation.",
			statusCode: StatusCodes.Status403Forbidden
		);

	private static ProblemHttpResult BadRequest(string title, string detail) =>
		TypedResults.Problem(
			title: title,
			detail: detail,
			statusCode: StatusCodes.Status400BadRequest
		);

	internal static async Task<Results<Ok<CaseResponse>, NotFound, ProblemHttpResult>> GetById(
		[FromRoute, Description("Case id.")] string id,
		HttpContext httpContext,
		[FromServices] ICasePersistence persistence,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		if (CaseNationScope.CallerNation(httpContext.User) is null)
		{
			return NationRequired();
		}

		var caseRecord = await persistence.GetByIdAsync(id, cancellationToken);
		// A case in another nation is reported exactly like one that does
		// not exist, so its existence is not disclosed.
		if (caseRecord is null || !CaseNationScope.Includes(httpContext.User, caseRecord))
		{
			return TypedResults.NotFound();
		}
		return TypedResults.Ok(CaseWireProjection.ToDetailResponse(engine.Project(caseRecord)));
	}

	internal static async Task<Results<Ok<CaseListResponse>, ProblemHttpResult>> GetAll(
		[AsParameters] CaseListRequest request,
		HttpContext httpContext,
		[FromServices] ICasePersistence persistence,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		if (CaseNationScope.CallerNation(httpContext.User) is not { } nation)
		{
			return NationRequired();
		}

		if (CaseQueryBinding.SortError(request) is { } sortError)
		{
			return TypedResults.Problem(
				title: "Invalid sort",
				detail: sortError,
				statusCode: StatusCodes.Status400BadRequest
			);
		}

		var callerUserId = httpContext.User.FindFirstValue("user:id");
		var query = CaseQueryBinding.FromRequest(request) with
		{
			Nation = nation,
			CallerUserId = string.IsNullOrWhiteSpace(callerUserId) ? null : callerUserId,
		};

		if (query.CallerUserId is null
			&& query.AssignedTo is { } assignedTo
			&& (assignedTo.Contains(CaseAssignedTo.Self) || assignedTo.Contains(CaseAssignedTo.Others)))
		{
			return BadRequest(
				InvalidRequestTitle,
				"'assignedTo=self' and 'assignedTo=others' require a 'user:id' claim identifying the caller."
			);
		}

		if (query.ExceedsPageCap)
		{
			return TypedResults.Problem(
				title: "Page out of range",
				detail: $"'page' must be <= {CaseQuery.MaxPage}.",
				statusCode: StatusCodes.Status400BadRequest
			);
		}

		return await ListPage(query, persistence, engine, cancellationToken);
	}

	internal static async Task<Results<Ok<CaseListResponse>, ProblemHttpResult>> Search(
		[AsParameters] CaseSearchRequest request,
		HttpContext httpContext,
		[FromServices] ICasePersistence persistence,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		if (CaseNationScope.CallerNation(httpContext.User) is not { } nation)
		{
			return NationRequired();
		}

		if (string.IsNullOrWhiteSpace(request.Search))
		{
			return BadRequest(InvalidRequestTitle, "'search' is required and must be a non-empty string.");
		}

		var query = CaseQueryBinding.FromSearchRequest(request) with { Nation = nation };

		if (query.ExceedsPageCap)
		{
			return TypedResults.Problem(
				title: "Page out of range",
				detail: $"'page' must be <= {CaseQuery.MaxPage}.",
				statusCode: StatusCodes.Status400BadRequest
			);
		}

		return await ListPage(query, persistence, engine, cancellationToken);
	}

	private static async Task<Ok<CaseListResponse>> ListPage(
		CaseQuery query,
		ICasePersistence persistence,
		ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		var casePage = await persistence.QueryAsync(query, cancellationToken);

		var items = casePage
			.Items.Select(w => CaseWireProjection.ToListItemResponse(engine.Project(w)))
			.ToList();

		return TypedResults.Ok(
			new CaseListResponse(items, casePage.TotalCount, casePage.Page, casePage.PageSize)
		);
	}

	/// <summary>
	/// Header name set on a response whose operation was a no-op because the
	/// case was already in the requested condition. Lets clients
	/// distinguish "first hit" from "replay" without needing to introspect the
	/// timeline.
	/// </summary>
	public const string IdempotentReplayHeader = "X-Idempotent-Replay";

	internal static async Task<
		Results<Ok<CaseResponse>, NotFound, ProblemHttpResult>
	> ApplyAction(
		[FromRoute, Description("Case id.")] string id,
		[FromRoute, Description("The action to apply, one of the case's `availableActions`, such as `accept`. Only the case's assignee can apply it.")] string actionId,
		CaseActionRequest? body,
		HttpContext httpContext,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		var decision = body?.Decision is { } fields
			? new Dictionary<string, string>(fields, StringComparer.Ordinal)
			: null;

		var result = await engine.ApplyActionAsync(
			id,
			actionId,
			decision,
			actorName: body?.ActorName,
			actorEmail: body?.ActorEmail,
			httpContext.User,
			cancellationToken
		);
		return ToHttpResult(result, engine);
	}

	internal static async Task<Results<Ok<CaseResponse>, NotFound, ProblemHttpResult>> Reopen(
		[FromRoute, Description("Case id.")] string id,
		ReopenCaseRequest? body,
		HttpContext httpContext,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		var result = await engine.ReopenAsync(
			id,
			body?.Reason,
			actorName: body?.ActorName,
			actorEmail: body?.ActorEmail,
			httpContext.User,
			cancellationToken
		);
		return ToHttpResult(result, engine);
	}

	internal static async Task<Results<Ok<CaseResponse>, NotFound, ProblemHttpResult>> Assign(
		[FromRoute, Description("Case id.")] string id,
		AssignCaseRequest body,
		HttpContext httpContext,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		var result = await engine.AssignAsync(
			id,
			body.AssigneeId,
			body.AssigneeName,
			body.ActorName,
			httpContext.User,
			cancellationToken
		);
		if (result.IsIdempotentReplay)
		{
			httpContext.Response.Headers[IdempotentReplayHeader] = "true";
		}
		return ToHttpResult(result, engine);
	}

	internal static async Task<Results<Ok<BulkAssignCasesResponse>, ProblemHttpResult>> AssignMany(
		BulkAssignCasesRequest body,
		HttpContext httpContext,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		var command = new BulkAssignCommand(
			body.CaseIds,
			body.AssigneeId,
			body.AssigneeName,
			body.ActorName,
			body.OnlyIfUnassigned
		);

		var result = await engine.AssignManyAsync(command, httpContext.User, cancellationToken);
		if (!result.IsSuccess)
		{
			return FailureProblem(result.FailureCode, result.Message);
		}

		var assigned = result
			.Assigned.Select(c => CaseWireProjection.ToListItemResponse(engine.Project(c)))
			.ToList();
		var failed = result
			.Failed.Select(f => new BulkAssignCaseFailureResponse(f.CaseId, f.Reason, f.Message))
			.ToList();

		return TypedResults.Ok(new BulkAssignCasesResponse(assigned, failed));
	}

	internal static async Task<Results<Ok<BulkUnassignCasesResponse>, ProblemHttpResult>> UnassignMany(
		BulkUnassignCasesRequest body,
		HttpContext httpContext,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		var command = new BulkUnassignCommand(body.CaseIds, body.ActorName);

		var result = await engine.UnassignManyAsync(command, httpContext.User, cancellationToken);
		if (!result.IsSuccess)
		{
			return FailureProblem(result.FailureCode, result.Message);
		}

		var unassigned = result
			.Unassigned.Select(c => CaseWireProjection.ToListItemResponse(engine.Project(c)))
			.ToList();
		var failed = result
			.Failed.Select(f => new BulkUnassignCaseFailureResponse(f.CaseId, f.Reason, f.Message))
			.ToList();

		return TypedResults.Ok(new BulkUnassignCasesResponse(unassigned, failed));
	}

	internal static async Task<Results<Ok<CaseResponse>, NotFound, ProblemHttpResult>> Unassign(
		[FromRoute, Description("Case id.")] string id,
		UnassignCaseRequest? body,
		HttpContext httpContext,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		var result = await engine.UnassignAsync(
			id,
			actorName: body?.ActorName,
			httpContext.User,
			cancellationToken
		);
		if (result.IsIdempotentReplay)
		{
			httpContext.Response.Headers[IdempotentReplayHeader] = "true";
		}
		return ToHttpResult(result, engine);
	}

	internal static async Task<Results<Ok<CaseResponse>, NotFound, ProblemHttpResult>> AddNote(
		[FromRoute, Description("Case id.")] string id,
		AddCaseNoteRequest body,
		HttpContext httpContext,
		[FromServices] ICaseService engine,
		CancellationToken cancellationToken
	)
	{
		if (string.IsNullOrWhiteSpace(body.Text))
		{
			return BadRequest(
				InvalidRequestTitle,
				"'text' is required and must be a non-empty string."
			);
		}

		var result = await engine.AddNoteAsync(
			id,
			body.Text,
			body.ActorName,
			httpContext.User,
			cancellationToken
		);
		return ToHttpResult(result, engine);
	}

	private static Results<Ok<CaseResponse>, NotFound, ProblemHttpResult> ToHttpResult(
		CaseActionResult result,
		ICaseService engine
	)
	{
		if (result.IsSuccess)
		{
			return TypedResults.Ok(CaseWireProjection.ToDetailResponse(engine.Project(result.Case)));
		}

		return result.FailureCode switch
		{
			CaseActionFailureCode.CaseNotFound => TypedResults.NotFound(),
			_ => FailureProblem(result.FailureCode, result.Message),
		};
	}

	private static ProblemHttpResult FailureProblem(
		CaseActionFailureCode? failureCode,
		string? message
	) =>
		failureCode switch
		{
			CaseActionFailureCode.UnknownAction
			or CaseActionFailureCode.InvalidTransition
			or CaseActionFailureCode.InvalidAssignment
			or CaseActionFailureCode.InvalidNote
			or CaseActionFailureCode.InvalidActor
			or CaseActionFailureCode.MissingDecisionField
			or CaseActionFailureCode.InvalidCompletionEvent => TypedResults.Problem(
				title: "Invalid action",
				detail: message,
				statusCode: StatusCodes.Status400BadRequest
			),
			CaseActionFailureCode.NotAuthorized => TypedResults.Problem(
				title: "Not authorised",
				detail: message,
				statusCode: StatusCodes.Status403Forbidden
			),
			CaseActionFailureCode.MissingActorIdentity => TypedResults.Problem(
				title: "Authentication required",
				detail: message,
				statusCode: StatusCodes.Status401Unauthorized
			),
			CaseActionFailureCode.TerminalState
			or CaseActionFailureCode.ConcurrencyConflict => TypedResults.Problem(
				title: "Action not allowed",
				detail: message,
				statusCode: StatusCodes.Status409Conflict
			),
			CaseActionFailureCode.NotAssignedToCaller => TypedResults.Problem(
				title: "Not assigned to caller",
				detail: message,
				statusCode: StatusCodes.Status409Conflict
			),
			_ => TypedResults.Problem(
				detail: message,
				statusCode: StatusCodes.Status400BadRequest
			),
		};

}
