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

	[Theory]
	[InlineData("Status", CaseSort.RankField)]
	[InlineData(" NAME ", CaseSort.TextKeyField)]
	[InlineData("Assignee", CaseSort.TextKeyField)]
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
		// Workflow order, then the oldest-submitted tiebreak.
		sort.Should().Equal(new BsonDocument
		{
			{ CaseSort.RankField, 1 },
			{ "submittedAt", 1 },
			{ "_id", 1 }
		});
	}

	[Fact]
	public void BuildStages_status_descending_flips_only_the_rank()
	{
		var stages = CaseSort.BuildStages("status", descendingOverride: true, s_rank);

		var (_, sort) = stages!.Value;
		sort.Should().Equal(new BsonDocument
		{
			{ CaseSort.RankField, -1 },
			{ "submittedAt", 1 },
			{ "_id", 1 }
		});
	}

	[Theory]
	[InlineData("name", null)]
	[InlineData("name", false)]
	[InlineData("name", true)]
	[InlineData("status", null)]
	[InlineData("status", false)]
	[InlineData("status", true)]
	[InlineData("assignee", null)]
	[InlineData("assignee", false)]
	[InlineData("assignee", true)]
	public void BuildStages_breaks_ties_oldest_submitted_first_whatever_the_direction(string token, bool? descendingOverride)
	{
		var stages = CaseSort.BuildStages(token, descendingOverride, s_rank);

		var (_, sort) = stages!.Value;
		// The tiebreak is the last two keys, after the main sort.
		sort.Elements.TakeLast(2).Should().Equal(
			new BsonElement("submittedAt", 1),
			new BsonElement("_id", 1));
	}

	[Theory]
	[InlineData("name", false)]
	[InlineData("name", true)]
	[InlineData("status", false)]
	[InlineData("status", true)]
	[InlineData("assignee", false)]
	[InlineData("assignee", true)]
	public void BuildStages_newest_ties_first_flips_only_the_submitted_tiebreak(string token, bool descending)
	{
		var oldestFirst = CaseSort.BuildStages(token, descending, s_rank)!.Value;

		var newestFirst = CaseSort.BuildStages(token, descending, s_rank, newestTiesFirst: true)!.Value;

		using var scope = new AssertionScope();
		newestFirst.AddFields.Should().Equal(oldestFirst.AddFields);
		newestFirst.Sort.Should().Equal(new BsonDocument(oldestFirst.Sort) { ["submittedAt"] = -1 });
	}

	[Theory]
	[InlineData(null)]
	[InlineData(false)]
	[InlineData(true)]
	public void BuildStages_newest_ties_first_leaves_the_date_sort_alone(bool? descendingOverride)
	{
		var stages = CaseSort.BuildStages("date", descendingOverride, s_rank, newestTiesFirst: true);

		stages.Should().Be(CaseSort.BuildStages("date", descendingOverride, s_rank));
	}

	private static BsonDocument TextKeyFields(string keyPath, string path, string keyField, string missingField)
	{
		var key = new BsonDocument("$ifNull", new BsonArray
		{
			"$" + keyPath,
			new BsonDocument("$toLower", "$" + path)
		});
		return new BsonDocument
		{
			{
				missingField,
				new BsonDocument("$cond", new BsonArray
				{
					new BsonDocument("$eq", new BsonArray { key, "" }),
					1,
					0
				})
			},
			{ keyField, key }
		};
	}

	[Fact]
	public void BuildStages_name_flags_missing_values_and_prefers_the_stored_key()
	{
		var stages = CaseSort.BuildStages("name", descendingOverride: null, s_rank);

		var (addFields, sort) = stages!.Value;
		using var scope = new AssertionScope();
		addFields.Should().Equal(TextKeyFields(
			CaseSort.OrganisationNameKeyPath, CaseSort.OrganisationNamePath, CaseSort.TextKeyField, CaseSort.MissingField));
		// Missing values sort last whatever the direction, then A to Z, then
		// the oldest-submitted tiebreak.
		sort.Should().Equal(new BsonDocument
		{
			{ CaseSort.MissingField, 1 },
			{ CaseSort.TextKeyField, 1 },
			{ "submittedAt", 1 },
			{ "_id", 1 }
		});
	}

	[Theory]
	[InlineData(null, 1)]
	[InlineData(false, 1)]
	[InlineData(true, -1)]
	public void BuildStages_assignee_breaks_ties_by_closed_by_name_in_the_same_direction(
		bool? descendingOverride, int expectedDirection)
	{
		var stages = CaseSort.BuildStages("assignee", descendingOverride, s_rank);

		var (addFields, sort) = stages!.Value;
		using var scope = new AssertionScope();
		addFields.Should().Equal(
			TextKeyFields(CaseSort.AssigneeNameKeyPath, CaseSort.AssigneeNamePath, CaseSort.TextKeyField, CaseSort.MissingField)
				.AddRange(TextKeyFields(
					CaseSort.ClosedByNameKeyPath, CaseSort.ClosedByNamePath, CaseSort.TieKeyField, CaseSort.TieMissingField)));
		sort.Should().Equal(new BsonDocument
		{
			{ CaseSort.MissingField, 1 },
			{ CaseSort.TextKeyField, expectedDirection },
			{ CaseSort.TieMissingField, 1 },
			{ CaseSort.TieKeyField, expectedDirection },
			{ "submittedAt", 1 },
			{ "_id", 1 }
		});
	}

	[Fact]
	public void BuildStages_text_sort_descending_flips_only_the_key()
	{
		var stages = CaseSort.BuildStages("name", descendingOverride: true, s_rank);

		var (_, sort) = stages!.Value;
		sort.Should().Equal(new BsonDocument
		{
			{ CaseSort.MissingField, 1 },
			{ CaseSort.TextKeyField, -1 },
			{ "submittedAt", 1 },
			{ "_id", 1 }
		});
	}

	[Theory]
	[InlineData(null, -1)]
	[InlineData(true, -1)]
	[InlineData(false, 1)]
	public void BuildStages_date_sorts_on_submitted_at_newest_first_by_default(bool? descendingOverride, int expectedDirection)
	{
		var stages = CaseSort.BuildStages("date", descendingOverride, s_rank);

		var (addFields, sort) = stages!.Value;
		using var scope = new AssertionScope();
		addFields.Should().BeNull();
		sort.Should().Equal(new BsonDocument
		{
			{ "submittedAt", expectedDirection },
			{ "_id", 1 }
		});
	}

	[Fact]
	public void ComputedFields_lists_every_field_a_sort_adds()
	{
		var added = CaseSort.Tokens
			.Select(token => CaseSort.BuildStages(token, descendingOverride: null, s_rank)!.Value.AddFields)
			.OfType<BsonDocument>()
			.SelectMany(addFields => addFields.Names)
			.Distinct();

		CaseSort.ComputedFields.Should().BeEquivalentTo(added);
	}

	[Theory]
	[InlineData(null, true)]
	[InlineData("", true)]
	[InlineData("   ", true)]
	[InlineData("name", true)]
	[InlineData(" DATE ", true)]
	[InlineData("Status", true)]
	[InlineData("assignee", true)]
	[InlineData("submitted", false)]
	[InlineData("submittedAt", false)]
	[InlineData("dateSubmitted", false)]
	[InlineData("nonsense", false)]
	public void IsValidToken_accepts_only_blank_or_a_known_sort(string? token, bool expected)
	{
		CaseSort.IsValidToken(token).Should().Be(expected);
	}

	[Theory]
	[InlineData(null, true)]
	[InlineData("  ", true)]
	[InlineData("asc", true)]
	[InlineData(" DESC ", true)]
	[InlineData("ascending", false)]
	[InlineData("descending", false)]
	[InlineData("sideways", false)]
	public void IsValidDirection_accepts_only_blank_asc_or_desc(string? dir, bool expected)
	{
		CaseSort.IsValidDirection(dir).Should().Be(expected);
	}
}
