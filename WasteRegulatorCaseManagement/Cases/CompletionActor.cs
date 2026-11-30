namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// The caseworker who concluded a case, as rendered into the completion
/// event's <c>actor.*</c> placeholders. The id comes from the caller's
/// identity; the name and email come from the action request body.
/// </summary>
internal sealed record CompletionActor(string? Id, string? Name, string? Email);
