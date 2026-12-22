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

		var repeatedState = type.AllStates()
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
