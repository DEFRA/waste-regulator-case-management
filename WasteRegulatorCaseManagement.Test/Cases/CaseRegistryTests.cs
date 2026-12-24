using AwesomeAssertions.Execution;
using MongoDB.Bson;
using WasteRegulatorCaseManagement.Cases;

namespace WasteRegulatorCaseManagement.Test.Cases;

public class CaseRegistryTests
{
	[Fact]
	public void Find_returns_registered_type_by_id()
	{
		var typeA = TestCaseType.Create("alpha", "Alpha");
		var typeB = TestCaseType.Create("beta", "Beta");

		var registry = new CaseRegistry([typeA, typeB]);

		using var scope = new AssertionScope();
		registry.Find("alpha").Should().BeSameAs(typeA);
		registry.Find("beta").Should().BeSameAs(typeB);
	}

	[Fact]
	public void Find_is_case_insensitive_on_type_id()
	{
		var typeA = TestCaseType.Create("Alpha", "Alpha");

		var registry = new CaseRegistry([typeA]);

		registry.Find("ALPHA").Should().BeSameAs(typeA);
	}

	[Fact]
	public void Find_returns_null_when_type_is_not_registered()
	{
		var registry = new CaseRegistry([TestCaseType.Create("alpha", "Alpha")]);

		registry.Find("missing").Should().BeNull();
	}

	[Fact]
	public void Types_lists_every_registered_type()
	{
		var typeA = TestCaseType.Create("alpha", "Alpha");
		var typeB = TestCaseType.Create("beta", "Beta");

		var registry = new CaseRegistry([typeA, typeB]);

		using var scope = new AssertionScope();
		registry.Types.Should().HaveCount(2);
		registry.Types.Should().Contain(typeA);
		registry.Types.Should().Contain(typeB);
	}

	[Fact]
	public void Load_replaces_every_registered_type()
	{
		// Arrange
		var registry = new CaseRegistry([TestCaseType.Create("alpha", "Alpha")]);
		var beta = TestCaseType.Create("beta", "Beta");

		// Act
		registry.Load([beta]);

		// Assert
		registry.Types.Should().ContainSingle().Which.Should().BeSameAs(beta);
	}

