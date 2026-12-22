namespace WasteRegulatorCaseManagement.Cases;

/// <summary>Who a listed case is assigned to, relative to the caller.</summary>
public enum CaseAssignedTo
{
	/// <summary>Assigned to the caller.</summary>
	Self,

	/// <summary>Assigned to someone other than the caller.</summary>
	Others,

	/// <summary>Not assigned to anyone.</summary>
	Nobody,
}
