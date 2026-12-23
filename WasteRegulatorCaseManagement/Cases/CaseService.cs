using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using MongoDB.Driver;
using WasteRegulatorCaseManagement.AuditEvents;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Framework service object that drives state transitions for every work
/// item type. Lives in core because the rules ("you cannot act on a closed
/// case", "you cannot invoke an action
/// that does not apply to the current state", etc.) are universal across
/// case types.
/// </summary>
public interface ICaseService
{
	/// <summary>
	/// Create a brand-new case of <paramref name="type"/> and persist
	/// it. Captures a frozen template snapshot, stamps a server-side
	/// submission timestamp from the injected <see cref="TimeProvider"/>,
	/// and appends a single <c>case-created</c> entry to the new
	/// case's timeline so the timeline starts at the
	/// document's birth event rather than the first state change. The
	/// audit entry and the document body are written in the same
	/// <see cref="ICasePersistence.CreateAsync"/> call, attributed to the
	/// calling service as <c>service:&lt;client id&gt;</c>. A <see cref="CaseIntake.SourceSystemId"/> that
	/// already has a case of the same type returns that case as an idempotent replay rather
	/// than creating a second one, so a source system can safely resend.
	/// </summary>
	Task<CaseActionResult> SubmitAsync(
		CaseModuleConfig type,
		CaseIntake intake,
		string? submittedBy,
		ClaimsPrincipal user,
		IReadOnlyDictionary<string, string?>? submissionMetadata = null,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Apply the action <paramref name="actionId"/> to a case.
	/// <paramref name="actorName"/> is recorded on the timeline, and with
	/// <paramref name="actorEmail"/> fills the <c>actor.*</c> placeholders
	/// of a completion event.
	/// </summary>
	Task<CaseActionResult> ApplyActionAsync(
		string caseId,
		string actionId,
		IReadOnlyDictionary<string, string>? decision,
		string? actorName,
		string? actorEmail,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Reopen a closed case through its case type's reopen workflow: move it
	/// to the reopened state, clear who closed it and its decision, and
	/// assign it to the caller. Writes one <c>reopened</c> timeline entry
	/// with <paramref name="reason"/> and no completion event.
	/// <paramref name="actorEmail"/> is checked but not stored.
	/// </summary>
	Task<CaseActionResult> ReopenAsync(
		string caseId,
		string? reason,
		string? actorName,
		string? actorEmail,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Move the case of a submission that changed in the source system, as
	/// the live <paramref name="type"/>'s source system workflow says. The
	/// case need not be assigned and no completion event is written, because
	/// the source system already knows. A change the workflow has no move for
	/// from the case's state, such as a repeated or late one, returns the case
	/// unchanged as an idempotent replay.
	/// </summary>
	Task<CaseActionResult> ApplySourceChangeAsync(
		CaseModuleConfig type,
		CaseSourceChange change,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Assign (or re-assign) a case to <paramref name="assigneeId"/>,
	/// snapshotting <paramref name="assigneeName"/> alongside the id so list
	/// views do not need a separate user lookup. RA-323: every caseworker
	/// may assign to anyone, including re-assigning an already-assigned
	/// item — there is no separate permission tier.
	/// </summary>
	Task<CaseActionResult> AssignAsync(
		string caseId,
		string? assigneeId,
		string? assigneeName,
		string? actorName,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Assign up to <see cref="CaseService.MaxBulkAssignCount"/> cases to one
	/// caseworker. Validates the request up front, then processes each
	/// deduplicated case in its own transaction so eligible cases succeed
	/// even when others fail.
	/// </summary>
	Task<BulkAssignResult> AssignManyAsync(
		BulkAssignCommand command,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Clear the current assignment. Any authenticated caseworker may
	/// unassign (RA-323).
	/// </summary>
	Task<CaseActionResult> UnassignAsync(
		string caseId,
		string? actorName,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Unassign up to <see cref="CaseService.MaxBulkUnassignCount"/> cases.
	/// Validates the request up front, then processes each deduplicated case
	/// in its own transaction so eligible cases succeed even when others fail.
	/// Already-unassigned cases are idempotent no-ops included in
	/// <see cref="BulkUnassignResult.Unassigned"/>.
	/// </summary>
	Task<BulkUnassignResult> UnassignManyAsync(
		BulkUnassignCommand command,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	);

	/// <summary>
	/// Append a free-text case-level note (RA-96). The author's id and
	/// <paramref name="actorName"/> are snapshotted at the time of the call
	/// so the audit narrative survives later directory changes. Notes are append-only; this is the only mutation the
	/// framework offers for them. Audited as <c>note-added</c>.
	/// </summary>
	Task<CaseActionResult> AddNoteAsync(
		string caseId,
		string text,
		string? actorName,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	);

	/// <summary>Project an already-loaded case. Pure; safe to call without I/O.</summary>
	CaseEngineProjection Project(Case caseRecord);
}

/// <summary>Snapshot of a case alongside its engine-derived view.</summary>
public sealed record CaseEngineProjection(
	Case Case,
	string TemplateVersion,
	IReadOnlyCollection<CaseTransition> AvailableActions
);

public sealed class CaseService : ICaseService
{
	private const string SourceKey = "source";
	private const string PreviousAssigneeIdKey = "previousAssigneeId";
	private const string PreviousAssigneeNameKey = "previousAssigneeName";
	private const string ActorNameLabel = "Actor name";
	private readonly CaseRegistry _registry;
	private readonly ICasePersistence _persistence;
	private readonly ILogger<CaseService> _logger;
	private readonly TimeProvider _timeProvider;

	public CaseService(
		CaseRegistry registry,
		ICasePersistence persistence,
		ILogger<CaseService> logger,
		TimeProvider? timeProvider = null
	)
	{
		this._registry = registry;
		this._persistence = persistence;
		this._logger = logger;
		_timeProvider = timeProvider ?? TimeProvider.System;
	}

	public async Task<CaseActionResult> SubmitAsync(
		CaseModuleConfig type,
		CaseIntake intake,
		string? submittedBy,
		ClaimsPrincipal user,
		IReadOnlyDictionary<string, string?>? submissionMetadata = null,
		CancellationToken cancellationToken = default
	)
	{
		ArgumentNullException.ThrowIfNull(type);
		ArgumentNullException.ThrowIfNull(intake);

		var existing = await _persistence.FindBySourceSystemIdAsync(
			type.CaseType,
			intake.SourceSystemId,
			cancellationToken
		);
		if (existing is not null)
		{
			return CaseActionResult.IdempotentReplay(existing);
		}

		var now = _timeProvider.GetUtcNow().UtcDateTime;

		var snapshot = CaseTemplateSnapshot.Capture(type);
		var initialState = intake.InitialStateId is { } initialStateId
			? type.AllStates().Single(state => state.Id == initialStateId)
			: type.InitialState;

		var caseRecord = new Case
		{
			CaseType = type.CaseType,
			StateId = initialState.Id,
			IsTerminal = initialState.IsTerminal,
			SubmittedAt = intake.CreatedAt ?? now,
			LastModifiedAt = now,
			SubmittedBy = submittedBy,
			TemplateSnapshot = snapshot,
			TemplateVersion = snapshot.TemplateVersion,
			SourceSystemId = intake.SourceSystemId,
			CompletionEvent = intake.CompletionEvent,
			Nation = intake.Nation,
			OrgId = intake.OrgId,
			ProducerType = intake.ProducerType,
			DisplayData = new Dictionary<string, CaseDisplayField>(intake.DisplayData),
			ClosedById = intake.ClosedById,
			ClosedByName = intake.ClosedByName,
			ClosedAt = intake.ClosedAt,
		};

		// Birth event: the timeline must start at submission rather
		// than the first state change. Appended to the in-memory list
		// before the single CreateAsync call so the document and its first
		// audit entry land in storage together.
		//
		// RA-126: enrich the birth entry with the originating BFF /
		// application context so audit consumers can reconstruct who
		// submitted from where without joining back to request logs.
		// 'source' is caller-supplied (the BFF forwards it);
		// 'clientId' is the caller-asserted, API-key-verified client id
		// (see ClientIdAuthenticationHandler).
		AppendTimelineEntry(
			caseRecord,
			"case-created",
			"Case submitted",
			ServiceActor(user),
			now,
			new()
			{
				["caseType"] = type.CaseType,
				["stateId"] = caseRecord.StateId,
				["templateVersion"] = snapshot.TemplateVersion,
				[SourceKey] =
					submissionMetadata is not null
					&& submissionMetadata.TryGetValue(SourceKey, out var src)
						? src
						: null,
				["clientId"] = user.FindFirstValue("client_id"),
			}
		);

		try
		{
			await _persistence.CreateAsync(caseRecord, cancellationToken);
		}
		// A concurrent submit of the same case type and source system id won the insert
		// between the lookup above and this write: hand back its case.
		catch (MongoWriteException ex)
			when (ex.WriteError?.Category == ServerErrorCategory.DuplicateKey)
		{
			var winner =
				await _persistence.FindBySourceSystemIdAsync(
					type.CaseType,
					intake.SourceSystemId,
					cancellationToken
				) ?? throw new InvalidOperationException(
					$"Duplicate key creating case {caseRecord.Id}, but no {type.CaseType} case has source system id '{intake.SourceSystemId}'.",
					ex
				);
			_logger.LogInformation(
				ex,
				"Case of type {CaseType} for source system id {SourceSystemId} was created concurrently; returning {CaseId}",
				type.CaseType,
				intake.SourceSystemId,
				winner.Id
			);
			return CaseActionResult.IdempotentReplay(winner);
		}
		catch (Exception ex)
		{
			_logger.LogError(
				ex,
				"MongoDB write failed for case {CaseId} caseType={CaseType} submittedBy={SubmittedBy}: {ExceptionType}",
				caseRecord.Id,
				type.CaseType,
				submittedBy,
				ex.GetType().Name
			);
			throw new InvalidOperationException(
				$"Failed to persist case {caseRecord.Id} for source system id '{intake.SourceSystemId}'.",
				ex
			);
		}

		_logger.LogInformation(
			"Case {CaseId} ({CaseType}) submitted in state {StateId} by {User}",
			caseRecord.Id,
			caseRecord.CaseType,
			caseRecord.StateId,
			DescribeUser(user)
		);

		return CaseActionResult.Success(caseRecord);
	}

	public async Task<CaseActionResult> ApplyActionAsync(
		string caseId,
		string actionId,
		IReadOnlyDictionary<string, string>? decision,
		string? actorName,
		string? actorEmail,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	)
	{
		var actorFailure = RequireActorIdentity(user)
			?? RequireCallerNation(user)
			?? NormaliseActorField(ref actorName, ActorNameLabel, MaxActorNameLength)
			?? NormaliseActorField(ref actorEmail, "Actor email", MaxActorEmailLength);
		if (actorFailure is not null)
		{
			return actorFailure;
		}

		var (caseRecord, template, failure) = await LoadAsync(caseId, cancellationToken);
		if (caseRecord is not null && !CaseNationScope.Includes(user, caseRecord))
		{
			return CaseActionResult.Failure(
				CaseActionFailureCode.CaseNotFound,
				$"No case exists with id '{caseId}'."
			);
		}
		if (failure is not null)
		{
			return failure;
		}

		ArgumentNullException.ThrowIfNull(caseRecord);
		ArgumentNullException.ThrowIfNull(template);

		if (!TryResolveTransition(caseId, caseRecord, template, actionId, decision, out var transition, out var transitionFailure))
		{
			return transitionFailure;
		}

		// Only the assignee can decide; checked after the action is validated.
		if (!string.Equals(caseRecord.AssignedToId, ResolveActorUserId(user), StringComparison.Ordinal))
		{
			return CaseActionResult.Failure(
				CaseActionFailureCode.NotAssignedToCaller,
				$"Case {caseId} is not assigned to the caller; only its assignee can apply actions."
			);
		}

		var previousState = caseRecord.StateId;
		var now = _timeProvider.GetUtcNow().UtcDateTime;
		ApplyTransition(caseRecord, template, transition, decision, actorName, user, now);

		// A closed state can opt out of the completion event; the case still
		// closes as usual.
		CaseCompletionEnvelopeContent? completionContent = null;
		if (TerminalStates.Find(template, caseRecord.StateId) is { PublishesCompletionEvent: true })
		{
			try
			{
				completionContent = CaseCompletionRenderer.Build(
					caseRecord,
					template,
					transition.ToStateId,
					decision,
					new CompletionActor(user.FindFirstValue("user:id"), actorName, actorEmail),
					now
				);
			}
			catch (CaseEventPayloadException exception)
			{
				_logger.LogWarning(
					exception,
					"Completion payload render failed for case {CaseId} ({CaseType}) on action {ActionId}",
					caseRecord.Id,
					caseRecord.CaseType,
					transition.ActionId
				);
				return CaseActionResult.Failure(
					CaseActionFailureCode.InvalidCompletionEvent,
					exception.Message
				);
			}
		}

		try
		{
			await _persistence.ReplaceAsync(caseRecord, completionContent, cancellationToken);
		}
		catch (CaseConcurrencyException)
		{
			return ConcurrencyConflict(caseRecord.Id);
		}
		_logger.LogInformation(
			"Case {CaseId} ({CaseType}) transitioned from {FromState} to {ToState} via action {ActionId} by {User}",
			caseRecord.Id,
			caseRecord.CaseType,
			previousState,
			caseRecord.StateId,
			transition.ActionId,
			DescribeUser(user)
		);

		return CaseActionResult.Success(caseRecord);
	}

	private static bool TryResolveTransition(
		string caseId,
		Case caseRecord,
		ICaseTemplate template,
		string actionId,
		IReadOnlyDictionary<string, string>? decision,
		[NotNullWhen(true)] out CaseTransition? transition,
		[NotNullWhen(false)] out CaseActionResult? failure
	)
	{
		transition = null;
		failure = null;

		var actionTransitions = template
			.AllTransitions().Where(t =>
				string.Equals(t.ActionId, actionId, StringComparison.OrdinalIgnoreCase)
			)
			.ToList();
		if (actionTransitions.Count == 0)
		{
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.UnknownAction,
				$"Action '{actionId}' is not declared by case type '{caseRecord.CaseType}'."
			);
			return false;
		}

		// An action id can be declared on more than one from-state, so
		// resolve to the transition whose FromStateId matches the case's
		// current state — matching on action id alone would always pick
		// the first declaration and wrongly reject the action from every other
		// state it is valid in. Fall back to the first declaration only so the
		// InvalidTransition message below still names a valid from-state.
		var candidate =
			actionTransitions.FirstOrDefault(t =>
				string.Equals(t.FromStateId, caseRecord.StateId, StringComparison.OrdinalIgnoreCase)
			) ?? actionTransitions[0];

		if (TerminalStates.Find(template, caseRecord.StateId) is { } currentTerminalState)
		{
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.TerminalState,
				$"Case {caseId} is in terminal state '{currentTerminalState.Id}'; no actions are allowed."
			);
			return false;
		}

		if (
			!string.Equals(
				candidate.FromStateId,
				caseRecord.StateId,
				StringComparison.OrdinalIgnoreCase
			)
		)
		{
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.InvalidTransition,
				$"Action '{actionId}' moves cases from '{candidate.FromStateId}', "
					+ $"but {caseId} is in '{caseRecord.StateId}'."
			);
			return false;
		}

		var missingField = candidate.RequiredDecisionFields?.FirstOrDefault(field =>
			decision is null
			|| !decision.TryGetValue(field, out var value)
			|| string.IsNullOrWhiteSpace(value)
		);
		if (missingField is not null)
		{
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.MissingDecisionField,
				$"Action '{candidate.ActionId}' requires decision field '{missingField}'."
			);
			return false;
		}

		transition = candidate;
		return true;
	}

	private static void ApplyTransition(
		Case caseRecord,
		ICaseTemplate template,
		CaseTransition transition,
		IReadOnlyDictionary<string, string>? decision,
		string? actorName,
		ClaimsPrincipal user,
		DateTime now
	)
	{
		var details = new Dictionary<string, string?>
		{
			["actionId"] = transition.ActionId,
			["actionDisplayName"] = transition.DisplayName,
			["fromStateId"] = caseRecord.StateId,
			["toStateId"] = transition.ToStateId,
		};
		caseRecord.StateId = transition.ToStateId;
		caseRecord.IsTerminal = TerminalStates.Find(template, transition.ToStateId) is not null;
		caseRecord.LastModifiedAt = now;
		if (caseRecord.IsTerminal)
		{
			// A closed case is no longer assigned; it keeps who closed it.
			// The caller is the assignee, so their assigned name stands in for a
			// missing actor name.
			caseRecord.ClosedById = ResolveActorUserId(user);
			caseRecord.ClosedByName = actorName ?? caseRecord.AssignedToName;
			caseRecord.ClosedAt = now;
			details[PreviousAssigneeIdKey] = caseRecord.AssignedToId;
			details[PreviousAssigneeNameKey] = caseRecord.AssignedToName;
			caseRecord.AssignedToId = null;
			caseRecord.AssignedToName = null;
			caseRecord.AssignedAt = null;
			caseRecord.AssignedBy = null;
		}
		if (decision is { Count: > 0 })
		{
			caseRecord.Decision = new Dictionary<string, string>(decision);
			foreach (var (field, value) in decision)
			{
				details[$"decision.{field}"] = value;
			}
		}
		AppendTimelineEntry(caseRecord, "state-changed", "Action applied", actorName, user, now, details);
	}

	public async Task<CaseActionResult> ReopenAsync(
		string caseId,
		string? reason,
		string? actorName,
		string? actorEmail,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	)
	{
		// The email is checked like an action's but stored nowhere: a reopen
		// sends no completion event.
		var actorFailure = RequireActorIdentity(user)
			?? RequireCallerNation(user)
			?? NormaliseActorField(ref actorName, ActorNameLabel, MaxActorNameLength)
			?? NormaliseActorField(ref actorEmail, "Actor email", MaxActorEmailLength);
		if (actorFailure is not null)
		{
			return actorFailure;
		}

		var (caseRecord, template, failure) = await LoadAsync(caseId, cancellationToken);
		if (caseRecord is not null && !CaseNationScope.Includes(user, caseRecord))
		{
			return CaseActionResult.Failure(
				CaseActionFailureCode.CaseNotFound,
				$"No case exists with id '{caseId}'."
			);
		}
		if (failure is not null)
		{
			return failure;
		}

		ArgumentNullException.ThrowIfNull(caseRecord);
		ArgumentNullException.ThrowIfNull(template);

		if (!TryResolveReopen(caseId, caseRecord, template, reason, out var reopen, out var trimmedReason, out var reopenFailure))
		{
			return reopenFailure;
		}

		var previousState = caseRecord.StateId;
		var callerId = ResolveActorUserId(user)
			?? throw new InvalidOperationException("Actor identity is required to reopen a case.");
		var now = _timeProvider.GetUtcNow().UtcDateTime;
		caseRecord.StateId = reopen.ReopenedStateId;
		caseRecord.IsTerminal = false;
		caseRecord.ClosedById = null;
		caseRecord.ClosedByName = null;
		caseRecord.ClosedAt = null;
		// The earlier decision stays on the timeline.
		caseRecord.Decision = null;
		caseRecord.AssignedToId = callerId;
		caseRecord.AssignedToName = actorName;
		caseRecord.AssignedBy = callerId;
		caseRecord.AssignedAt = now;
		caseRecord.LastModifiedAt = now;
		AppendTimelineEntry(
			caseRecord,
			"reopened",
			"Case reopened",
			actorName,
			user,
			now,
			new()
			{
				["fromStateId"] = previousState,
				["toStateId"] = reopen.ReopenedStateId,
				["reason"] = trimmedReason,
			}
		);

		try
		{
			await _persistence.ReplaceAsync(caseRecord, null, cancellationToken);
		}
		catch (CaseConcurrencyException)
		{
			return ConcurrencyConflict(caseRecord.Id);
		}
		_logger.LogInformation(
			"Case {CaseId} ({CaseType}) reopened from {FromState} to {ToState} by {User}",
			caseRecord.Id,
			caseRecord.CaseType,
			previousState,
			caseRecord.StateId,
			DescribeUser(user)
		);

		return CaseActionResult.Success(caseRecord);
	}

	public async Task<CaseActionResult> ApplySourceChangeAsync(
		CaseModuleConfig type,
		CaseSourceChange change,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	)
	{
		ArgumentNullException.ThrowIfNull(type);
		ArgumentNullException.ThrowIfNull(change);

		var caseRecord = await _persistence.FindBySourceSystemIdAsync(
			type.CaseType,
			change.SourceSystemId,
			cancellationToken
		);
		if (caseRecord is null)
		{
			return CaseActionResult.Failure(
				CaseActionFailureCode.CaseNotFound,
				$"No {type.CaseType} case exists for source system id '{change.SourceSystemId}'."
			);
		}

		var move = type.SourceSystem?.Moves.FirstOrDefault(m =>
			string.Equals(m.SubmissionState, change.SubmissionState, StringComparison.Ordinal)
			&& m.FromStateIds.Contains(caseRecord.StateId, StringComparer.OrdinalIgnoreCase)
		);
		if (move is null)
		{
			_logger.LogInformation(
				"Case {CaseId} ({CaseType}) left in {StateId}: its state has no move for the change in the source system",
				caseRecord.Id,
				caseRecord.CaseType,
				caseRecord.StateId
			);
			return CaseActionResult.IdempotentReplay(caseRecord);
		}

		var previousState = caseRecord.StateId;
		ApplySourceSystemMove(caseRecord, type, move, change, user, _timeProvider.GetUtcNow().UtcDateTime);

		try
		{
			await _persistence.ReplaceAsync(caseRecord, null, cancellationToken);
		}
		catch (CaseConcurrencyException)
		{
			return ConcurrencyConflict(caseRecord.Id);
		}
		_logger.LogInformation(
			"Case {CaseId} ({CaseType}) moved from {FromState} to {ToState} by a change in the source system",
			caseRecord.Id,
			caseRecord.CaseType,
			previousState,
			caseRecord.StateId
		);

		return CaseActionResult.Success(caseRecord);
	}

	private static void ApplySourceSystemMove(
		Case caseRecord,
		CaseModuleConfig type,
		CaseSourceSystemMove move,
		CaseSourceChange change,
		ClaimsPrincipal user,
		DateTime now
	)
	{
		var details = new Dictionary<string, string?>
		{
			["fromStateId"] = caseRecord.StateId,
			["toStateId"] = move.ToStateId,
			[PreviousAssigneeIdKey] = caseRecord.AssignedToId,
			[PreviousAssigneeNameKey] = caseRecord.AssignedToName,
		};
		if (change.Reason is not null)
		{
			details["reason"] = change.Reason;
		}

		// A state only the source system uses, such as REMOVED, is not a
		// decision on the submission, so the case keeps its earlier closure.
		var sourceSystemState = type.SourceSystem?.States.FirstOrDefault(s => IsState(s, move.ToStateId));
		var toState = sourceSystemState ?? type.AllStates().First(s => IsState(s, move.ToStateId));
		var changedAt = change.ChangedAt ?? now;
		if (sourceSystemState is null)
		{
			caseRecord.ClosedById = toState.IsTerminal ? change.ChangedById : null;
			caseRecord.ClosedByName = toState.IsTerminal ? change.ChangedByName : null;
			caseRecord.ClosedAt = toState.IsTerminal ? changedAt : null;
			caseRecord.Decision = change.Reason is null
				? null
				: new Dictionary<string, string> { ["reason"] = change.Reason };
		}
		caseRecord.StateId = toState.Id;
		caseRecord.IsTerminal = toState.IsTerminal;
		caseRecord.AssignedToId = null;
		caseRecord.AssignedToName = null;
		caseRecord.AssignedAt = null;
		caseRecord.AssignedBy = null;
		caseRecord.LastModifiedAt = now;
		AppendTimelineEntry(
			caseRecord,
			"state-changed",
			"Changed in the source system",
			change.ChangedById is null ? ServiceActor(user) : new Actor(change.ChangedById, change.ChangedByName),
			changedAt,
			details
		);
	}

	private static bool IsState(CaseState state, string stateId) =>
		string.Equals(state.Id, stateId, StringComparison.OrdinalIgnoreCase);

	// The reopen refusals, in the order an action's are checked: the workflow
	// is declared, the case is closed, it is closed in a state the workflow
	// reopens from, and the reason is given.
	private static bool TryResolveReopen(
		string caseId,
		Case caseRecord,
		ICaseTemplate template,
		string? reason,
		[NotNullWhen(true)] out CaseReopenWorkflow? reopen,
		[NotNullWhen(true)] out string? trimmedReason,
		[NotNullWhen(false)] out CaseActionResult? failure
	)
	{
		reopen = null;
		trimmedReason = null;
		failure = null;

		if (template.Reopen is not { } workflow)
		{
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.UnknownAction,
				$"Case type '{caseRecord.CaseType}' has no reopen workflow."
			);
			return false;
		}

		if (TerminalStates.Find(template, caseRecord.StateId) is null)
		{
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.InvalidTransition,
				$"Case {caseId} is open in '{caseRecord.StateId}'; only a closed case can be reopened."
			);
			return false;
		}

		if (!workflow.FromStateIds.Contains(caseRecord.StateId, StringComparer.OrdinalIgnoreCase))
		{
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.TerminalState,
				$"Case {caseId} is closed in '{caseRecord.StateId}', which cannot be reopened."
			);
			return false;
		}

		if (string.IsNullOrWhiteSpace(reason))
		{
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.MissingDecisionField,
				"Reopening a case requires a 'reason'."
			);
			return false;
		}

