using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Dapper;
using Microsoft.Data.Sqlite;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Messaging;
using NzbDrone.Core.Blocklisting;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Download;
using NzbDrone.Core.Download.TrackedDownloads;
using NzbDrone.Core.Indexers;
using NzbDrone.Core.Messaging.Events;
using NzbDrone.Core.Parser.Model;

namespace Chaptarr.Core.Test.Blocklisting
{
    [TestFixture]
    public class BlocklistFailedDownloadDbRoundTripFixture
    {
        private const int AuthorId = 17;
        private const string SourceTitle = "Isaac Asimov - Den nakna solen (The naked sun)";
        private const string Indexer = "The Pirate Bay (Prowlarr)";
        private const string TorrentHash = "5CE1F006D42D7A2A7C7164A2293F9F8CA9FF15CA";

        private string _databasePath;
        private BlocklistService _subject;
        private BlocklistRepository _repository;
        private Database _database;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            if (TableMapping.Mapper.TableMap.Count == 0)
            {
                TableMapping.Map();
            }
        }

        [SetUp]
        public void SetUp()
        {
            _databasePath = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"blocklist_roundtrip_{Guid.NewGuid():N}.db");
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Mode = SqliteOpenMode.ReadWriteCreate
            }.ToString();

            using (var connection = new SqliteConnection(connectionString))
            {
                connection.Open();
                connection.Execute(BuildCreateTableSql<Author>("Authors"));
                connection.Execute(BuildCreateTableSql<Blocklist>("Blocklist"));
                connection.Execute(
                    @"INSERT INTO ""Authors"" (""Id"", ""GoodreadsAuthorId"", ""HardcoverAuthorId"") VALUES (@Id, @Gr, @Hc);",
                    new { Id = AuthorId, Gr = "gr:999015", Hc = "hc:9689" });
            }

            var database = _database = new Database("main", () =>
            {
                var conn = new SqliteConnection(connectionString);
                conn.Open();
                return conn;
            });

            var repository = _repository = new BlocklistRepository(new MainDatabase(database), new StubEventAggregator());

            var authorService = DispatchProxy.Create<IAuthorService, AuthorServiceProxy>();
            ((AuthorServiceProxy)(object)authorService).Author = new Author
            {
                Id = AuthorId,
                GoodreadsAuthorId = "gr:999015",
                HardcoverAuthorId = "hc:9689"
            };

            _subject = new BlocklistService(
                repository,
                authorService,
                DispatchProxy.Create<IBookService, ThrowingProxy<IBookService>>(),
                LogManager.GetCurrentClassLogger());
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (File.Exists(_databasePath))
                {
                    File.Delete(_databasePath);
                }
            }
            catch
            {
            }
        }

        [Test]
        public void failed_torrent_should_be_rejected_through_the_real_repository_round_trip()
        {
            _subject.Handle(BuildFailedEvent());

            // Hash-bearing candidate with the same hash: rejected via the real author-token
            // intersect (service-side canonicalized tokens vs repository-side raw columns)
            // and the real TorrentInfoHash filter.
            Assert.That(_subject.Blocklisted(AuthorId, BuildTorrentRelease(TorrentHash)), Is.True,
                "the failed release must be blocklisted for a hash-bearing candidate after a real DB round trip");

            // Negative control: a different hash must not match, proving the filter discriminates.
            Assert.That(_subject.Blocklisted(AuthorId, BuildTorrentRelease("0000000000000000000000000000000000000000")), Is.False,
                "a different info hash must not be blocklisted");

            // Hashless candidate: matched through the title+indexer fallback path.
            Assert.That(_subject.Blocklisted(AuthorId, BuildTorrentRelease(null)), Is.True,
                "a hashless candidate with the same title and indexer must be blocklisted");
        }

        // GR: an upper-case prefix is equal under the exact comparison. gr:9990150 contains the id, but is another author.
        [TestCase("gr:999015", "[\"GR:999015\"]", true)]
        [TestCase("gr:999015", "[\"hc:1\",\"gr:999015\"]", true)]
        [TestCase("gr:999015", "[\"gr:9990150\"]", false)]
        [TestCase("gr:999015", "[\"gr:5\"]", false)]
        [TestCase("gr:999015", "[]", false)]
        [TestCase("gb:a_b", "[\"gb:axb\"]", false)]
        // Stored escaped, so SQL cannot narrow by these ids and every entry is compared in memory.
        [TestCase("gb:\u00e9+1", "[\"gb:\\u00C9\\u002B1\"]", true)]
        public void only_entries_naming_the_author_should_match_in_every_lookup(string authorId, string storedIds, bool expected)
        {
            using (var connection = _database.OpenConnection())
            {
                connection.Execute(@"UPDATE ""Authors"" SET ""GoodreadsAuthorId"" = @authorId;", new { authorId });
                connection.Execute(@"INSERT INTO ""Blocklist"" (""SourceTitle"", ""TorrentInfoHash"", ""AuthorProviderIds"", ""BookProviderIds"") VALUES (@SourceTitle, @TorrentHash, @storedIds, '[]');",
                    new { SourceTitle, TorrentHash, storedIds });
            }

            var count = expected ? 1 : 0;
            Assert.That(_repository.BlocklistedByTitle(AuthorId, SourceTitle.ToUpperInvariant()), Has.Count.EqualTo(count));
            Assert.That(_repository.BlocklistedByTorrentInfoHash(AuthorId, TorrentHash.ToLowerInvariant()), Has.Count.EqualTo(count));
            Assert.That(_repository.BlocklistedByAuthor(AuthorId), Has.Count.EqualTo(count));
        }

        [Test]
        public void an_author_with_very_many_ids_should_still_match()
        {
            var ids = System.Text.Json.JsonSerializer.Serialize(new { author = Enumerable.Range(1, 1500).Select(id => $"gr:{id}") });
            using (var connection = _database.OpenConnection())
            {
                connection.Execute(@"UPDATE ""Authors"" SET ""ProviderIds"" = @ids;", new { ids });
                connection.Execute(@"INSERT INTO ""Blocklist"" (""SourceTitle"", ""AuthorProviderIds"", ""BookProviderIds"") VALUES ('x', '[""gr:1400""]', '[]');");
            }

            Assert.That(_repository.BlocklistedByAuthor(AuthorId), Has.Count.EqualTo(1));
        }

        private static DownloadFailedEvent BuildFailedEvent()
        {
            return new DownloadFailedEvent
            {
                AuthorId = AuthorId,
                BookIds = new List<int>(),
                SourceTitle = SourceTitle,
                Message = "Download failed",
                Data = new Dictionary<string, string>
                {
                    ["protocol"] = ((int)DownloadProtocol.Torrent).ToString(),
                    ["indexer"] = Indexer,
                    ["publishedDate"] = "2026-08-06T19:12:42Z",
                    ["size"] = "123456789",
                    ["indexerFlags"] = "0"
                },
                TrackedDownload = new TrackedDownload
                {
                    Protocol = DownloadProtocol.Torrent,
                    DownloadItem = new DownloadClientItem
                    {
                        DownloadId = TorrentHash,
                        Title = SourceTitle
                    }
                }
            };
        }

        private static TorrentInfo BuildTorrentRelease(string hash)
        {
            return new TorrentInfo
            {
                Title = SourceTitle,
                Indexer = Indexer,
                DownloadProtocol = DownloadProtocol.Torrent,
                InfoHash = hash
            };
        }

        // The repository selects every mapped column, so the test table must cover them all.
        // Generating a superset from the model keeps this fixture from rotting when columns
        // are added; unmapped extras are harmless because inserts and selects never name them.
        private static string BuildCreateTableSql<TModel>(string tableName)
        {
            var columns = typeof(TModel)
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.CanWrite)
                .Where(p => !p.PropertyType.IsGenericType ||
                            p.PropertyType.GetGenericTypeDefinition() != typeof(LazyLoaded<>))
                .Select(p => p.Name == "Id"
                    ? @"""Id"" INTEGER PRIMARY KEY"
                    : $@"""{p.Name}"" TEXT NULL");

            return $@"CREATE TABLE ""{tableName}"" ({string.Join(", ", columns)});";
        }

        private sealed class StubEventAggregator : IEventAggregator
        {
            public void PublishEvent<TEvent>(TEvent @event)
                where TEvent : class, IEvent
            {
            }
        }

        private class AuthorServiceProxy : DispatchProxy
        {
            public Author Author { get; set; }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (targetMethod?.Name == nameof(IAuthorService.GetAuthor))
                {
                    return Author?.Id == (int)args[0] ? Author : null;
                }

                throw new NotImplementedException($"Test proxy does not implement {typeof(IAuthorService).Name}.{targetMethod?.Name}");
            }
        }

        private class ThrowingProxy<T> : DispatchProxy
            where T : class
        {
            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                throw new NotImplementedException($"Test proxy does not implement {typeof(T).Name}.{targetMethod?.Name}");
            }
        }
    }
}
