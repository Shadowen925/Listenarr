/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 */

using System.Text.RegularExpressions;

namespace Listenarr.Application.Search.Matching
{
    /// <summary>
    /// Expands a library entry into several broad-to-narrow indexer queries (full title, core title,
    /// title without leading articles, author, series position, identifiers). Candidates are narrowed
    /// afterwards by <see cref="AudiobookSearchResultMatcher"/> using the known library metadata.
    /// </summary>
    public static partial class AudiobookSearchQueryPlanner
    {
        public const int DefaultMaxQueries = 10;

        public static IReadOnlyList<string> BuildIndexerQueries(Audiobook audiobook, bool recovery = false)
        {
            ArgumentNullException.ThrowIfNull(audiobook);
            var title = Clean(audiobook.Title);
            var core = SearchTitle(audiobook, title);
            var author = Clean(audiobook.Authors?.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)));
            var queries = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Add(queries, seen, title, author);
            if (core != null)
            {
                if (!recovery)
                {
                    Add(queries, seen, core, author);
                }
                // Some feeds require literal apostrophes, others join possessives into one word.
                var joined = core.Replace('’', '\'').Replace('‘', '\'');
                Add(queries, seen, joined);
                Add(queries, seen, joined.Replace("'", ""));

                // A short query can find a release whose filename inserts a series or track number.
                // The full library metadata still determines whether the result is acceptable.
                var surname = GetLastName(author);
                // Possessives are often tokenized differently by indexers. Prefer
                // the intact word in "Assassin's Quest", falling back for single-word titles.
                var bare = StripLeadingArticle(joined);
                var intact = bare?.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Where(word => !word.Contains('\'') && word.Length >= 4 && word.Any(char.IsLetter))
                    .ToArray();
                var keyword = NormalizePunctuation(intact is { Length: > 0 } ? string.Join(' ', intact) : bare)?
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Where(word => word.Length >= 4 && word.Any(char.IsLetter))
                    // Prefer the later word on a tie, e.g. Quest over Fools.
                    .Reverse()
                    .OrderByDescending(word => word.Length)
                    .FirstOrDefault();
                if (surname != null && keyword != null)
                {
                    Add(queries, seen, surname, keyword);
                }
            }

