using MongoDB.Bson;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// Validates the source system fields of a <see cref="CaseIntakeRequest"/>
/// and turns them into a <see cref="CaseIntake"/>.
/// </summary>
internal static class CaseIntakeBinding
{
	/// <summary>
	/// Returns <c>null</c> and sets <paramref name="intake"/> when the request
	/// is valid; otherwise returns a message describing the first problem.
	/// </summary>
	public static string? TryRead(CaseIntakeRequest request, out CaseIntake? intake)
	{
		intake = null;

		if (RequireValue(request.SourceSystemId, "sourceSystemId") is { } error)
		{
			return error;
		}

		if (request.CompletionEvent is null)
		{
			return "'completionEvent' is required.";
		}

		if (RequireValue(request.CompletionEvent.EventType, "completionEvent.eventType") is { } eventTypeError)
		{
			return eventTypeError;
		}

		if (request.CompletionEvent.Payload.ValueKind is not (System.Text.Json.JsonValueKind.Object))
		{
			return "'completionEvent.payload' must be a JSON object.";
		}

		BsonDocument payloadTemplate;
		try
		{
			payloadTemplate = BsonDocument.Parse(request.CompletionEvent.Payload.GetRawText());
		}
		catch (Exception)
		{
			return "'completionEvent.payload' must be a JSON object.";
		}

		if (RequireValue(request.Nation, "nation") is { } nationError)
		{
			return nationError;
		}
		if (!CaseNations.All.Contains(request.Nation.Trim()))
		{
			return $"'nation' must be one of {string.Join(", ", CaseNations.All)}.";
		}
		if (RequireValue(request.OrgId, "orgId") is { } orgIdError)
		{
			return orgIdError;
		}

		var displayData = new Dictionary<string, CaseDisplayField>(StringComparer.Ordinal);
		foreach (var (name, field) in request.DisplayData ?? new Dictionary<string, CaseDisplayField>())
		{
			if (field?.Value is null || field.Type is null || !CaseDisplayField.Types.Contains(field.Type))
			{
				return $"'displayData.{name}' must be {{ \"value\": string, \"type\": "
					+ $"one of {string.Join(", ", CaseDisplayField.Types)} }}.";
			}
			displayData[name] = field;
		}

		if (request.InitialState is not null && RequireValue(request.InitialState, "initialState") is { } initialStateError)
		{
			return initialStateError;
		}

		var closedById = request.ClosedById;
		var closedByName = request.ClosedByName;
		if ((NormaliseOptional(ref closedById, "closedById", CaseService.MaxAssigneeIdLength)
			?? NormaliseOptional(ref closedByName, "closedByName", CaseService.MaxActorNameLength)) is { } closedByError)
		{
			return closedByError;
		}

		intake = new CaseIntake(
			request.SourceSystemId.Trim(),
			new CompletionEventSpec
			{
				EventType = request.CompletionEvent.EventType.Trim(),
				PayloadTemplate = payloadTemplate,
			},
			request.Nation.Trim(),
			request.OrgId.Trim(),
			request.ProducerType,
			displayData,
			request.InitialState?.Trim(),
			request.CreatedAt is { } createdAt ? AsUtc(createdAt) : null,
			closedById,
			closedByName,
			request.ClosedAt is { } closedAt ? AsUtc(closedAt) : null
		);
		return null;
	}

	// Trims an optional field, counts a blank one as missing and checks its length.
	internal static string? NormaliseOptional(ref string? value, string name, int maxLength)
	{
		value = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
		return value?.Length > maxLength ? $"'{name}' must be {maxLength} characters or fewer." : null;
	}

	internal static string? RequireValue(string? value, string name) =>
		string.IsNullOrWhiteSpace(value) ? $"'{name}' is required and must be a non-empty string." : null;

	internal static DateTime AsUtc(DateTime value) =>
		value.Kind == DateTimeKind.Unspecified
			? DateTime.SpecifyKind(value, DateTimeKind.Utc)
			: value.ToUniversalTime();
}
