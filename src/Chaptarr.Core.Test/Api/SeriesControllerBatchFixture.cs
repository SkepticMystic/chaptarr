using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using Chaptarr.Api.V1.Series;
using Chaptarr.Core.Test.Common;
using NLog;
using NUnit.Framework;
using NzbDrone.Common.Serializer;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.MediaCover;
using NzbDrone.Core.Messaging.Events;
using static Chaptarr.Core.Test.Common.InterfaceProxy;

namespace Chaptarr.Core.Test.Api
{
    [TestFixture]
    [NonParallelizable]
    public class SeriesControllerBatchFixture
    {
        [TestCase(false)]
        [TestCase(true)]
        public void author_series_match_lazy_mapping_with_a_fixed_number_of_queries(bool postgres)
        {
            DualDatabaseFixture.Run(postgres, database =>
            {
                var logger = LogManager.GetCurrentClassLogger();
                var events = Proxy<IEventAggregator>((_, _) => null);
                var queries = 0;
                var counted = Proxy<IMainDatabase>((method, args) =>
                {
                    if (method.Name == nameof(IMainDatabase.OpenConnection)) queries++;
                    return method.Invoke(database, args);
                });

                var authorRows = new AuthorRepository(counted, events, logger);
                var bookRows = new BookRepository(counted, events);
                var editionRows = new EditionRepository(counted, events);
                var linkRows = new SeriesBookLinkRepository(counted, events);
                var seriesRows = new SeriesRepository(counted, events, linkRows, logger);

                var authors = new[] { "First", "Second" }.Select(name => authorRows.Insert(new Author
                {
                    Name = name, CleanName = name.ToLower(), SortName = name.ToLower(), TitleSlug = name.ToLower(),
                    Path = "/fixture/" + name, Added = DateTime.UtcNow
                })).ToList();

                // The first edition supplies the cover and neither path has an ORDER BY. SQLite must keep its order
                // (monitored edition last); Postgres promises none, so there all editions of a book share a cover.
                // Every series has books of both authors, one book without editions, and one book linked twice.
                foreach (var mediaType in new[] { BookMediaType.Audiobook, BookMediaType.Ebook })
                {
                    for (var s = 0; s < 4; s++)
                    {
                        var key = $"{mediaType}-{s}";
                        var series = seriesRows.Insert(new Series { Title = "Series " + key, TitleSlug = key, GoodreadsSeriesId = "gr:" + ((int)mediaType * 10 + s), MediaType = mediaType });
                        for (var b = 0; b < 4; b++)
                        {
                            var book = bookRows.Insert(new Book
                            {
                                AuthorId = authors[b % 2].Id, Title = $"Book {key}-{b}", TitleSlug = $"book-{key}-{b}", CleanTitle = $"book{key}{b}",
                                MediaType = mediaType, Added = DateTime.UtcNow
                            });
                            for (var e = 0; e < b; e++)
                            {
                                editionRows.Insert(new Edition
                                {
                                    BookId = book.Id, Title = $"Edition {key}-{b}-{e}", TitleSlug = $"edition-{key}-{b}-{e}", ForeignEditionId = $"gr:{book.Id}{e}",
                                    Monitored = e == b - 1,
                                    Images = new List<NzbDrone.Core.MediaCover.MediaCover> { new(MediaCoverTypes.Cover, $"https://images.example/{key}-{b}{(postgres ? null : "-" + e)}.jpg") }
                                });
                            }

                            linkRows.Insert(new SeriesBookLink { SeriesId = series.Id, BookId = book.Id, Position = (b + 1).ToString() });
                            if (b == 3) linkRows.Insert(new SeriesBookLink { SeriesId = series.Id, BookId = book.Id, Position = "9", SeriesInstanceType = "variant" });
                        }
                    }
                }

                var controller = new SeriesController(new SeriesService(seriesRows, logger), null, null, null,
                    Proxy<IMediaCoverProxy>((_, _) => null),
                    Proxy<IBookService>((method, args) => method.Name == nameof(IBookService.FindExistingBookRows)
                        ? bookRows.FindExisting((IEnumerable<int>)args[0]).ToList() : throw new NotImplementedException(method.Name)),
                    Proxy<IEditionService>((method, args) => method.Name == nameof(IEditionService.GetEditionRowsByBook)
                        ? editionRows.FindRowsByBook((IEnumerable<int>)args[0]) : throw new NotImplementedException(method.Name)),
                    Proxy<IAuthorService>((method, args) => method.Name == nameof(IAuthorService.GetExistingAuthors)
                        ? authorRows.FindExisting((IEnumerable<int>)args[0]) : throw new NotImplementedException(method.Name)),
                    logger);

                foreach (var mediaType in new[] { null, "audiobook", "ebook" })
                {
                    var lazy = seriesRows.GetByAuthorId(authors[0].Id)
                        .Where(s => mediaType == null || s.MediaType.ToString().Equals(mediaType, StringComparison.OrdinalIgnoreCase)).ToList();
                    var expected = lazy.ToResource();
                    queries = 0;
                    var actual = controller.GetSeries(authors[0].Id, mediaType);

                    Assert.That(Json(actual), Is.EqualTo(Json(expected)));
                    Assert.That(actual, Has.Count.EqualTo(mediaType == null ? 8 : 4));
                    Assert.That(actual.All(s => s.Books.Count == 5 && s.Books.Any(book => book.AuthorName == "Second")), Is.True);
                    Assert.That(queries, Is.EqualTo(5), "series, links, books, editions and authors");
                }

                Assert.That(controller.GetSeries(int.MaxValue), Is.Empty);
            });
        }

        private static string Json(List<SeriesResource> resources)
        {
            foreach (var resource in resources)
            {
                resource.Books = resource.Books.OrderBy(book => book.Title).ToList();
            }

            return resources.OrderBy(resource => resource.Id).ToList().ToJson();
        }
    }
}
