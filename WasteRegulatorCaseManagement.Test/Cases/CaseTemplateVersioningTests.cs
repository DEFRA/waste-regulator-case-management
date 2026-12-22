using System.Security.Claims;
using AwesomeAssertions.Execution;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Test.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NUlid;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Behaviour for template versioning and snapshot capture: the engine must
/// reason about a case against the snapshot stored on it (not the live
/// type) so that historical cases keep rendering as they did at the time
/// they were assessed, even after the live module's templates change.
/// </summary>
public class CaseTemplateVersioningTests
{
	private const string CaseType = "test-type";
	private static readonly DateTime Now = new(2026, 4, 27, 10, 0, 0, DateTimeKind.Utc);

	private readonly ICasePersistence _persistence = Substitute.For<ICasePersistence>();

	private static ClaimsPrincipal User() => TestCaseworkerClaims.Principal();

	[Fact]
	public void Capture_freezes_states_and_transitions()
	{
		var type = VersionedType(
			templateVersion: "v3",
			states:
			[
				new CaseState("submitted", "Submitted"),
				new CaseState("approved", "Approved", IsTerminal: true)
			],
			transitions: [new CaseTransition("approve", "Approve", "submitted", "approved")]);

		var snapshot = CaseTemplateSnapshot.Capture(type);

		using var scope = new AssertionScope();
		snapshot.TemplateVersion.Should().Be("v3");
		snapshot.States.Should().HaveCount(2);
		snapshot.Transitions.Should().ContainSingle();
	}

	[Fact]
	public void Project_uses_stored_snapshot_in_preference_to_live_type()
	{
		// The case was assessed against v1 (one task: "check"). The live
		// type has since been bumped to v2 and renamed the task to "review".
		var snapshot = CaseTemplateSnapshot.Capture(VersionedType(
			templateVersion: "v1",
			states: [new CaseState("submitted", "Submitted")],
			transitions: []));

		var liveType = VersionedType(
			templateVersion: "v2",
			states: [new CaseState("submitted", "Submitted")],
			transitions: []);

		var caseRecord = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = CaseType,
			StateId = "submitted",
			SubmittedAt = Now,
			LastModifiedAt = Now,
			TemplateSnapshot = snapshot,
			TemplateVersion = snapshot.TemplateVersion
		};

		var projection = BuildService(liveType).Project(caseRecord);

