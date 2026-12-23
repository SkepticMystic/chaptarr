using System;
using System.Collections.Generic;
using System.Linq;
using Dapper;
using NzbDrone.Core.Books;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Messaging.Events;

namespace NzbDrone.Core.Blocklisting
{
    public interface IBlocklistRepository : IBasicRepository<Blocklist>
    {
        List<Blocklist> BlocklistedByTitle(int authorId, string sourceTitle);
        List<Blocklist> BlocklistedByTorrentInfoHash(int authorId, string torrentInfoHash);
        List<Blocklist> BlocklistedByAuthor(int authorId);
    }

    public class BlocklistRepository : BasicRepository<Blocklist>, IBlocklistRepository
    {
        public BlocklistRepository(IMainDatabase database, IEventAggregator eventAggregator)
            : base(database, eventAggregator)
        {
        }

        public List<Blocklist> BlocklistedByTitle(int authorId, string sourceTitle)
        {
            var author = LoadAuthor(authorId);
            if (author == null)
            {
                return new List<Blocklist>();
            }

            var authorProviderIds = GetAuthorProviderIds(author);
            if (authorProviderIds.Count == 0)
            {
                return new List<Blocklist>();
            }

            var all = QueryByAuthor(authorProviderIds);
            return all.Where(b => b.AuthorProviderIds != null &&
                                  b.AuthorProviderIds.Intersect(authorProviderIds, StringComparer.InvariantCultureIgnoreCase).Any() &&
                                  !string.IsNullOrWhiteSpace(b.SourceTitle) &&
                                  b.SourceTitle.IndexOf(sourceTitle ?? string.Empty, StringComparison.InvariantCultureIgnoreCase) >= 0)
                      .ToList();
        }

        public List<Blocklist> BlocklistedByTorrentInfoHash(int authorId, string torrentInfoHash)
        {
            var author = LoadAuthor(authorId);
            if (author == null)
            {
                return new List<Blocklist>();
            }

            var authorProviderIds = GetAuthorProviderIds(author);
            if (authorProviderIds.Count == 0)
            {
                return new List<Blocklist>();
            }

            var all = QueryByAuthor(authorProviderIds);
            return all.Where(b => b.AuthorProviderIds != null &&
                                  b.AuthorProviderIds.Intersect(authorProviderIds, StringComparer.InvariantCultureIgnoreCase).Any() &&
                                  !string.IsNullOrWhiteSpace(b.TorrentInfoHash) &&
                                  b.TorrentInfoHash.IndexOf(torrentInfoHash ?? string.Empty, StringComparison.InvariantCultureIgnoreCase) >= 0)
                      .ToList();
        }

        public List<Blocklist> BlocklistedByAuthor(int authorId)
        {
            var author = LoadAuthor(authorId);
            if (author == null)
            {
                return new List<Blocklist>();
            }

            var authorProviderIds = GetAuthorProviderIds(author);
            if (authorProviderIds.Count == 0)
            {
                return new List<Blocklist>();
            }

            var all = QueryByAuthor(authorProviderIds);
            return all.Where(b => b.AuthorProviderIds != null &&
                                  b.AuthorProviderIds.Intersect(authorProviderIds, StringComparer.InvariantCultureIgnoreCase).Any())
                      .ToList();
        }

        // The ids are a JSON list, so the exact comparison stays in memory; LIKE only leaves out rows that name none of them.
        // It ignores case, as the comparison does, and "_" matches any character. Unusual or very many ids (SQLite limits
        // the depth of an expression) read every row.
        private List<Blocklist> QueryByAuthor(List<string> authorProviderIds)
        {
            var builder = Builder();
            var ids = authorProviderIds.Distinct().ToList();
            if (ids.Count <= 50 && ids.All(id => id.All(c => char.IsAsciiLetterOrDigit(c) || c is ':' or '-' or '_' or '.')))
            {
                var like = _database.DatabaseType == DatabaseType.PostgreSQL ? "ILIKE" : "LIKE";
                var parameters = new DynamicParameters();
                var clauses = ids.Select((id, index) =>
                {
                    parameters.Add($"providerId{index}", $"%{id}%");
                    return $"\"Blocklist\".\"AuthorProviderIds\" {like} @providerId{index}";
                });
                builder.Where($"({string.Join(" OR ", clauses)})", parameters);
            }

            return Query(builder);
        }

        private Author LoadAuthor(int authorId)
        {
            var builder = new SqlBuilder(_database.DatabaseType)
                .Where<Author>(a => a.Id == authorId);

            return _database.Query<Author>(builder).FirstOrDefault();
        }

        private List<string> GetAuthorProviderIds(Author author)
        {
            var ids = new List<string>();

            // Provider ID fields already contain the prefix (e.g., "gr:12345", "hc:abc123")
            // so we add them directly without adding another prefix
            if (!string.IsNullOrWhiteSpace(author.GoodreadsAuthorId)) ids.Add(author.GoodreadsAuthorId);
            if (!string.IsNullOrWhiteSpace(author.HardcoverAuthorId)) ids.Add(author.HardcoverAuthorId);
            if (!string.IsNullOrWhiteSpace(author.OpenLibraryAuthorId)) ids.Add(author.OpenLibraryAuthorId);
            if (!string.IsNullOrWhiteSpace(author.AudnexusAuthorId)) ids.Add(author.AudnexusAuthorId);
            if (!string.IsNullOrWhiteSpace(author.GoogleBooksAuthorId)) ids.Add(author.GoogleBooksAuthorId);
            if (author.RemoteProviderIds != null)
            {
                ids.AddRange(author.RemoteProviderIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()));
            }

            return ids;
        }
    }
}
