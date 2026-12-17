namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Filter, search and pagination parameters accepted by
/// <see cref="ICasePersistence.QueryAsync"/>.
/// </summary>
/// <param name="CaseTypes">
/// Restrict to items whose <see cref="Case.CaseType"/> is in this set.
/// Empty/null means "any type".
/// </param>
/// <param name="StateIds">
/// Restrict to items whose <see cref="Case.StateId"/> is in this set.
/// Empty/null means "any state".
/// </param>
/// <param name="Search">
/// Matched case-insensitively against the start of <see cref="Case.Id"/>, so a
/// full or partial id finds the case. Whitespace-only values are ignored.
/// </param>
/// <param name="AssigneeId">
/// Restrict to items assigned to this user id. Empty/null means "any
/// assignee". Mutually combinable with <paramref name="UnassignedOnly"/>:
/// supplying both narrows to the union (assigned to id OR unassigned),
/// which is the natural shape for a "show me my work and anything still up
/// for grabs" view.
/// </param>
/// <param name="UnassignedOnly">
/// When <c>true</c>, restricts to items that have no assignee. Combined with
/// <paramref name="AssigneeId"/> as described above.
/// </param>
/// <param name="Page">1-based page number. Coerced to a minimum of 1.</param>
/// <param name="PageSize">Page size. Coerced into [<see cref="MinPageSize"/>, <see cref="MaxPageSize"/>].</param>
/// <param name="Nation">
/// Restrict to cases of this nation. Set from the caller's
/// <c>user:nation</c> claim, never from the query string.
/// </param>
/// <param name="OrgId">
/// Restrict to cases of this organisation. Empty/null means "any organisation".
/// </param>
/// <param name="ProducerTypes">
/// Restrict to cases whose <see cref="Case.ProducerType"/> is in this set.
/// Empty/null means "any producer type".
/// </param>
/// <param name="IsTerminal">
/// <c>true</c> restricts to concluded cases, <c>false</c> to open ones;
/// <c>null</c> means both.
/// </param>
/// <param name="AssignedTo">
/// Restrict to cases whose assignee, relative to <paramref name="CallerUserId"/>,
/// is any in this set. Empty/null means "any assignee".
/// </param>
/// <param name="CallerUserId">
/// The user <see cref="CaseAssignedTo.Self"/> and
/// <see cref="CaseAssignedTo.Others"/> are relative to. Set from the caller's
/// <c>user:id</c> claim, never from the query string.
/// </param>
public sealed record CaseQuery(
	IReadOnlyCollection<string>? CaseTypes = null,
	IReadOnlyCollection<string>? StateIds = null,
	string? Search = null,
	string? AssigneeId = null,
	bool UnassignedOnly = false,
	int Page = 1,
	int PageSize = 20,
	string? Nation = null,
	string? Sort = null,
	bool? SortDescending = null,
	string? OrgId = null,
	bool? IsTerminal = null,
	IReadOnlyCollection<string>? ProducerTypes = null,
	IReadOnlyCollection<CaseAssignedTo>? AssignedTo = null,
	string? CallerUserId = null)
{
	public const int DefaultPageSize = 20;
	public const int MinPageSize = 1;
	public const int MaxPageSize = 100;
	/// <summary>
	/// Maximum page number. Together with <see cref="MaxPageSize"/> this caps
	/// the total skip cost (Mongo "skip" is O(skip)) and prevents an
	/// attacker from issuing requests like <c>?page=999999999</c> to force
	/// the database into pathological scans (a cheap DoS vector).
	/// </summary>
	public const int MaxPage = 1000;

	/// <summary>The 1-based page number, clamped to [1, <see cref="MaxPage"/>].</summary>
	public int NormalisedPage => Page < 1 ? 1 : Page > MaxPage ? MaxPage : Page;

	/// <summary>
	/// True when <see cref="Page"/> exceeds <see cref="MaxPage"/>. Endpoints
	/// should reject the request with 400 rather than silently clamping so
	/// the client cannot accidentally page off the end of the data.
	/// </summary>
	public bool ExceedsPageCap => Page > MaxPage;

	/// <summary>The page size clamped into [<see cref="MinPageSize"/>, <see cref="MaxPageSize"/>].</summary>
	public int NormalisedPageSize =>
		PageSize < MinPageSize ? MinPageSize :
		PageSize > MaxPageSize ? MaxPageSize : PageSize;

	/// <summary>Trimmed search needle, or <c>null</c> if blank/whitespace.</summary>
	public string? NormalisedSearch =>
		string.IsNullOrWhiteSpace(Search) ? null : Search.Trim();

	/// <summary>Trimmed assignee id, or <c>null</c> if blank/whitespace.</summary>
	public string? NormalisedAssigneeId =>
		string.IsNullOrWhiteSpace(AssigneeId) ? null : AssigneeId.Trim();

	/// <summary>Trimmed organisation id, or <c>null</c> if blank/whitespace.</summary>
	public string? NormalisedOrgId =>
		string.IsNullOrWhiteSpace(OrgId) ? null : OrgId.Trim();
}

/// <summary>
/// One page of cases returned from <see cref="ICasePersistence.QueryAsync"/>.
/// </summary>
public sealed record CasePage(
	IReadOnlyList<Case> Items,
	long TotalCount,
	int Page,
	int PageSize);
