using System.ComponentModel;
using Microsoft.AspNetCore.Mvc;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The filters, ordering and page a caseworker asks for when listing the
/// cases of their nation, as given in the query string of <c>GET /cases</c>.
/// </summary>
internal sealed class CaseListRequest
{
	[FromQuery(Name = "caseType")]
	[Description("Only cases of this case type. Repeat to match any of several.")]
	public string[]? CaseType { get; init; }

	[FromQuery(Name = "stateId")]
	[Description("Only cases in this state, one of the case type's main or reopen states, such as `REOPENED`. Repeat to match any of several.")]
	public string[]? StateId { get; init; }

	[FromQuery(Name = "search")]
	[Description("Only cases whose id starts with this text, ignoring case.")]
	public string? Search { get; init; }

	[FromQuery(Name = "assignedTo")]
	[Description(
		"Only cases assigned to the caller (`self`), to someone else (`others`) or to no one (`nobody`). "
			+ "Repeat to match any of several."
	)]
	public string[]? AssignedTo { get; init; }

	[FromQuery(Name = "orgId")]
	[Description("Only cases of this organisation.")]
	public string? OrgId { get; init; }

	[FromQuery(Name = "producerType")]
	[Description(
		"Only cases of this producer type, such as `DIRECT_PRODUCER`. Repeat to match any of several."
	)]
	public string[]? ProducerType { get; init; }

	[FromQuery(Name = "isTerminal")]
	[Description("`true` for only concluded cases, `false` for only open ones.")]
	public bool? IsTerminal { get; init; }

	[FromQuery(Name = "sort")]
	[Description(
		"How to order the cases: `name` by organisation name, `date` by when they were submitted, `status` by their case type's states in the order the case type declares them with the reopen states after the main states, `assignee` by the assigned caseworker's name. Name and assignee ignore case and put cases without one last. Except under `date`, cases that tie are listed oldest submitted first, or newest first with `isTerminal=true`, whatever `dir` is; `assignee` first breaks ties by the name of who closed the case, in the direction of `dir`, with cases that have none last. Any other value is rejected with 400. Without it, newest submitted first."
	)]
	public string? Sort { get; init; }

	[FromQuery(Name = "dir")]
	[Description(
		"`asc` or `desc`, the direction of `sort`. Any other value is rejected with 400. Defaults to `desc` for `date` and `asc` for the others."
	)]
	public string? Dir { get; init; }

	[FromQuery(Name = "page")]
	[Description("Page number, from 1 to 1000. Defaults to 1.")]
	public int? Page { get; init; }

	[FromQuery(Name = "pageSize")]
	[Description("Cases per page, up to 100. Defaults to 20.")]
	public int? PageSize { get; init; }
}
