namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Turns a caseworker's <see cref="CaseListRequest"/> into a
/// <see cref="CaseQuery"/>, ignoring blank values.
/// </summary>
internal static class CaseQueryBinding
{
	public static CaseQuery FromRequest(CaseListRequest request) =>
		new(
			CaseTypes: Values(request.CaseType),
			StateIds: Values(request.StateId),
			Search: Value(request.Search),
			Page: request.Page ?? 1,
			PageSize: request.PageSize ?? CaseQuery.DefaultPageSize,
			Sort: Value(request.Sort),
			SortDescending: CaseSort.Descending(request.Dir),
			OrgId: Value(request.OrgId),
			ProducerTypes: Values(request.ProducerType),
			IsTerminal: request.IsTerminal,
			AssignedTo: AssignedTo(request.AssignedTo)
		);

	/// <summary>
	/// Search only sorts by date, so any other <c>sort</c> is treated as
	/// <c>date</c>.
	/// </summary>
	public static CaseQuery FromSearchRequest(CaseSearchRequest request) =>
		new(
			CaseTypes: Values(request.CaseType),
			OrganisationSearch: Value(request.Search),
			RelevantYear: request.RelevantYear,
			Page: request.Page ?? 1,
			PageSize: request.PageSize ?? CaseQuery.DefaultPageSize,
			ProducerTypes: Values(request.ProducerType),
			Sort: CaseSort.DateToken,
			SortDescending: CaseSort.Descending(request.Dir)
		);

	private static IReadOnlyCollection<CaseAssignedTo>? AssignedTo(string[]? values) =>
		Values(values)?.Select(value => value switch
		{
			"self" => CaseAssignedTo.Self,
			"others" => CaseAssignedTo.Others,
			"nobody" => CaseAssignedTo.Nobody,
			_ => throw new BadHttpRequestException("'assignedTo' must be one of self, others, nobody."),
		}).ToList();

	/// <summary>
	/// Why the request's <c>sort</c> or <c>dir</c> cannot be served, or
	/// <c>null</c> when both are blank or accepted values.
	/// </summary>
	public static string? SortError(CaseListRequest request)
	{
		if (!CaseSort.IsValidToken(request.Sort))
		{
			return $"'sort' must be one of {Quoted(CaseSort.Tokens)}.";
		}
		if (!CaseSort.IsValidDirection(request.Dir))
		{
			return $"'dir' must be one of {Quoted(CaseSort.Directions)}.";
		}
		return null;
	}

	private static string Quoted(IEnumerable<string> values) =>
		string.Join(", ", values.Select(v => $"'{v}'"));

	private static IReadOnlyCollection<string>? Values(string[]? values)
	{
		var trimmed = (values ?? [])
			.Where(v => !string.IsNullOrWhiteSpace(v))
			.Select(v => v.Trim())
			.Distinct(StringComparer.Ordinal)
			.ToList();

		return trimmed.Count == 0 ? null : trimmed;
	}

	private static string? Value(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