	[Fact]
	public void Load_throws_when_the_initial_state_is_not_declared()
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Create(
			"alpha",
			"Alpha",
			initialState: new CaseState("submitted", "Submitted"),
			states: [new CaseState("accepted", "Accepted", IsTerminal: true)]);

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*undeclared state 'submitted'*");
	}

	[Fact]
	public void Load_throws_when_a_transition_moves_to_an_undeclared_state()
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Create(
			"alpha",
			"Alpha",
			transitions: [new CaseTransition("accept", "Accept", "submitted", "accepted")]);

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*action 'accept'*");
	}

	[Fact]
	public void Load_accepts_a_type_with_a_reopen_workflow()
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var reopenable = TestCaseType.Reopenable();

		// Act
		registry.Load([reopenable]);

		// Assert
		registry.Find("reopenable").Should().BeSameAs(reopenable);
	}

	[Fact]
	public void Load_throws_when_a_reopen_from_state_is_not_declared()
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(reopen: TestCaseType.ReopenWorkflow(fromStateIds: ["approved"]));

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*reopened from undeclared state 'approved'*");
	}

	[Fact]
	public void Load_throws_when_a_reopen_from_state_is_open()
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(reopen: TestCaseType.ReopenWorkflow(fromStateIds: ["submitted"]));

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*reopened from open state 'submitted'*");
	}

	[Fact]
	public void Load_throws_when_the_reopened_state_is_not_a_reopen_state()
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(reopen: TestCaseType.ReopenWorkflow(reopenedStateId: "submitted"));

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*reopens into 'submitted', which is not one of its reopen states*");
	}

	[Fact]
	public void Load_throws_when_the_reopened_state_is_closed()
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(reopen: TestCaseType.ReopenWorkflow(reopenedStateId: "closed-no-change"));

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*reopens into closed state 'closed-no-change'*");
	}

	[Theory]
	[InlineData("reopened", "approved")]
	[InlineData("submitted", "cancelled-after-reopen")]
	[InlineData("reopened", "accepted")]
	public void Load_throws_when_a_reopen_transition_leaves_the_reopen_states(string fromStateId, string toStateId)
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(reopen: TestCaseType.ReopenWorkflow(
			transitions: [new CaseTransition("cancel", "Cancel", fromStateId, toStateId)]));

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*reopen action 'cancel' moves between states that are not its reopen states*");
	}

	[Fact]
	public void Load_throws_when_a_reopen_state_repeats_a_state_id()
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(reopen: TestCaseType.ReopenWorkflow(
			states:
			[
				new CaseState("reopened", "Reopened"),
				new CaseState("cancelled-after-reopen", "Cancelled", IsTerminal: true),
				new CaseState("closed-no-change", "Closed with no change", IsTerminal: true),
				new CaseState("CANCELLED", "Cancelled", IsTerminal: true),
			]));

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*declares state 'CANCELLED' more than once*");
	}

	[Theory]
	[InlineData("fromStateIds")]
	[InlineData("states")]
	[InlineData("transitions")]
	public void Load_throws_when_the_reopen_workflow_leaves_out_a_list(string missing)
	{
		// Arrange
		var registry = new CaseRegistry([]);
		var complete = TestCaseType.ReopenWorkflow();
		var reopen = new CaseReopenWorkflow(
			missing == "fromStateIds" ? null! : complete.FromStateIds,
			complete.ReopenedStateId,
			missing == "states" ? null! : complete.States,
			missing == "transitions" ? null! : complete.Transitions);
		var invalid = TestCaseType.Reopenable(reopen: reopen);

		// Act
		var load = () => registry.Load([invalid]);

		// Assert
		load.Should().Throw<InvalidCaseModuleConfigException>().WithMessage("*reopen workflow without 'fromStateIds', 'states' or 'transitions'*");
	}

	[Fact]
	public void Load_accepts_a_type_with_a_source_system_workflow()
	{
		var registry = new CaseRegistry([]);
		var type = TestCaseType.Reopenable(sourceSystem: TestCaseType.SourceSystemWorkflow());

		registry.Load([type]);

		registry.Find("reopenable").Should().BeSameAs(type);
	}

	[Theory]
	[InlineData("approved", "accepted", "approved")]
	[InlineData("submitted", "approved", "approved")]
	public void Load_throws_when_a_source_system_move_uses_an_undeclared_state(
		string fromStateId, string toStateId, string undeclared)
	{
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(sourceSystem: TestCaseType.SourceSystemWorkflow(
			moves: [new CaseSourceSystemMove("accepted", [fromStateId], toStateId)]));

		var load = () => registry.Load([invalid]);

		load.Should().Throw<InvalidCaseModuleConfigException>()
			.WithMessage($"*submission state 'accepted' uses undeclared state '{undeclared}'*");
	}

	[Theory]
	[InlineData("no-such-state")]
	[InlineData("Accepted")]
	public void Load_throws_when_a_source_system_move_is_for_a_state_the_type_does_not_declare(string submissionState)
	{
		var invalid = TestCaseType.Reopenable(sourceSystem: TestCaseType.SourceSystemWorkflow(
			moves: [new CaseSourceSystemMove(submissionState, ["submitted"], "accepted")]));

		var act = () => new CaseRegistry([invalid]);

		act.Should().Throw<InvalidCaseModuleConfigException>()
			.WithMessage($"*has a source system move for undeclared submission state '{submissionState}'*");
	}

	[Fact]
	public void Load_throws_when_a_submission_state_has_two_moves_from_one_state()
	{
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(sourceSystem: TestCaseType.SourceSystemWorkflow(
			moves:
			[
				new CaseSourceSystemMove("cancelled", ["submitted"], "cancelled"),
				new CaseSourceSystemMove("cancelled", ["accepted", "SUBMITTED"], "cancelled-after-reopen"),
			]));

		var load = () => registry.Load([invalid]);

		load.Should().Throw<InvalidCaseModuleConfigException>()
			.WithMessage("*submission state 'cancelled' has more than one move from state 'SUBMITTED'*");
	}

	[Theory]
	[InlineData("ACCEPTED")]
	[InlineData("REOPENED")]
	public void Load_throws_when_a_source_system_state_repeats_a_state_id(string repeated)
	{
		var registry = new CaseRegistry([]);
		var invalid = TestCaseType.Reopenable(sourceSystem: TestCaseType.SourceSystemWorkflow(
			states: [new CaseState(repeated, "Repeated", IsTerminal: true)], moves: []));

		var load = () => registry.Load([invalid]);

		load.Should().Throw<InvalidCaseModuleConfigException>()
			.WithMessage($"*declares state '{repeated}' more than once*");
	}

	[Theory]
	[InlineData("states")]
	[InlineData("moves")]
	[InlineData("submissionState")]
	[InlineData("fromStateIds")]
	[InlineData("toStateId")]
	public void Load_throws_when_the_source_system_workflow_leaves_out_a_field(string missing)
	{
		var registry = new CaseRegistry([]);
		var move = new CaseSourceSystemMove(
			missing == "submissionState" ? null! : "accepted",
			missing == "fromStateIds" ? null! : ["submitted"],
			missing == "toStateId" ? null! : "accepted");
		var invalid = TestCaseType.Reopenable(sourceSystem: new CaseSourceSystemWorkflow(
			missing == "states" ? null! : [],
			missing == "moves" ? null! : [move]));

		var load = () => registry.Load([invalid]);

		load.Should().Throw<InvalidCaseModuleConfigException>()
			.WithMessage("*source system workflow without 'states' or 'moves', or a move without 'submissionState', 'fromStateIds' or 'toStateId'*");
	}
}
