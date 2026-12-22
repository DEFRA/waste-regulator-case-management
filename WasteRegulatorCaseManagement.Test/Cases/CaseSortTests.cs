using WasteRegulatorCaseManagement.Cases;
using AwesomeAssertions.Execution;
using MongoDB.Bson;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// RA-324: unit coverage for <see cref="CaseSort"/>, the pure helper that
/// turns the <c>?sort=</c> / <c>?dir=</c> params into aggregation stages. The
/// tricky expression (status workflow ranking) is asserted here without a
/// database.
/// </summary>
public class CaseSortTests
{
	private static readonly IReadOnlyDictionary<string, int> s_rank =
		new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
		{
			["submitted"] = 0,
			["duly-made"] = 1,
			["approved"] = 2
		};

	private static CaseRegistry Registry(params CaseModuleConfig[] types) =>
		new CaseRegistry(types);

	// ─────────────────────────────── StatusRank ──────────────────────────────

	[Fact]
	public void StatusRank_ranks_states_in_declaration_order()
	{
		var registry = Registry(TestCaseType.Create("t1", "T1", states: new[]
		{
			new CaseState("submitted", "Submitted"),
			new CaseState("duly-made", "Duly made"),
			new CaseState("approved", "Approved", IsTerminal: true)
		}));

		var rank = CaseSort.StatusRank(registry);

		using var scope = new AssertionScope();
		rank["submitted"].Should().Be(0);
		rank["duly-made"].Should().Be(1);
		rank["approved"].Should().Be(2);
	}

	[Fact]
	public void StatusRank_ranks_reopen_states_after_the_main_states_in_declaration_order()
	{
		var registry = Registry(TestCaseType.Reopenable());

		var rank = CaseSort.StatusRank(registry);

		rank.OrderBy(kv => kv.Value).Select(kv => kv.Key).Should().Equal(
			"submitted", "accepted", "cancelled", "reopened", "cancelled-after-reopen", "closed-no-change");
	}

	[Fact]
	public void StatusRank_is_case_insensitive()
	{
		var registry = Registry(TestCaseType.Create("t1", "T1", states: new[]
		{
			new CaseState("submitted", "Submitted")
		}));

		var rank = CaseSort.StatusRank(registry);

		rank["SUBMITTED"].Should().Be(0);
	}

	[Fact]
	public void StatusRank_first_declaration_wins_across_types()
	{
		var registry = Registry(
			TestCaseType.Create("t1", "T1", states: new[]
			{
				new CaseState("submitted", "Submitted"),
				new CaseState("shared", "Shared")
			}),
			TestCaseType.Create("t2", "T2", initialState: new CaseState("shared", "Shared"), states: new[]
			{
				new CaseState("shared", "Shared"),
				new CaseState("other", "Other")
			}));

		var rank = CaseSort.StatusRank(registry);

		// 'shared' keeps the rank from its first (t1) appearance, and 'other'
		// continues the global counter rather than resetting per type.
		using var scope = new AssertionScope();
		rank["shared"].Should().Be(1);
		rank["other"].Should().Be(2);
	}

	[Fact]
	public void StatusRank_takes_shared_states_from_case_types_in_case_type_order()
	{
		var cancelled = new CaseState("cancelled", "Cancelled", IsTerminal: true);
		var registry = Registry(
			TestCaseType.Create("t2", "T2", initialState: cancelled, states: new[] { cancelled }),
			TestCaseType.Create("t1", "T1", states: new[]
			{
				new CaseState("submitted", "Submitted"),
				new CaseState("accepted", "Accepted", IsTerminal: true),
				cancelled
			}));

		var rank = CaseSort.StatusRank(registry);

		using var scope = new AssertionScope();
		rank["submitted"].Should().Be(0);
		rank["accepted"].Should().Be(1);
		rank["cancelled"].Should().Be(2);
	}

	[Fact]
	public void StatusRank_throws_on_null_registry()
	{
		var act = () => CaseSort.StatusRank(null!);
		act.Should().ThrowExactly<ArgumentNullException>();
	}

	// ─────────────────────────────── BuildStages ─────────────────────────────

	[Theory]
	[InlineData(null)]
	[InlineData("")]
	[InlineData("   ")]
	[InlineData("submittedAt")]
	[InlineData("nonsense")]
	public void BuildStages_returns_null_for_default_or_unknown_sort(string? token)
	{
		CaseSort.BuildStages(token, descendingOverride: null, s_rank).Should().BeNull();
	}