            Add(queries, seen, audiobook.Asin);
            if (!recovery)
            {
                foreach (var query in Build(audiobook))
                {
                    Add(queries, seen, query);
                }
            }
            return queries.Take(recovery ? 5 : DefaultMaxQueries).ToArray();
        }

        public static IReadOnlyList<string> Build(Audiobook audiobook, int maxQueries = DefaultMaxQueries)
        {
            ArgumentNullException.ThrowIfNull(audiobook);

            var title = Clean(audiobook.Title);
            var subtitle = Clean(audiobook.Subtitle);
            var coreTitle = SearchTitle(audiobook, title);
            var bareTitle = StripLeadingArticle(coreTitle);
            var author = Clean(audiobook.Authors?.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)));
            var authorLastName = GetLastName(author);
            var primaryMembership = audiobook.SeriesMemberships?.FirstOrDefault(membership => membership.IsPrimary)
                ?? audiobook.SeriesMemberships?.FirstOrDefault();
            var series = Clean(audiobook.Series ?? primaryMembership?.SeriesName);
            var seriesNumber = Clean(audiobook.SeriesNumber ?? primaryMembership?.SeriesNumber);
            var isbn = audiobook.Isbn?
                .Select(value => new string((value ?? string.Empty).Where(char.IsLetterOrDigit).ToArray()))
                .Where(value => value.Length is 10 or 13)
                .OrderByDescending(value => value.Length)
                .FirstOrDefault();

            var queries = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Add(queries, seen, title, author);
            Add(queries, seen, title);
            Add(queries, seen, coreTitle, author);
            Add(queries, seen, coreTitle);
            Add(queries, seen, audiobook.Asin);
            Add(queries, seen, isbn);
            Add(queries, seen, bareTitle, author);
            Add(queries, seen, bareTitle);
            Add(queries, seen, series, seriesNumber, author);
            Add(queries, seen, series, seriesNumber);
            Add(queries, seen, NormalizePunctuation(coreTitle));
            Add(queries, seen, coreTitle, authorLastName);
            Add(queries, seen, subtitle, author);
            Add(queries, seen, series, coreTitle);
            Add(queries, seen, author);

            return queries.Take(Math.Max(1, maxQueries)).ToArray();
        }

        // Strip only a redundant library label confirmed by both series and position.
        internal static string? SearchTitle(Audiobook book, string? title)
        {
            var colon = title?.IndexOf(':') ?? -1;
            if (title != null && colon > 0 &&
                AudiobookSearchResultMatcher.IsSeriesPrefix(title[..colon], book.Series) &&
                Clean(title[(colon + 1)..]) is { } volume)
            {
                return GetCoreTitle(volume);
            }
            return WithoutSeriesSuffix(book) ?? GetCoreTitle(title);
        }

        internal static string? WithoutSeriesSuffix(Audiobook book)
        {
            if (string.IsNullOrWhiteSpace(book.Title) || string.IsNullOrWhiteSpace(book.Series)
                || !int.TryParse(book.SeriesNumber, out var number) || number < 1)
                return null;

            var separator = book.Title.LastIndexOf(", Book ", StringComparison.OrdinalIgnoreCase);
            if (separator <= 0) return null;
            var suffix = book.Title[(separator + 7)..].Trim();
            var positionEnd = suffix.IndexOf(" of ", StringComparison.OrdinalIgnoreCase);
            if (positionEnd <= 0 || !string.Equals(StripLeadingArticle(suffix[(positionEnd + 4)..].Trim()),
                StripLeadingArticle(book.Series.Trim()), StringComparison.OrdinalIgnoreCase))
                return null;

            var position = suffix[..positionEnd].Trim();
            string[] words = ["", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten"];
            if (int.TryParse(position, out var digit) ? digit != number :
                number >= words.Length || !string.Equals(position, words[number], StringComparison.OrdinalIgnoreCase))
                return null;

            return book.Title[..separator].Trim();
        }

        public static string? GetCoreTitle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var core = TitleTailRegex().Replace(title, string.Empty).Trim();
            return core.Length > 0 ? core : title.Trim();
        }

        public static string? StripLeadingArticle(string? title)
        {
            if (string.IsNullOrWhiteSpace(title))
            {
                return null;
            }

            var stripped = LeadingArticleRegex().Replace(title.Trim(), string.Empty).Trim();
            return stripped.Length > 0 ? stripped : title.Trim();
        }

        private static string? NormalizePunctuation(string? value) =>
            string.IsNullOrWhiteSpace(value)
                ? null
                : Regex.Replace(value, @"[^\p{L}\p{N}]+", " ").Trim();

        private static string? GetLastName(string? author)
        {
            if (string.IsNullOrWhiteSpace(author))
            {
                return null;
            }

            var tokens = author.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return tokens.Length > 1 ? tokens[^1] : null;
        }

        private static string? Clean(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static void Add(List<string> queries, HashSet<string> seen, params string?[] parts)
        {
            var query = string.Join(" ", parts.Where(part => !string.IsNullOrWhiteSpace(part)));
            if (string.IsNullOrWhiteSpace(query))
            {
                return;
            }

            var key = Regex.Replace(query, @"[^\p{L}\p{N}]+", " ").Trim();
            if (key.Length > 0 && seen.Add(key))
            {
                queries.Add(query);
            }
        }

        // Drops "Title: Subtitle", "Title - Subtitle" and "Title (Series, Book 2)" tails.
        [GeneratedRegex(@"\s*(?::|\s[-–—]\s|\(|\[).*$", RegexOptions.CultureInvariant)]
        private static partial Regex TitleTailRegex();

        [GeneratedRegex(@"^(?:the|a|an)\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex LeadingArticleRegex();
    }
}
