using System.ComponentModel;
using Microsoft.AspNetCore.Mvc;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The filters and page a caseworker asks for when searching cases by
/// organisation name or organisation ID, as given in the query string of
/// <c>GET /cases/search</c>.
/// </summary>
internal sealed class CaseSearchRequest
{
	[FromQuery(Name = "search")]
	[Description(
		"Organisation name or organisation ID. Matched partially and ignoring case. Required."
	)]
	public string? Search { get; init; }

	[FromQuery(Name = "caseType")]
	[Description("Only cases of this case type. Repeat to match any of several.")]
	public string[]? CaseType { get; init; }

	[FromQuery(Name = "producerType")]
	[Description(
		"Only cases of this producer type, such as `DIRECT_PRODUCER`. Repeat to match any of several."
	)]
	public string[]? ProducerType { get; init; }

	[FromQuery(Name = "relevantYear")]
	[Description(
		"Only cases whose obligation year is this year. The year is taken from the request, not a fixed value."
	)]
	public int? RelevantYear { get; init; }

	[FromQuery(Name = "sort")]
	[Description(
		"`date` orders by when the cases were submitted. It is the only order search supports, and the default."
	)]
	public string? Sort { get; init; }

	[FromQuery(Name = "dir")]
	[Description("`asc` or `desc`, the direction of `sort`. Defaults to `desc`, newest submitted first.")]
	public string? Dir { get; init; }

	[FromQuery(Name = "page")]
	[Description("Page number, from 1 to 1000. Defaults to 1.")]
	public int? Page { get; init; }

	[FromQuery(Name = "pageSize")]
	[Description("Cases per page, up to 100. Defaults to 20.")]
	public int? PageSize { get; init; }
}
