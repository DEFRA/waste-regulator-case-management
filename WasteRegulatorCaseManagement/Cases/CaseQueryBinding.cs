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
			SortDescending: SortDescending(request.Dir),
			OrgId: Value(request.OrgId),
			ProducerTypes: Values(request.ProducerType),
			IsTerminal: request.IsTerminal,
			AssignedTo: AssignedTo(request.AssignedTo)
		);

	public static CaseQuery FromSearchRequest(CaseSearchRequest request)
	{
		var sort = Value(request.Sort);
		var sortDescending = SortDescending(request.Dir);
		if (string.IsNullOrEmpty(sort))
		{
			sort = CaseSort.DateSubmittedToken;
			sortDescending ??= true;
		}
		else if (!CaseSort.IsSearchSortToken(sort))
		{
			sort = CaseSort.DateSubmittedToken;
		}

		return new(
			CaseTypes: Values(request.CaseType),
			OrganisationSearch: Value(request.Search),
			RelevantYear: request.RelevantYear,
			Page: request.Page ?? 1,
			PageSize: request.PageSize ?? CaseQuery.DefaultPageSize,
			ProducerTypes: Values(request.ProducerType),
			Sort: sort,
			SortDescending: sortDescending
		);
	}

	private static IReadOnlyCollection<CaseAssignedTo>? AssignedTo(string[]? values) =>
		Values(values)?.Select(value => value switch
		{
			"self" => CaseAssignedTo.Self,
			"others" => CaseAssignedTo.Others,
			"nobody" => CaseAssignedTo.Nobody,
			_ => throw new BadHttpRequestException("'assignedTo' must be one of self, others, nobody."),
		}).ToList();

	/// <summary>
	/// <c>desc</c>/<c>descending</c> → <c>true</c>, <c>asc</c>/<c>ascending</c>
	/// → <c>false</c>, anything else → <c>null</c> so the requested sort column
	/// applies its own natural default direction.
	/// </summary>
	private static bool? SortDescending(string? dir) =>
		dir?.Trim().ToLowerInvariant() switch
		{
			"desc" or "descending" => true,
			"asc" or "ascending" => false,
			_ => null,
		};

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