		reopen = workflow;
		trimmedReason = reason.Trim();
		return true;
	}

	public const int MaxBulkAssignCount = 100;
	public const int MaxBulkUnassignCount = 100;

	public async Task<CaseActionResult> AssignAsync(
		string caseId,
		string? assigneeId,
		string? assigneeName,
		string? actorName,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	)
	{
		if (!TryValidateAssignmentTarget(
			assigneeId,
			assigneeName,
			actorName,
			onlyIfUnassigned: false,
			user,
			out var target,
			out var validationFailure
		))
		{
			return CaseActionResult.Failure(validationFailure.Code, validationFailure.Message);
		}

		var outcome = await AssignCaseAsync(caseId, target, user, cancellationToken);
		if (outcome.IsSuccess)
		{
			return outcome.IsIdempotentReplay
				? CaseActionResult.IdempotentReplay(outcome.Assigned)
				: CaseActionResult.Success(outcome.Assigned);
		}

		return CaseActionResult.Failure(outcome.FailureCode.Value, outcome.Failure.Message);
	}

	public async Task<BulkAssignResult> AssignManyAsync(
		BulkAssignCommand command,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	)
	{
		ArgumentNullException.ThrowIfNull(command);

		if (!TryValidateAssignmentTarget(
			command.AssigneeId,
			command.AssigneeName,
			command.ActorName,
			command.OnlyIfUnassigned,
			user,
			out var target,
			out var targetFailure
		))
		{
			return BulkAssignResult.Failure(targetFailure.Code, targetFailure.Message);
		}

		if (!TryValidateAndDeduplicateCaseIds(command.CaseIds, MaxBulkAssignCount, out var caseIds, out var caseIdsFailure))
		{
			return BulkAssignResult.Failure(caseIdsFailure.Code, caseIdsFailure.Message);
		}

		var assigned = new List<Case>();
		var failed = new List<BulkAssignCaseFailure>();

		foreach (var caseId in caseIds)
		{
			var outcome = await AssignCaseAsync(caseId, target, user, cancellationToken);
			if (outcome.IsSuccess)
			{
				assigned.Add(outcome.Assigned);
			}
			else
			{
				failed.Add(outcome.Failure);
			}
		}

		return BulkAssignResult.Success(assigned, failed);
	}

	private static bool TryValidateAssignmentTarget(
		string? assigneeId,
		string? assigneeName,
		string? actorName,
		bool onlyIfUnassigned,
		ClaimsPrincipal user,
		[NotNullWhen(true)] out AssignmentTarget? target,
		[NotNullWhen(false)] out AssignmentValidationFailure? failure
	)
	{
		target = null;

		var actorFailure = RequireActorIdentity(user)
			?? RequireCallerNation(user)
			?? NormaliseActorField(ref actorName, ActorNameLabel, MaxActorNameLength)
			?? NormaliseActorField(ref assigneeName, "Assignee name", MaxActorNameLength);
		if (actorFailure is { IsSuccess: false })
		{
			failure = new AssignmentValidationFailure(actorFailure.FailureCode.Value, actorFailure.Message);
			return false;
		}

		if (string.IsNullOrWhiteSpace(assigneeId))
		{
			failure = new AssignmentValidationFailure(
				CaseActionFailureCode.InvalidAssignment,
				"Assignee id is required."
			);
			return false;
		}

		var trimmedAssigneeId = assigneeId.Trim();
		if (trimmedAssigneeId.Length > MaxAssigneeIdLength)
		{
			failure = new AssignmentValidationFailure(
				CaseActionFailureCode.InvalidAssignment,
				$"Assignee id must be {MaxAssigneeIdLength} characters or fewer."
			);
			return false;
		}

		failure = null;
		target = new AssignmentTarget(
			trimmedAssigneeId,
			assigneeName,
			actorName,
			onlyIfUnassigned
		);
		return true;
	}

	private static bool TryValidateAndDeduplicateCaseIds(
		IReadOnlyList<string>? rawCaseIds,
		int maxCount,
		[NotNullWhen(true)] out List<string>? caseIds,
		[NotNullWhen(false)] out AssignmentValidationFailure? failure
	)
	{
		caseIds = null;
		failure = null;

		if (rawCaseIds is null || rawCaseIds.Count == 0)
		{
			failure = new AssignmentValidationFailure(
				CaseActionFailureCode.InvalidAssignment,
				"'caseIds' must contain at least one case id."
			);
			return false;
		}

		if (rawCaseIds.Count > maxCount)
		{
			failure = new AssignmentValidationFailure(
				CaseActionFailureCode.InvalidAssignment,
				$"'caseIds' must contain at most {maxCount} case ids."
			);
			return false;
		}

		var deduplicated = new List<string>(rawCaseIds.Count);
		var seen = new HashSet<string>(StringComparer.Ordinal);
		foreach (var rawId in rawCaseIds)
		{
			if (string.IsNullOrWhiteSpace(rawId))
			{
				failure = new AssignmentValidationFailure(
					CaseActionFailureCode.InvalidAssignment,
					"'caseIds' must not contain blank case ids."
				);
				return false;
			}

			var trimmedId = rawId.Trim();
			if (trimmedId.Length > MaxCaseIdLength)
			{
				failure = new AssignmentValidationFailure(
					CaseActionFailureCode.InvalidAssignment,
					$"'caseIds' entries must be {MaxCaseIdLength} characters or fewer."
				);
				return false;
			}

			if (seen.Add(trimmedId))
			{
				deduplicated.Add(trimmedId);
			}
		}

		caseIds = deduplicated;
		return true;
	}

	private sealed record AssignmentTarget(
		string AssigneeId,
		string? AssigneeName,
		string? ActorName,
		bool OnlyIfUnassigned
	);

	private sealed record AssignmentValidationFailure(
		CaseActionFailureCode Code,
		string Message
	);

	private sealed record SingleAssignOutcome(
		Case? Assigned,
		BulkAssignCaseFailure? Failure,
		bool IsIdempotentReplay = false,
		CaseActionFailureCode? FailureCode = null
	)
	{
		[MemberNotNullWhen(true, nameof(Assigned))]
		[MemberNotNullWhen(false, nameof(Failure), nameof(FailureCode))]
		public bool IsSuccess => Failure is null;

		public static SingleAssignOutcome Succeeded(Case caseRecord) => new(caseRecord, null);

		public static SingleAssignOutcome IdempotentReplay(Case caseRecord) =>
			new(caseRecord, null, IsIdempotentReplay: true);

		public static SingleAssignOutcome Failed(
			string caseId,
			string reason,
			string message,
			CaseActionFailureCode failureCode
		) => new(null, new BulkAssignCaseFailure(caseId, reason, message), FailureCode: failureCode);
	}

	private async Task<SingleAssignOutcome> AssignCaseAsync(
		string caseId,
		AssignmentTarget target,
		ClaimsPrincipal user,
		CancellationToken cancellationToken
	)
	{
		var caseRecord = await _persistence.GetByIdAsync(caseId, cancellationToken);
		if (caseRecord is null || !CaseNationScope.Includes(user, caseRecord))
		{
			return SingleAssignOutcome.Failed(
				caseId,
				BulkAssignFailureReasons.NotFound,
				$"No case exists with id '{caseId}'.",
				CaseActionFailureCode.CaseNotFound
			);
		}

		if (RequireNonTerminalState(caseRecord, "assigned") is { IsSuccess: false } terminalFailure)
		{
			return SingleAssignOutcome.Failed(
				caseId,
				BulkAssignFailureReasons.TerminalState,
				terminalFailure.Message,
				terminalFailure.FailureCode.Value
			);
		}

		if (target.OnlyIfUnassigned && caseRecord.AssignedToId is not null)
		{
			return SingleAssignOutcome.Failed(
				caseId,
				BulkAssignFailureReasons.AlreadyAssigned,
				"Case is already assigned.",
				CaseActionFailureCode.InvalidAssignment
			);
		}

		var actorUserId = ResolveActorUserId(user);

		// RA-323: every caseworker may assign to anyone, including
		// re-assigning an already-assigned item — there is no permission
		// tier to check here any more.
		var alreadyAssignedToSameUser =
			!target.OnlyIfUnassigned
			&& string.Equals(caseRecord.AssignedToId, target.AssigneeId, StringComparison.Ordinal)
			&& string.Equals(caseRecord.AssignedToName, target.AssigneeName, StringComparison.Ordinal);

		if (alreadyAssignedToSameUser)
		{
			// Re-assigning to the same user when onlyIfUnassigned is false is a
			// no-op: persist nothing, write no audit entry, and tell the caller
			// this was a replay so the single-case endpoint can surface
			// X-Idempotent-Replay: true.
			return SingleAssignOutcome.IdempotentReplay(caseRecord);
		}

		var previousAssigneeId = caseRecord.AssignedToId;
		var previousAssigneeName = caseRecord.AssignedToName;
		caseRecord.AssignedToId = target.AssigneeId;
		caseRecord.AssignedToName = target.AssigneeName;
		caseRecord.AssignedAt = _timeProvider.GetUtcNow().UtcDateTime;
		caseRecord.AssignedBy = actorUserId
			?? throw new InvalidOperationException("Actor identity is required for assignment.");
		caseRecord.LastModifiedAt = caseRecord.AssignedAt.Value;
		AppendTimelineEntry(
			caseRecord,
			"assigned",
			"Assigned",
			target.ActorName,
			user,
			caseRecord.AssignedAt.Value,
			new()
			{
				["assigneeId"] = target.AssigneeId,
				["assigneeName"] = target.AssigneeName,
				[PreviousAssigneeIdKey] = previousAssigneeId,
				[PreviousAssigneeNameKey] = previousAssigneeName,
			}
		);
		try
		{
			await _persistence.ReplaceAsync(caseRecord, cancellationToken: cancellationToken);
		}
		catch (CaseConcurrencyException)
		{
			if (target.OnlyIfUnassigned)
			{
				var reloaded = await _persistence.GetByIdAsync(caseId, cancellationToken);
				if (reloaded?.AssignedToId is not null)
				{
					return SingleAssignOutcome.Failed(
						caseId,
						BulkAssignFailureReasons.AlreadyAssigned,
						"Case is already assigned.",
						CaseActionFailureCode.InvalidAssignment
					);
				}
			}

			return SingleAssignOutcome.Failed(
				caseId,
				BulkAssignFailureReasons.ConcurrencyConflict,
				$"Case '{caseRecord.Id}' was modified concurrently. Reload the case and retry.",
				CaseActionFailureCode.ConcurrencyConflict
			);
		}
		_logger.LogInformation(
			"Case {CaseId} ({CaseType}) assigned from {PreviousAssignee} to {NewAssignee} by {User}",
			caseRecord.Id,
			caseRecord.CaseType,
			previousAssigneeId ?? "(unassigned)",
			target.AssigneeId,
			DescribeUser(user)
		);

		return SingleAssignOutcome.Succeeded(caseRecord);
	}

	public async Task<CaseActionResult> UnassignAsync(
		string caseId,
		string? actorName,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	)
	{
		if (!TryValidateUnassignActor(actorName, user, out var normalisedActorName, out var failure))
		{
			return CaseActionResult.Failure(failure.Code, failure.Message);
		}

		return await UnassignCaseAsync(caseId, normalisedActorName, user, cancellationToken);
	}

	public async Task<BulkUnassignResult> UnassignManyAsync(
		BulkUnassignCommand command,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	)
	{
		ArgumentNullException.ThrowIfNull(command);

		if (!TryValidateUnassignActor(command.ActorName, user, out var actorName, out var actorFailure))
		{
			return BulkUnassignResult.Failure(actorFailure.Code, actorFailure.Message);
		}

		if (!TryValidateAndDeduplicateCaseIds(command.CaseIds, MaxBulkUnassignCount, out var caseIds, out var caseIdsFailure))
		{
			return BulkUnassignResult.Failure(caseIdsFailure.Code, caseIdsFailure.Message);
		}

		var unassigned = new List<Case>();
		var failed = new List<BulkUnassignCaseFailure>();

		foreach (var caseId in caseIds)
		{
			var outcome = await UnassignCaseAsync(caseId, actorName, user, cancellationToken);
			if (outcome.IsSuccess)
			{
				unassigned.Add(outcome.Case);
			}
			else
			{
				failed.Add(ToBulkUnassignFailure(caseId, outcome.FailureCode.Value, outcome.Message));
			}
		}

		return BulkUnassignResult.Success(unassigned, failed);
	}

	private static bool TryValidateUnassignActor(
		string? actorName,
		ClaimsPrincipal user,
		out string? normalisedActorName,
		[NotNullWhen(false)] out AssignmentValidationFailure? failure
	)
	{
		var actorFailure = RequireActorIdentity(user)
			?? RequireCallerNation(user)
			?? NormaliseActorField(ref actorName, ActorNameLabel, MaxActorNameLength);
		if (actorFailure is { IsSuccess: false })
		{
			normalisedActorName = null;
			failure = new AssignmentValidationFailure(actorFailure.FailureCode.Value, actorFailure.Message);
			return false;
		}

		normalisedActorName = actorName;
		failure = null;
		return true;
	}

	private async Task<CaseActionResult> UnassignCaseAsync(
		string caseId,
		string? actorName,
		ClaimsPrincipal user,
		CancellationToken cancellationToken
	)
	{
		var caseRecord = await _persistence.GetByIdAsync(caseId, cancellationToken);
		if (caseRecord is null || !CaseNationScope.Includes(user, caseRecord))
		{
			return CaseActionResult.Failure(
				CaseActionFailureCode.CaseNotFound,
				$"No case exists with id '{caseId}'."
			);
		}

		if (RequireNonTerminalState(caseRecord, "unassigned") is { } terminalFailure)
		{
			return terminalFailure;
		}

		if (caseRecord.AssignedToId is null)
		{
			// Idempotent: already unassigned, nothing to do. Flag as a
			// replay so the single-case endpoint can set X-Idempotent-Replay: true.
			return CaseActionResult.IdempotentReplay(caseRecord);
		}

		var previousAssigneeId = caseRecord.AssignedToId;
		var previousAssigneeName = caseRecord.AssignedToName;
		var now = _timeProvider.GetUtcNow().UtcDateTime;
		caseRecord.AssignedToId = null;
		caseRecord.AssignedToName = null;
		caseRecord.AssignedAt = null;
		caseRecord.AssignedBy = null;
		caseRecord.LastModifiedAt = now;
		AppendTimelineEntry(
			caseRecord,
			"unassigned",
			"Unassigned",
			actorName,
			user,
			now,
			new()
			{
				[PreviousAssigneeIdKey] = previousAssigneeId,
				[PreviousAssigneeNameKey] = previousAssigneeName,
			}
		);
		try
		{
			await _persistence.ReplaceAsync(caseRecord, cancellationToken: cancellationToken);
		}
		catch (CaseConcurrencyException)
		{
			return ConcurrencyConflict(caseRecord.Id);
		}
		_logger.LogInformation(
			"Case {CaseId} ({CaseType}) unassigned (was {PreviousAssignee}) by {User}",
			caseRecord.Id,
			caseRecord.CaseType,
			previousAssigneeId,
			DescribeUser(user)
		);

		return CaseActionResult.Success(caseRecord);
	}

	private static BulkUnassignCaseFailure ToBulkUnassignFailure(
		string caseId,
		CaseActionFailureCode failureCode,
		string message
	)
	{
		var reason = failureCode switch
		{
			CaseActionFailureCode.CaseNotFound => BulkUnassignFailureReasons.NotFound,
			CaseActionFailureCode.ConcurrencyConflict => BulkUnassignFailureReasons.ConcurrencyConflict,
			_ => BulkUnassignFailureReasons.TerminalState,
		};
		return new BulkUnassignCaseFailure(caseId, reason, message);
	}

	/// <summary>
	/// Maximum length of a single note body. Picked to comfortably hold a
	/// long paragraph of assessor narrative without enabling the field as a
	/// dumping ground for documents. Enforced at the service boundary so
	/// callers see the same limit regardless of transport.
	/// </summary>
	public const int MaxNoteLength = 4000;

	/// <summary>
	/// Maximum length of each case id in a bulk assignment or unassignment
	/// request, preventing oversized query filters or echoed failure payloads.
	/// </summary>
	public const int MaxCaseIdLength = 128;

	/// <summary>
	/// Maximum length of the assignee's user id, matching
	/// <c>ClientIdAuthenticationOptions.MaxUserIdLength</c> so the field
	/// cannot bloat the case document or timeline details.
	/// </summary>
	public const int MaxAssigneeIdLength = 128;

	/// <summary>
	/// Maximum length of the actor's name, recorded on every timeline entry.
	/// Matches the cap the <c>x-cdp-user-name</c> header had, so the field
	/// cannot bloat the case document.
	/// </summary>
	public const int MaxActorNameLength = 256;

	/// <summary>
	/// Maximum length of the actor's email, rendered into completion events.
	/// 320 is the longest address RFC 5321 allows.
	/// </summary>
	public const int MaxActorEmailLength = 320;

	/// <summary>
	/// Trims <paramref name="value"/>, treating blank as absent, and refuses
	/// it when over <paramref name="maxLength"/> rather than truncating, as
	/// the value is audit attribution.
	/// </summary>
	private static CaseActionResult? NormaliseActorField(ref string? value, string label, int maxLength)
	{
		value = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
		return value?.Length > maxLength
			? CaseActionResult.Failure(
				CaseActionFailureCode.InvalidActor,
				$"{label} must be {maxLength} characters or fewer."
			)
			: null;
	}

	public async Task<CaseActionResult> AddNoteAsync(
		string caseId,
		string text,
		string? actorName,
		ClaimsPrincipal user,
		CancellationToken cancellationToken = default
	)
	{
		if (RequireActorIdentity(user) is { } identityFailure)
		{
			return identityFailure;
		}
		if (RequireCallerNation(user) is { } nationFailure)
		{
			return nationFailure;
		}
		if (NormaliseActorField(ref actorName, ActorNameLabel, MaxActorNameLength) is { } nameFailure)
		{
			return nameFailure;
		}

		if (!ValidateNoteText(text, out var trimmed, out var noteFailure))
		{
			return noteFailure
				?? throw new InvalidOperationException("Note validation failed without a failure result.");
		}

		// Case-level note (RA-96): a single GetByIdAsync, no template
		// resolution required, so the note still works for legacy items
		// whose case type is no longer configured and which carry no
		// template snapshot.
		var caseRecord = await _persistence.GetByIdAsync(caseId, cancellationToken);
		if (caseRecord is null || !CaseNationScope.Includes(user, caseRecord))
		{
			return CaseActionResult.Failure(
				CaseActionFailureCode.CaseNotFound,
				$"No case exists with id '{caseId}'."
			);
		}

		var now = _timeProvider.GetUtcNow().UtcDateTime;
		caseRecord.LastModifiedAt = now;

		AppendTimelineEntry(
			caseRecord,
			"note-added",
			"Note added",
			actorName,
			user,
			now,
			new() { ["text"] = trimmed }
		);

		try
		{
			await _persistence.ReplaceAsync(caseRecord, cancellationToken: cancellationToken);
		}
		catch (CaseConcurrencyException)
		{
			return ConcurrencyConflict(caseRecord.Id);
		}
		_logger.LogInformation(
			"Note added to case {CaseId} ({CaseType}) by {User}",
			caseRecord.Id,
			caseRecord.CaseType,
			DescribeUser(user)
		);

		return CaseActionResult.Success(caseRecord);
	}

	private static bool ValidateNoteText(
		string text,
		out string? trimmed,
		out CaseActionResult? failure
	)
	{
		if (string.IsNullOrWhiteSpace(text))
		{
			trimmed = null;
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.InvalidNote,
				"Note text is required."
			);
			return false;
		}

		var t = text.Trim();
		if (t.Length > MaxNoteLength)
		{
			trimmed = null;
			failure = CaseActionResult.Failure(
				CaseActionFailureCode.InvalidNote,
				$"Note text must be {MaxNoteLength} characters or fewer."
			);
			return false;
		}

		trimmed = t;
		failure = null;
		return true;
	}

	public CaseEngineProjection Project(Case caseRecord)
	{
		ArgumentNullException.ThrowIfNull(caseRecord);

		var template = ResolveTemplate(caseRecord);
		if (template is null)
		{
			// The case exists but its case type is no longer configured and
			// no snapshot is on file (e.g. a legacy item). Render it as having
			// no available actions so callers can still display it.
			return new CaseEngineProjection(
				caseRecord,
				ResolveTemplateVersion(caseRecord),
				Array.Empty<CaseTransition>()
			);
		}

		var isTerminal = TerminalStates.Find(template, caseRecord.StateId) is not null;

		IReadOnlyCollection<CaseTransition> available = isTerminal
			? Array.Empty<CaseTransition>()
			: template
				.AllTransitions().Where(t =>
					string.Equals(
						t.FromStateId,
						caseRecord.StateId,
						StringComparison.OrdinalIgnoreCase
					)
				)
				.ToList();

		return new CaseEngineProjection(
			caseRecord,
			template.TemplateVersion,
			available
		);
	}

	private async Task<(
		Case? Case,
		ICaseTemplate? Template,
		CaseActionResult? Failure
	)> LoadAsync(string caseId, CancellationToken cancellationToken)
	{
		var caseRecord = await _persistence.GetByIdAsync(caseId, cancellationToken);
		if (caseRecord is null)
		{
			return (
				null,
				null,
				CaseActionResult.Failure(
					CaseActionFailureCode.CaseNotFound,
					$"No case exists with id '{caseId}'."
				)
			);
		}

		var template = ResolveTemplate(caseRecord);
		if (template is null)
		{
			return (
				caseRecord,
				null,
				CaseActionResult.Failure(
					CaseActionFailureCode.UnknownAction,
					$"Case {caseId} references unregistered type '{caseRecord.CaseType}' and has no stored template snapshot."
				)
			);
		}

		return (caseRecord, template, null);
	}

	/// <summary>
	/// Pick the template the engine should reason about for a case. The
	/// snapshot stored on the case wins so that historical items keep
	/// their original action set even if the live type has since changed; the
	/// live type is used only as a fallback for items submitted without a
	/// snapshot. A snapshot taken before the type had a reopen workflow takes
	/// the live type's, so cases submitted before it can be reopened.
	/// </summary>
	private ICaseTemplate? ResolveTemplate(Case caseRecord)
	{
		var live = _registry.Find(caseRecord.CaseType);
		if (caseRecord.TemplateSnapshot is not { } snapshot)
		{
			return live;
		}

		return snapshot.Reopen is null && live?.Reopen is { } liveReopen
			? snapshot.WithReopen(liveReopen)
			: snapshot;
	}

	/// <summary>
	/// Refuse assignment and unassignment of a concluded case. They are the
	/// two operations that reach a case without going through
	/// <see cref="ApplyActionAsync"/>, so they check terminality themselves.
	/// Terminality comes from the case's own template via
	/// <see cref="TerminalStates.Find"/>, so a case is judged by the template
	/// version it was submitted under.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Fails <em>closed</em> when the template cannot be resolved at all,
	/// matching <see cref="ApplyActionAsync"/>, which refuses the same
	/// condition before it ever reaches its terminal check. Otherwise a legacy
	/// pre-snapshot item sitting in a terminal state would become freely
	/// assignable the moment its type was de-registered or renamed — the very
	/// hole this guard exists to close, reached through a different door.
	/// </para>
	/// </remarks>
	/// <param name="operation">
	/// Past-tense verb naming the refused mutation, e.g. <c>"assigned"</c>.
	/// </param>
	private CaseActionResult? RequireNonTerminalState(Case caseRecord, string operation)
	{
		var template = ResolveTemplate(caseRecord);
		if (template is null)
		{
			_logger.LogWarning(
				"Case {CaseId} refused {Operation}: type {CaseType} is not registered "
					+ "and the item has no template snapshot, so terminality cannot be determined",
				caseRecord.Id,
				operation,
				caseRecord.CaseType
			);

			return CaseActionResult.Failure(
				CaseActionFailureCode.UnknownAction,
				"This case cannot be changed because its type is no longer available."
			);
		}

		// A state the template does not declare carries no terminal metadata,
		// so there is nothing to fail closed on: it is not evidence the case is
		// closed, only that the state is unmodelled. Kept permissive so a
		// mis-seeded state id does not silently freeze assignment; the
		// unresolvable-template case above is the one that hides real terminal
		// states behind an absence.
		if (TerminalStates.Find(template, caseRecord.StateId) is not { } terminal)
		{
			return null;
		}

		_logger.LogInformation(
			"Case {CaseId} ({CaseType}) refused {Operation}: terminal state {StateId}",
			caseRecord.Id,
			caseRecord.CaseType,
			operation,
			terminal.Id
		);

		// The frontend shows ProblemDetails.detail to the caseworker, so the
		// message names no case id; the id is in the log line above.
		return CaseActionResult.Failure(
			CaseActionFailureCode.TerminalState,
			$"This case has been {terminal.DisplayName.ToLowerInvariant()} "
				+ $"and can no longer be {operation}."
		);
	}

	private string ResolveTemplateVersion(Case caseRecord) =>
		caseRecord.TemplateVersion
		?? caseRecord.TemplateSnapshot?.TemplateVersion
		?? _registry.Find(caseRecord.CaseType)?.TemplateVersion
		?? "unknown";

	/// <summary>
	/// Append a single entry to the case's timeline (RA-97). Called
	/// from every engine method on the success path so every case type
	/// has a complete, automatic audit trail. The actor's id, from the
	/// supplied principal, and name are snapshotted at write time.
	/// </summary>
	private static void AppendTimelineEntry(
		Case caseRecord,
		string action,
		string actionDisplayName,
		string? actorName,
		ClaimsPrincipal? user,
		DateTime performedAt,
		Dictionary<string, string?> details
	) =>
		AppendTimelineEntry(
			caseRecord,
			action,
			actionDisplayName,
			new Actor(
				ResolveActorUserId(user)
					?? throw new InvalidOperationException("Timeline entry requires an actor id."),
				actorName),
			performedAt,
			details
		);

	private static void AppendTimelineEntry(
		Case caseRecord,
		string action,
		string actionDisplayName,
		Actor actor,
		DateTime performedAt,
		Dictionary<string, string?> details
	)
	{
		caseRecord.Timeline.Add(
			new CaseTimelineEntry
			{
				Action = action,
				ActionDisplayName = actionDisplayName,
				Details = details,
				PerformedAt = performedAt,
				PerformedById = actor.Id,
				PerformedByName = actor.Name,
				// Snapshot the state as of this event. Every
				// caller invokes this AFTER any state mutation
				// (submit sets the initial state, state-changed assigns
				// transition.ToStateId first), so caseRecord.StateId is the
				// resulting post-mutation state for this entry.
				StateId = caseRecord.StateId,
			}
		);
	}

	/// <summary>
	/// Cases are created by a source system rather than a person, so the
	/// birth entry names the calling service by its verified client id.
	/// </summary>
	private static Actor ServiceActor(ClaimsPrincipal user)
	{
		var clientId = user.FindFirstValue("client_id");
		return new Actor($"service:{clientId}", clientId);
	}

	private sealed record Actor(string Id, string? Name);

	private static CaseActionResult ConcurrencyConflict(string caseId) =>
		CaseActionResult.Failure(
			CaseActionFailureCode.ConcurrencyConflict,
			$"Case '{caseId}' was modified concurrently. Reload the case and retry."
		);

	private static string DescribeUser(ClaimsPrincipal? user) =>
		user?.FindFirstValue("user:id")
		?? user?.FindFirstValue("client_id")
		?? user?.FindFirstValue(ClaimTypes.NameIdentifier)
		?? "unknown";

	/// <summary>
	/// Mutating operations require an end-user identity (forwarded by the
	/// BFF as the <c>user:id</c> claim). When it is missing the engine
	/// refuses the call rather than recording an audit entry that cannot be
	/// traced back to a real human — client_id and "unknown" are NOT
	/// acceptable substitutes for accountability.
	/// </summary>
	private static CaseActionResult? RequireActorIdentity(ClaimsPrincipal? user)
	{
		if (ResolveActorUserId(user) is not null)
		{
			return null;
		}
		return CaseActionResult.Failure(
			CaseActionFailureCode.MissingActorIdentity,
			"Mutating this case requires an authenticated end user; "
				+ "the request did not include a 'user:id' claim."
		);
	}

	/// <summary>
	/// Caseworker operations are scoped to the caller's nation, so a caller
	/// without a <c>user:nation</c> claim is refused.
	/// </summary>
	private static CaseActionResult? RequireCallerNation(ClaimsPrincipal? user)
	{
		if (CaseNationScope.CallerNation(user) is not null)
		{
			return null;
		}
		return CaseActionResult.Failure(
			CaseActionFailureCode.NotAuthorized,
			"Acting on a case requires a 'user:nation' claim scoping the caller to a nation."
		);
	}

	/// <summary>
	/// The acting end-user's identifier as forwarded by the BFF, or
	/// <c>null</c> when the request only carries a service identity.
	/// </summary>
	private static string? ResolveActorUserId(ClaimsPrincipal? user)
	{
		var id = user?.FindFirstValue("user:id");
		return string.IsNullOrWhiteSpace(id) ? null : id;
	}
}
