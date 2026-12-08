using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Clusters;
using MongoDB.Driver.Core.Connections;
using MongoDB.Driver.Core.Servers;
using NSubstitute;
using WasteRegulatorCaseManagement.AuditEvents;
using WasteRegulatorCaseManagement.Cases;
using WasteRegulatorCaseManagement.Utils.Mongo;

namespace WasteRegulatorCaseManagement.Test.Cases;

/// <summary>
/// Covers the old index drop losing a race to another instance, which the
/// test MongoDB cannot produce, so the collection is stubbed.
/// </summary>
public class CasePersistenceIndexDropTests
{
	private const int IndexNotFound = 27;

	[Fact]
	public void Startup_succeeds_when_another_instance_dropped_the_old_index_first()
	{
		var indexes = IndexesListingOldIndex();
		indexes.When(manager => manager.DropOne("sourceSystemId_1", Arg.Any<CancellationToken>()))
			.Do(_ => throw CommandException(IndexNotFound));

		var create = () => new CasePersistence(Factory(indexes), NullLoggerFactory.Instance, new CaseRegistry([]), new AuditEventService(Substitute.For<IMongoDbClientFactory>(), TimeProvider.System));

		create.Should().NotThrow();
	}

	[Fact]
	public void Startup_fails_when_dropping_the_old_index_fails_for_another_reason()
	{
		var indexes = IndexesListingOldIndex();
		indexes.When(manager => manager.DropOne("sourceSystemId_1", Arg.Any<CancellationToken>()))
			.Do(_ => throw CommandException(13));

		var create = () => new CasePersistence(Factory(indexes), NullLoggerFactory.Instance, new CaseRegistry([]), new AuditEventService(Substitute.For<IMongoDbClientFactory>(), TimeProvider.System));

		create.Should().Throw<MongoCommandException>().Which.Code.Should().Be(13);
	}

	private static IMongoIndexManager<Case> IndexesListingOldIndex()
	{
		var cursor = Substitute.For<IAsyncCursor<BsonDocument>>();
		cursor.MoveNext(Arg.Any<CancellationToken>()).Returns(true, false);
		cursor.Current.Returns([new BsonDocument("name", "sourceSystemId_1")]);
		var indexes = Substitute.For<IMongoIndexManager<Case>>();
		indexes.List(Arg.Any<CancellationToken>()).Returns(cursor);
		return indexes;
	}

	private static IMongoDbClientFactory Factory(IMongoIndexManager<Case> indexes)
	{
		var collection = Substitute.For<IMongoCollection<Case>>();
		collection.Indexes.Returns(indexes);
		collection.CollectionNamespace.Returns(new CollectionNamespace("test", "cases"));
		var factory = Substitute.For<IMongoDbClientFactory>();
		factory.GetCollection<Case>("cases").Returns(collection);
		return factory;
	}

	private static MongoCommandException CommandException(int code)
	{
		var connection = new ConnectionId(new ServerId(new ClusterId(), new DnsEndPoint("localhost", 27017)));
		return new MongoCommandException(connection, "dropIndexes failed", new BsonDocument("dropIndexes", "cases"), new BsonDocument("code", code));
	}
}
