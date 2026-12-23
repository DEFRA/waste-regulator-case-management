namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The case types this instance accepts, replaced as a whole by
/// <see cref="Load"/> when <see cref="CaseModuleConfigLoader"/> reads them
/// from the database at startup.
/// </summary>
public sealed class CaseRegistry
{
	private volatile Dictionary<string, CaseModuleConfig> _types;

	public CaseRegistry(IEnumerable<CaseModuleConfig> types) => _types = Index(types);

	public IReadOnlyCollection<CaseModuleConfig> Types => _types.Values.ToList().AsReadOnly();

	public CaseModuleConfig? Find(string caseType) =>
		caseType is not null && _types.TryGetValue(caseType, out var type) ? type : null;

	public void Load(IEnumerable<CaseModuleConfig> types) => _types = Index(types);

	private static Dictionary<string, CaseModuleConfig> Index(IEnumerable<CaseModuleConfig> types)
	{
		var indexed = new Dictionary<string, CaseModuleConfig>(StringComparer.OrdinalIgnoreCase);
		foreach (var type in types)
		{
			Validate(type);
			indexed[type.CaseType] = type;
		}
		return indexed;
	}

	private static void Validate(CaseModuleConfig type)
	{
		var stateIds = type.States.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
		if (!stateIds.Contains(type.InitialStateId))
		{
			throw new InvalidCaseModuleConfigException(
				$"Case type '{type.CaseType}' starts in undeclared state '{type.InitialStateId}'.");
		}

		// A reopen block read from JSON or BSON gets null for a list it leaves out.
		if (type.Reopen is { FromStateIds: null } or { States: null } or { Transitions: null })
		{
			throw new InvalidCaseModuleConfigException(
				$"Case type '{type.CaseType}' has a reopen workflow without 'fromStateIds', 'states' or 'transitions'.");
		}

		if (type.SourceSystem is { } workflow && LeavesOutAField(workflow))
		{
			throw new InvalidCaseModuleConfigException(
				$"Case type '{type.CaseType}' has a source system workflow without 'states' or 'moves', or a move without 'submissionState', 'fromStateIds' or 'toStateId'.");
		}

		var declaredStates = type.AllStates().Concat(type.SourceSystem?.States ?? []).ToList();
		var repeatedState = declaredStates
			.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase)
			.FirstOrDefault(group => group.Count() > 1);
		if (repeatedState is not null)
		{
			throw new InvalidCaseModuleConfigException(
				$"Case type '{type.CaseType}' declares state '{repeatedState.Last().Id}' more than once.");
		}

		var invalidTransition = type.Transitions.FirstOrDefault(
			transition =>
				!stateIds.Contains(transition.FromStateId) || !stateIds.Contains(transition.ToStateId)
		);
		if (invalidTransition is not null)
		{
			throw new InvalidCaseModuleConfigException(
				$"Case type '{type.CaseType}' action '{invalidTransition.ActionId}' moves between undeclared states.");
		}

		if (type.Reopen is { } reopen)
		{
			ValidateReopen(type, reopen);
		}

		if (type.SourceSystem is { } sourceSystem)
		{
			ValidateSourceSystem(type, sourceSystem, declaredStates);
		}
	}

	// A workflow read from JSON or BSON gets null for a field it leaves out.
	private static bool LeavesOutAField(CaseSourceSystemWorkflow workflow) =>
		workflow is { States: null } or { Moves: null }
		|| workflow.Moves.Any(move =>
			string.IsNullOrWhiteSpace(move.SubmissionState) || move.FromStateIds is null || move.ToStateId is null);

	// The source system can move a case between any declared states, but a
	// submission state must lead to one state only from each state. It is sent by
	// the caller and matched exactly, so it must be spelled as declared.
	private static void ValidateSourceSystem(
		CaseModuleConfig type,
		CaseSourceSystemWorkflow sourceSystem,
		IReadOnlyCollection<CaseState> declaredStates
	)
	{
		var stateIds = declaredStates.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var seen = new HashSet<(string SubmissionState, string FromStateId)>();
		foreach (var move in sourceSystem.Moves)
		{
			if (!declaredStates.Any(s => string.Equals(s.Id, move.SubmissionState, StringComparison.Ordinal)))
			{
				throw new InvalidCaseModuleConfigException(
					$"Case type '{type.CaseType}' has a source system move for undeclared submission state '{move.SubmissionState}'.");
			}

			var undeclared = move.FromStateIds.Append(move.ToStateId).FirstOrDefault(id => !stateIds.Contains(id));
			if (undeclared is not null)
			{
				throw new InvalidCaseModuleConfigException(
					$"Case type '{type.CaseType}' submission state '{move.SubmissionState}' uses undeclared state '{undeclared}'.");
			}

			var repeated = move.FromStateIds.FirstOrDefault(id => !seen.Add((move.SubmissionState, id.ToUpperInvariant())));
			if (repeated is not null)
			{
				throw new InvalidCaseModuleConfigException(
					$"Case type '{type.CaseType}' submission state '{move.SubmissionState}' has more than one move from state '{repeated}'.");
			}
		}
	}

	// The reopen workflow is separate from the main one: a case is reopened
	// from a closed state into an open reopen state, and its actions move only
	// between reopen states.
	private static void ValidateReopen(CaseModuleConfig type, CaseReopenWorkflow reopen)
	{
		var allStates = type.AllStates().ToList();
		foreach (var fromStateId in reopen.FromStateIds)
		{
			var fromState = allStates.FirstOrDefault(s => string.Equals(s.Id, fromStateId, StringComparison.OrdinalIgnoreCase))
				?? throw new InvalidCaseModuleConfigException(
					$"Case type '{type.CaseType}' is reopened from undeclared state '{fromStateId}'.");
			if (!fromState.IsTerminal)
			{
				throw new InvalidCaseModuleConfigException(
					$"Case type '{type.CaseType}' is reopened from open state '{fromStateId}'.");
			}
		}

		var reopenStateIds = reopen.States.Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var reopenedState = reopen.States.FirstOrDefault(
			s => string.Equals(s.Id, reopen.ReopenedStateId, StringComparison.OrdinalIgnoreCase))
			?? throw new InvalidCaseModuleConfigException(
				$"Case type '{type.CaseType}' reopens into '{reopen.ReopenedStateId}', which is not one of its reopen states.");
		if (reopenedState.IsTerminal)
		{
			throw new InvalidCaseModuleConfigException(
				$"Case type '{type.CaseType}' reopens into closed state '{reopenedState.Id}'.");
		}

		var invalidTransition = reopen.Transitions.FirstOrDefault(
			transition =>
				!reopenStateIds.Contains(transition.FromStateId) || !reopenStateIds.Contains(transition.ToStateId)
		);
		if (invalidTransition is not null)
		{
			throw new InvalidCaseModuleConfigException(
				$"Case type '{type.CaseType}' reopen action '{invalidTransition.ActionId}' moves between states that are not its reopen states.");
		}
	}
}

public sealed class InvalidCaseModuleConfigException(string message) : Exception(message);