		projection.TemplateVersion.Should().Be("v1");
	}

	[Fact]
	public async Task ApplyAction_uses_snapshot_so_actions_removed_from_live_type_still_apply()
	{
		// Snapshot keeps an "approve" transition that the live type has dropped.
		var snapshot = CaseTemplateSnapshot.Capture(VersionedType(
			templateVersion: "v1",
			states:
			[
				new CaseState("submitted", "Submitted"),
				new CaseState("approved", "Approved", IsTerminal: true)
			],
			transitions: [new CaseTransition("approve", "Approve", "submitted", "approved")]));

		var liveType = VersionedType(
			templateVersion: "v2",
			states: [new CaseState("submitted", "Submitted")],
			transitions: []);

		var caseRecord = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			Id = Ulid.NewUlid().ToString(),
			CaseType = CaseType,
			StateId = "submitted",
			SubmittedAt = Now,
			LastModifiedAt = Now,
			TemplateSnapshot = snapshot,
			TemplateVersion = snapshot.TemplateVersion,
			AssignedToId = TestCaseworkerClaims.UserId
		};
		_persistence.GetByIdAsync(caseRecord.Id, Arg.Any<CancellationToken>()).Returns(caseRecord);

		var result = await BuildService(liveType).ApplyActionAsync(
			caseRecord.Id, "approve", decision: null, actorName: TestCaseworkerClaims.UserName, actorEmail: TestCaseworkerClaims.UserEmail, User(), TestContext.Current.CancellationToken);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue();
		caseRecord.StateId.Should().Be("approved");
	}

	[Fact]
	public void Project_falls_back_to_live_type_when_legacy_item_has_no_snapshot()
	{
		var liveType = VersionedType(
			templateVersion: "v1",
			states: [new CaseState("submitted", "Submitted")],
			transitions: []);

		var legacy = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = CaseType,
			StateId = "submitted",
			SubmittedAt = Now,
			LastModifiedAt = Now
			// No TemplateSnapshot, no TemplateVersion.
		};

		var projection = BuildService(liveType).Project(legacy);

		projection.TemplateVersion.Should().Be("v1");
	}

	[Fact]
	public void Project_returns_unknown_version_when_legacy_item_has_no_module()
	{
		// No live type registered, no snapshot — engine still produces a
		// displayable projection so the audit UI can render the envelope.
		var liveType = VersionedType(
			templateVersion: "v1",
			states: [new CaseState("submitted", "Submitted")],
			transitions: []);
		var registry = new CaseRegistry([liveType]);

		var orphan = new Case
		{
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = "different-type",
			StateId = "anything"
		};

		var projection = new CaseService(registry, _persistence, NullLogger<CaseService>.Instance)
			.Project(orphan);

		using var scope = new AssertionScope();
		projection.TemplateVersion.Should().Be("unknown");
		projection.AvailableActions.Should().BeEmpty();
	}

	[Fact]
	public void Capture_freezes_the_reopen_workflow()
	{
		var type = TestCaseType.Reopenable();

		var snapshot = CaseTemplateSnapshot.Capture(type);

		snapshot.Reopen.Should().BeEquivalentTo(type.Reopen);
	}

	[Fact]
	public void Project_offers_only_the_reopen_actions_to_a_reopened_case()
	{
		var type = TestCaseType.Reopenable();
		var caseRecord = CaseIn("reopened", CaseTemplateSnapshot.Capture(type));

		var projection = BuildService(type).Project(caseRecord);

		projection.AvailableActions.Select(action => action.ActionId).Should().Equal("cancel", "close-no-change");
	}

	[Fact]
	public void Project_offers_no_actions_to_a_case_closed_in_a_reopen_state()
	{
		var type = TestCaseType.Reopenable();
		var caseRecord = CaseIn("cancelled-after-reopen", CaseTemplateSnapshot.Capture(type));

		var projection = BuildService(type).Project(caseRecord);

		projection.AvailableActions.Should().BeEmpty();
	}

	[Fact]
	public void Project_uses_the_live_reopen_workflow_when_the_snapshot_predates_it()
	{
		// The case was created before its type had a reopen workflow.
		var live = TestCaseType.Reopenable();
		var caseRecord = CaseIn("reopened", PreReopenSnapshot());

		var projection = BuildService(live).Project(caseRecord);

		using var scope = new AssertionScope();
		projection.TemplateVersion.Should().Be("v1");
		projection.AvailableActions.Select(action => action.ActionId).Should().Equal("cancel", "close-no-change");
	}

	[Fact]
	public void Project_uses_the_snapshot_reopen_workflow_in_preference_to_the_live_one()
	{
		var snapshot = CaseTemplateSnapshot.Capture(TestCaseType.Reopenable());
		var live = TestCaseType.Reopenable(reopen: TestCaseType.ReopenWorkflow(
			transitions: [new CaseTransition("close-no-change", "Close with no change", "reopened", "closed-no-change")]));
		var caseRecord = CaseIn("reopened", snapshot);

		var projection = BuildService(live).Project(caseRecord);

		projection.AvailableActions.Select(action => action.ActionId).Should().Equal("cancel", "close-no-change");
	}

	[Fact]
	public async Task ApplyAction_closes_a_reopened_case_with_a_pre_reopen_snapshot_in_a_reopen_state()
	{
		var caseRecord = CaseIn("reopened", PreReopenSnapshot(), id: Ulid.NewUlid().ToString());
		caseRecord.AssignedToId = TestCaseworkerClaims.UserId;
		_persistence.GetByIdAsync(caseRecord.Id, Arg.Any<CancellationToken>()).Returns(caseRecord);

		var result = await BuildService(TestCaseType.Reopenable()).ApplyActionAsync(
			caseRecord.Id,
			"close-no-change",
			new Dictionary<string, string> { ["reason"] = "Nothing to change" },
			TestCaseworkerClaims.UserName,
			TestCaseworkerClaims.UserEmail,
			User(),
			TestContext.Current.CancellationToken);

		using var scope = new AssertionScope();
		result.IsSuccess.Should().BeTrue();
		caseRecord.StateId.Should().Be("closed-no-change");
		caseRecord.IsTerminal.Should().BeTrue();
		caseRecord.ClosedById.Should().Be(TestCaseworkerClaims.UserId);
		caseRecord.AssignedToId.Should().BeNull();
		caseRecord.TemplateSnapshot!.Reopen.Should().BeNull();
	}

	private static CaseTemplateSnapshot PreReopenSnapshot() =>
		CaseTemplateSnapshot.Capture(TestCaseType.Create(
			CaseType,
			"Reopenable",
			states: TestCaseType.ReopenableStates,
			transitions: TestCaseType.ReopenableTransitions));

	private static Case CaseIn(string stateId, CaseTemplateSnapshot snapshot, string? id = null) =>
		new()
		{
			Id = id ?? Ulid.NewUlid().ToString(),
			SourceSystemId = Ulid.NewUlid().ToString(),
			CompletionEvent = CaseTestCompletionEvent.DefaultSpec,
			Nation = "ENGLAND",
			OrgId = "test-org",
			CaseType = "reopenable",
			StateId = stateId,
			SubmittedAt = Now,
			LastModifiedAt = Now,
			TemplateSnapshot = snapshot,
			TemplateVersion = snapshot.TemplateVersion
		};

	private CaseService BuildService(CaseModuleConfig type) =>
		new(new CaseRegistry([type]), _persistence, NullLogger<CaseService>.Instance);

	/// <summary>
	/// Test fixture exposing TemplateVersion override so we can register
	/// multiple incompatible template versions side by side.
	/// </summary>
	private static CaseModuleConfig VersionedType(
		string templateVersion,
		IReadOnlyCollection<CaseState> states,
		IReadOnlyCollection<CaseTransition> transitions) =>
		new()
		{
			CaseType = "test-type",
			DisplayName = "Versioned test type",
			TemplateVersion = templateVersion,
			InitialStateId = states.First().Id,
			States = states,
			Transitions = transitions,
		};
}