	[Fact]
	public void BuildStages_dateSubmitted_defaults_to_descending()
	{
		var stages = CaseSort.BuildStages("dateSubmitted", descendingOverride: null, s_rank);

		Assert.NotNull(stages);
		using var scope = new AssertionScope();
		Assert.NotNull(stages.Value.AddFields);
		stages.Value.AddFields.Contains(CaseSort.DateSubmittedSortField).Should().BeTrue();
		stages.Value.Sort[CaseSort.DateSubmittedSortField].AsInt32.Should().Be(-1);
	}

	[Fact]
	public void BuildStages_dateSubmitted_ascending_honours_dir()
	{
		var stages = CaseSort.BuildStages("dateSubmitted", descendingOverride: false, s_rank);

		Assert.NotNull(stages);
		stages.Value.Sort[CaseSort.DateSubmittedSortField].AsInt32.Should().Be(1);
	}

	[Fact]
	public void BuildStages_dateSubmitted_parses_display_date_with_submittedAt_fallback()
	{
		var stages = CaseSort.BuildStages("dateSubmitted", descendingOverride: null, s_rank);

		Assert.NotNull(stages);
		var convert = stages.Value.AddFields![CaseSort.DateSubmittedSortField]["$convert"].AsBsonDocument;
		using var scope = new AssertionScope();
		convert["input"].AsString.Should().Be("$displayData.dateSubmitted.value");
		convert["to"].AsString.Should().Be("date");
		convert["onError"].AsString.Should().Be("$submittedAt");
		convert["onNull"].AsString.Should().Be("$submittedAt");
	}

	[Theory]
	[InlineData("Status", CaseSort.RankField)]
	[InlineData("dateSubmitted", CaseSort.DateSubmittedSortField)]
	public void BuildStages_normalises_token_casing_and_whitespace(string token, string expectedComputedField)
	{
		// Trimmed + lower-cased before matching, and — crucially — resolves to
		// the INTENDED column: assert an identifying computed field of that
		// column's $addFields stage, not merely that some stage came back.
		var stages = CaseSort.BuildStages(token, descendingOverride: null, s_rank);

		Assert.NotNull(stages);
		Assert.NotNull(stages.Value.AddFields);
		stages.Value.AddFields.Contains(expectedComputedField).Should().BeTrue(
			$"Token '{token}' should resolve to the stage adding '{expectedComputedField}'.");
	}

	[Fact]
	public void BuildStages_throws_on_null_status_rank()
	{
		var act = () => CaseSort.BuildStages("status", descendingOverride: null, null!);
		act.Should().ThrowExactly<ArgumentNullException>();
	}

	[Fact]
	public void BuildStages_status_builds_switch_branches_in_rank_order()
	{
		var stages = CaseSort.BuildStages("status", descendingOverride: null, s_rank);

		Assert.NotNull(stages);
		var (addFields, sort) = stages.Value;
		Assert.NotNull(addFields);
		var switchDoc = addFields[CaseSort.RankField]["$switch"].AsBsonDocument;
		var branches = switchDoc["branches"].AsBsonArray;
		branches.Count.Should().Be(3);
		using var scope = new AssertionScope();
		// Branches ordered by ascending rank: submitted(0), duly-made(1), approved(2).
		branches[0]["case"]["$eq"][0].AsString.Should().Be("$stateId");
		branches[0]["case"]["$eq"][1].AsString.Should().Be("submitted");
		branches[0]["then"].AsInt32.Should().Be(0);
		branches[1]["case"]["$eq"][1].AsString.Should().Be("duly-made");
		branches[2]["then"].AsInt32.Should().Be(2);
		// Unknown states fall to the far end.
		switchDoc["default"].AsInt32.Should().Be(int.MaxValue);
		sort[CaseSort.RankField].AsInt32.Should().Be(1);
	}

	[Fact]
	public void BuildStages_status_descending_flips_rank_direction()
	{
		var stages = CaseSort.BuildStages("status", descendingOverride: true, s_rank);

		Assert.NotNull(stages);
		var (_, sort) = stages.Value;
		sort[CaseSort.RankField].AsInt32.Should().Be(-1);
	}

}
