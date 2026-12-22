using Microsoft.Extensions.Hosting;
using MongoDB.Driver;
using WasteRegulatorCaseManagement.Utils.Mongo;

namespace WasteRegulatorCaseManagement.Cases;

/// <summary>
/// At startup, stores the sort keys on cases written before the keys existed.
/// Runs in the background because the list can sort a case without them (see
/// <see cref="CaseSort"/>), so a failure is logged and the next start tries
/// again.
/// </summary>
internal sealed class CaseSortKeyBackfill(
	IMongoDbClientFactory clientFactory,
	ILogger<CaseSortKeyBackfill> logger
) : BackgroundService
{
	private const int BatchSize = 500;

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		try
		{
			var updated = await RunAsync(stoppingToken);
			if (updated > 0)
			{
				logger.LogInformation("Stored sort keys on {CaseCount} existing cases", updated);
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException)
		{
			logger.LogError(exception, "Failed to store sort keys on existing cases");
		}
	}

	/// <summary>Stores the missing keys and returns the number of cases updated.</summary>
	internal async Task<long> RunAsync(CancellationToken cancellationToken)
	{
		var cases = clientFactory.GetCollection<Case>("cases");
		var filter = Builders<Case>.Filter;
		var missingKeys = filter.Or(
			filter.Exists(CaseSort.OrganisationNameKeyPath, false),
			filter.Exists(CaseSort.AssigneeNameKeyPath, false),
			filter.Exists(CaseSort.ClosedByNameKeyPath, false)
		);

		using var cursor = await cases
			.Find(missingKeys, new FindOptions { BatchSize = BatchSize })
			.Project<Case>(Builders<Case>.Projection.Exclude(c => c.Timeline).Exclude(c => c.TemplateSnapshot))
			.ToCursorAsync(cancellationToken);

		long updated = 0;
		while (await cursor.MoveNextAsync(cancellationToken))
		{
			// Matching on the version skips a case that has changed since it
			// was read. The version itself stays the same, so a caseworker
			// saving the case at the same time does not get a conflict.
			var updates = cursor.Current
				.Select(c => new UpdateOneModel<Case>(
					filter.Where(stored => stored.Id == c.Id && stored.Version == c.Version),
					Builders<Case>.Update
						.Set(CaseSort.OrganisationNameKeyPath, c.OrganisationNameSortKey)
						.Set(CaseSort.AssigneeNameKeyPath, c.AssignedToNameSortKey)
						.Set(CaseSort.ClosedByNameKeyPath, c.ClosedByNameSortKey)
				))
				.ToList();
			if (updates.Count == 0) continue;

			var result = await cases.BulkWriteAsync(
				updates,
				new BulkWriteOptions { IsOrdered = false },
				cancellationToken
			);
			updated += result.ModifiedCount;
		}
		return updated;
	}
}
