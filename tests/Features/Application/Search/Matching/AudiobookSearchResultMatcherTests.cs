using Listenarr.Application.Downloads.Stalls;
using Listenarr.Application.Search.Matching;
using Listenarr.Tests.Common;

namespace Listenarr.Tests.Features.Application.Search.Matching
{
    [Trait("Name", nameof(AudiobookSearchResultMatcherTests))]
    [Trait("Category", "Application")]
    public class AudiobookSearchResultMatcherTests : BaseTests
    {
        [Theory]
        [InlineData("Shamans Crossing (The Soldier Son Trilogy) - Robin Hobb", "1", true)]
        [InlineData("Shamans Crossing (The Soldier Son Trilogy) - Robin Hobb", "2", false)]
        [InlineData("Shamans Crossing (The Soldier Son Trilogy) - Other Writer", "1", false)]
        [InlineData("Forest Mage (The Soldier Son Trilogy) - Robin Hobb", "1", false)]
        [InlineData("Shamans Crossing (The Soldier Son Trilogy) - Robin Hobb Complete Trilogy", "1", false)]
        public void CatalogSeriesSuffixRequiresCorroboration(string release, string number, bool allowed)
        {
            var book = new Audiobook
            {
                Title = "Shaman's Crossing, Book One of the Soldier Son Trilogy",
                Authors = ["Robin Hobb"],
                Series = "Soldier Son Trilogy",
                SeriesNumber = number
            };
            var result = new SearchResult { Title = release, DownloadType = "Torrent" };
            Assert.Equal(allowed, AudiobookSearchResultMatcher.EvaluateAutomatic(book, result).IsAccepted);
            Assert.Equal(number == "1", AudiobookSearchQueryPlanner.BuildIndexerQueries(book).Contains("Shamans Crossing"));
            book.Abridged = true;
            Assert.False(AudiobookSearchResultMatcher.EvaluateAutomatic(book, result).IsAccepted);
            result.Abridged = true;
            Assert.Equal(allowed, AudiobookSearchResultMatcher.EvaluateAutomatic(book, result).IsAccepted);
        }

        [Theory]
        [InlineData(null, null, null, false)]
        [InlineData(null, "full cast", 227, false)]
        [InlineData(null, null, 129, false)]
        [InlineData(null, "full cast", 129, true)]
        [InlineData("B002V8LMF6", null, null, true)]
        public void AutomaticSearch_ProtectsRequestedCastRecording(string? asin, string? narrator, int? minutes, bool accepted)
        {
            var book = new Audiobook
            {
                Title = "Hamlet",
                Authors = ["William Shakespeare"],
                Narrators = ["Full Cast"],
                Runtime = 129,
                Asin = "B002V8LMF6"
            };
            var result = new SearchResult
            {
                Title = "The Tragedy of Hamlet, Prince of Denmark (version 4)",
                Artist = "William Shakespeare",
                Runtime = minutes,
                Narrator = narrator,
                Asin = asin
            };
            Assert.True(AudiobookSearchResultMatcher.EvaluateIdentity(book, result).IsAccepted);
            var decision = AudiobookSearchResultMatcher.EvaluateAutomatic(book, result);
            Assert.Equal(accepted, decision.IsAccepted);
            if (!accepted) Assert.Contains("UnconfirmedCastRecording", decision.Conflicts);
        }

        [Theory]
        [InlineData("City of Dragons", null, false)]
        [InlineData("City of Dragons", "B123456789", true)]
        [InlineData("City of Dragons - Robin Hobb", null, true)]
        [InlineData("City of Dragons - Kelli Stanley", null, false)]
        [InlineData("The Royal Assassin - Adele Jordan", null, false)]
        public void AutomaticSearch_RequiresPositiveAuthorEvidenceOrExactAsin(string name, string? asin, bool expected)
        {
            var book = new Audiobook { Title = name.Contains("Assassin") ? "Royal Assassin" : "City of Dragons", Authors = ["Robin Hobb"], Asin = "B123456789" };
            var result = new SearchResult { Title = name, Artist = "Unknown Author", Asin = asin };
            Assert.Equal(expected, AudiobookSearchResultMatcher.EvaluateAutomatic(book, result).IsAccepted);
        }

        [Theory]
        [InlineData("City of Dragons", "City of Dragons", "Kelli Stanley", false)]
        [InlineData("Royal Assassin", "The Royal Assassin", "Adele Jordan", false)]
        [InlineData("City of Dragons", "City of Dragons", "Robin Hobb", true)]
        [InlineData("Royal Assassin", "Robin Hobb", "Royal Assassin", true)]
        public void TitleFirstTorrent_RequiresMatchingAuthor(string title, string artist, string album, bool expected)
        {
            var book = new Audiobook { Title = title, Authors = ["Robin Hobb"] };
            var result = new SearchResult
            {
                Title = $"{artist} - {album} [MP3] [64 Kbps]",
                Artist = artist,
                Album = album,
                DownloadType = "Torrent"
            };

            Assert.Equal(expected, AudiobookSearchResultMatcher.MatchesIdentity(book, result));
            Assert.Equal(expected, AudiobookSearchResultMatcher.RankEligible(book, [new QualityScore { SearchResult = result }]).Any());
        }

        [Theory]
        [InlineData("The Lost Hero", false)]
        [InlineData("Hero - Alethea Kontis", true)]
        public void MatchesIdentity_RequiresCorroborationForOneWordTitle(string release, bool expected)
        {
            var book = new Audiobook { Title = "Hero", Authors = ["Alethea Kontis"] };
            Assert.Equal(expected, AudiobookSearchResultMatcher.MatchesIdentity(book, new SearchResult { Title = release }));
        }

        [Theory]
        [InlineData("Royal Assassin - Farseer Trilogy Books 1-3", false)]
        [InlineData("Royal Assassin - Complete Trilogy", false)]
        [InlineData("Farseer Box Set - Royal Assassin", false)]
        [InlineData("Royal Assassin - Farseer Trilogy Book 2 of 3", true)]
        [InlineData("Royal Assassin MP3 64-128 kbps", true)]
        [InlineData("Another Title - A Fantasy Adventure", false)]
        public void MatchesIdentity_RequiresSingleBookAndMainTitle(string release, bool expected)
        {
            var book = new Audiobook { Title = "Royal Assassin", Subtitle = "A Fantasy Adventure", Authors = ["Robin Hobb"] };
            var result = new SearchResult { Title = release, Artist = "Unknown Author" };
            Assert.Equal(expected, AudiobookSearchResultMatcher.MatchesIdentity(book, result));
        }

        [Fact]
        public void MatchesIdentity_AllowsRequestedBoxSet()
        {
            var book = new Audiobook { Title = "The Farseer Box Set" };
            Assert.True(AudiobookSearchResultMatcher.MatchesIdentity(book, new SearchResult { Title = book.Title }));
        }

        [Fact]
        public void MatchesIdentity_DoesNotCreditAuthorFromPromotionalCopy()
        {
            var book = new Audiobook { Title = "Hero", Authors = ["Alethea Kontis"] };
            var result = new SearchResult { Title = "Hero", Artist = "Other Author", Description = "For fans of Alethea Kontis" };
            Assert.False(AudiobookSearchResultMatcher.MatchesIdentity(book, result));
        }

        [Theory]
        [InlineData("Golden Fool (Read by Nick Taylor)", false)]
        [InlineData("Golden Fool [Narrated by James Langton]", true)]
        [InlineData("Golden Fool", true)]
        public void AutomaticSelection_ChecksTitleNarrationCredits(string title, bool accepted)
        {
            var book = new Audiobook { Title = "Golden Fool", Narrators = ["James Langton"] };
            var result = new SearchResult { Title = title, Narrator = "Unknown" };
            Assert.Equal(accepted, AudiobookSearchResultMatcher.EvaluateAutomatic(book, result).IsAccepted);
        }

        private static QualityScore Release(string source, int? seeds, int quality, string type = "Torrent") =>
            new()
            {
                SearchResult = new SearchResult { Title = "Golden Fool", Source = source, Seeders = seeds, DownloadType = type },
                TotalScore = quality
            };

        [Fact]
        public void RankEligible_PrefersHealthySwarmWithoutOverridingQualityOrIdentity()
        {
            var book = new Audiobook { Title = "Golden Fool" };
            var placeholder = Release("AudioBook Bay", 1, 100);
            var healthy = Release("Knaben", 12, 88);
            var poor = Release("Other", 35, 65);
            var rejected = Release("Other", 300, 100);
            rejected.RejectionReasons.Add("Below cutoff");
            var wrong = Release("Other", 100, 100);
            wrong.SearchResult.Title = "Fool's Fate";

            var ranked = AudiobookSearchResultMatcher.RankEligible(book, [wrong, rejected, poor, placeholder, healthy]).ToList();

            Assert.Equal([healthy, placeholder, poor], ranked);
            Assert.Contains("placeholder", placeholder.SearchResult.SelectionReason);
            Assert.Equal(100, placeholder.TotalScore);
            Assert.Contains("12 reported seeders", healthy.SearchResult.SelectionReason);
        }

        [Theory]
        [InlineData("DDL")]
        [InlineData("Usenet")]
        public void RankEligible_PreservesNonTorrentQualityAndDistinguishesZeroFromUnknown(string type)
        {
            var book = new Audiobook { Title = "Golden Fool" };
            var direct = Release("Other", null, 85, type);
            var unknown = Release("Unknown", null, 99);
            var zero = Release("None", 0, 100);
            Assert.Equal([direct, unknown, zero], AudiobookSearchResultMatcher.RankEligible(book, [zero, unknown, direct]));
        }

        [Fact]
        public void RankEligible_UsesAgeAndPastStallsOnlyForComparableSources()
        {
            var book = new Audiobook { Title = "Golden Fool" };
            var recent = Release("A", 1, 84);
            var old = Release("A", 1, 86);
            old.SearchResult.PublishedDate = "2019-01-01";
            var other = Release("B", 1, 81);
            var history = Enumerable.Range(1, 3).Select(i =>
            {
                var download = new Download { Id = i.ToString(), Status = DownloadStatus.Failed };
                download.SetMetadata("Source", "A");
                download.SetMetadata("DownloadType", "Torrent");
                download.SetMetadata(StallMetadataKeys.ReplacementState, "Submitted");
                return download;
            }).ToList();
            Assert.Equal([recent, old, other], AudiobookSearchResultMatcher.RankEligible(book, [old, recent, other]));
            Assert.Equal([other, recent, old], AudiobookSearchResultMatcher.RankEligible(book, [old, recent, other], history));
            Assert.Contains("3 stalled", recent.SearchResult.SelectionReason);
        }

        [Fact]
        public void RankEligible_PrefersRequestedNarrationThenUnspecifiedAndSkipsRejected()
        {
            var book = new Audiobook { Title = "Golden Fool", Narrators = ["James Langton"] };
            QualityScore Score(string narrator, int quality, int seeds) => new()
            {
                SearchResult = new SearchResult { Title = "Golden Fool", Narrator = narrator, DownloadType = "Torrent", Seeders = seeds },
                TotalScore = quality
            };
            var other = Score("Nick Taylor", 99, 120);
            var unknown = Score("", 80, 7);
            var match = Score("James Langton", 70, 4);
            var healthier = Score("James Langton", 70, 10);
            var rejected = Score("James Langton", 100, 30);
            rejected.RejectionReasons.Add("Blocked");
            Assert.True(AudiobookSearchResultMatcher.EvaluateIdentity(book, other.SearchResult).IsAccepted);
            Assert.Equal([healthier, match, unknown],
                AudiobookSearchResultMatcher.RankEligible(book, [other, unknown, match, rejected, healthier]));
        }

        [Theory]
        [InlineData("Fool's Fate", "Realm of the Elderlings", "Assassins Fate (The Fitz and The Fool Trilogy #3)", false)]
        [InlineData("Fool's Fate", "Realm of the Elderlings", "Fools Fate - Robin Hobb [MP3]", true)]
        [InlineData("The Farseer: Assassin's Apprentice", "Farseer Trilogy", "Robin Hobb - The Farseer Trilogy", false)]
        [InlineData("The Farseer: Assassin's Apprentice", "Farseer Trilogy", "Assassins Apprentice - Robin Hobb", true)]
        public void MatchesIdentity_RequiresIndividualBookTitle(string title, string series, string release, bool expected)
        {
            var book = new Audiobook { Title = title, Series = series, Authors = ["Robin Hobb"] };
            Assert.Equal(expected, AudiobookSearchResultMatcher.MatchesIdentity(book, new SearchResult { Title = release }));
        }

        [Fact]
        public void MatchesAsin_RejectsAnExplicitDifferentBook()
        {
            var audiobook = new Audiobook { Asin = "B012345678" };

            Assert.False(AudiobookSearchResultMatcher.MatchesAsin(
                audiobook,
                new SearchResult { Asin = "B087654321" }));
        }

        [Fact]
        public void MatchesAsin_AllowsMatchingOrUnspecifiedResultAsin()
        {
            var audiobook = new Audiobook { Asin = "B012345678" };

            Assert.True(AudiobookSearchResultMatcher.MatchesAsin(
                audiobook,
                new SearchResult { Asin = "b012345678" }));
            Assert.True(AudiobookSearchResultMatcher.MatchesAsin(
                audiobook,
                new SearchResult()));
        }

        [Fact]
        public void MatchesIdentity_RejectsDifferentAuthorEvenWhenTitleMatches()
        {
            var audiobook = new Audiobook
            {
                Title = "Breathless",
                Authors = ["Cat Wynn"]
            };

            Assert.False(AudiobookSearchResultMatcher.MatchesIdentity(
                audiobook,
                new SearchResult { Title = "Breathless", Artist = "Alice Smith" }));
        }

        [Fact]
        public void MatchesIdentity_RejectsDifferentTitleWhenNoStrongIdentifierMatches()
        {
            var audiobook = new Audiobook
            {
                Title = "Breathless",
                Authors = ["Cat Wynn"]
            };

            Assert.False(AudiobookSearchResultMatcher.MatchesIdentity(
                audiobook,
                new SearchResult { Title = "Moonlight", Artist = "Cat Wynn" }));
        }

        [Fact]
        public void MatchesIdentity_AcceptsSeriesPositionAndAuthorWhenReleaseUsesSeriesTitle()
        {
            var audiobook = new Audiobook
            {
                Title = "The Hidden World",
                Authors = ["Troy Ashford"],
                Series = "Mystic Seekers",
                SeriesNumber = "1"
            };

            Assert.True(AudiobookSearchResultMatcher.MatchesIdentity(
                audiobook,
                new SearchResult { Title = "Mystic Seekers 1 Troy Ashford", Artist = "Troy Ashford" }));
        }

        [Fact]
        public void EvaluateIdentity_AcceptsHeartOfRadianceSeriesPositionReleaseWithCoauthor()
        {
            var audiobook = new Audiobook
            {
                Title = "Heart of Radiance: A LitRPG Progression Fantasy",
                Authors = ["Luke Chmilenko"],
                Series = "Aetherforged",
                SeriesNumber = "3",
                Asin = "B0H493MK1M"
            };

            var evidence = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = "Aetherforged, Book 3 - Heart of Radiance - Luke Chmilenko, Harmon Cooper [M4B] [128 Kbps]",
                Artist = "Harmon Cooper"
            });

            Assert.True(evidence.IsAccepted);
            Assert.Contains("TitleMatch", evidence.PositiveEvidence);
            Assert.Contains("AuthorMatch", evidence.PositiveEvidence);
            Assert.Contains("SeriesPositionMatch", evidence.PositiveEvidence);
            Assert.Empty(evidence.Conflicts);
        }

        [Theory]
        [InlineData("Aetherforged 3 - Heart of Radiance - Luke Chmilenko")]
        [InlineData("Aetherforged Book 3 - Heart of Radiance - Luke Chmilenko")]
        [InlineData("Aetherforged, Book 3 - Heart of Radiance - Luke Chmilenko")]
        public void MatchesIdentity_AcceptsSeriesNameFirstWithSupportedPositionFormats(string title)
        {
            var audiobook = new Audiobook
            {
                Title = "Heart of Radiance: A LitRPG Progression Fantasy",
                Authors = ["Luke Chmilenko"],
                Series = "Aetherforged",
                SeriesNumber = "3"
            };

            Assert.True(AudiobookSearchResultMatcher.MatchesIdentity(
                audiobook,
                new SearchResult { Title = title }));
        }

        [Fact]
        public void MatchesIdentity_AllowsMarketingSubtitleToBeAbsent()
        {
            var audiobook = new Audiobook
            {
                Title = "Heart of Radiance: A LitRPG Progression Fantasy",
                Subtitle = "A LitRPG Progression Fantasy",
                Authors = ["Luke Chmilenko"]
            };

            Assert.True(AudiobookSearchResultMatcher.MatchesIdentity(
                audiobook,
                new SearchResult { Title = "Heart of Radiance - Luke Chmilenko" }));
        }

        [Fact]
        public void EvaluateIdentity_RejectsWrongSeriesPositionEvenWhenBookTitleMatches()
        {
            var audiobook = new Audiobook
            {
                Title = "Heart of Radiance",
                Series = "Aetherforged",
                SeriesNumber = "3"
            };

            var evidence = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = "Aetherforged Book 2 - Heart of Radiance"
            });

            Assert.False(evidence.IsAccepted);
            Assert.Contains("ConflictingSeriesPosition", evidence.Conflicts);
        }

        [Fact]
        public void EvaluateIdentity_RejectsConflictingAsinAndEdition()
        {
            var audiobook = new Audiobook
            {
                Title = "Heart of Radiance",
                Asin = "B0H493MK1M",
                ProductionType = AudiobookProductionType.Standard
            };

            var evidence = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = "Heart of Radiance - Dramatized Full Cast",
                Asin = "B0WRONG0000",
                ProductionType = AudiobookProductionType.Dramatized
            });

            Assert.False(evidence.IsAccepted);
            Assert.Contains("ConflictingAsin", evidence.Conflicts);
            Assert.Contains("IncompatibleEdition", evidence.Conflicts);
        }

        [Fact]
        public void MatchesIdentity_RejectsConflictingPartNumbersInReleaseTitle()
        {
            var audiobook = new Audiobook
            {
                Title = "The Hidden World",
                PartNumber = 1,
                TotalParts = 2
            };

            Assert.False(AudiobookSearchResultMatcher.MatchesIdentity(
                audiobook,
                new SearchResult { Asin = "B000000000", Title = "The Hidden World Part 2 of 2" }));
        }

        [Fact]
        public void MatchesIdentity_RejectsMissingIdentityEvidenceForAutomaticDownload()
        {
            var audiobook = new Audiobook { Title = "Breathless", Authors = ["Cat Wynn"] };

            Assert.False(AudiobookSearchResultMatcher.MatchesIdentity(audiobook, new SearchResult()));
        }

        [Fact]
        public void EvaluateIdentity_RejectsSpanishReleaseDespiteConflictingEnglishMetadata()
        {
            var audiobook = new Audiobook
            {
                Title = "Bram Stoker's Dracula",
                Authors = ["Bram Stoker"],
                Language = "English",
                ProductionType = AudiobookProductionType.FullCast
            };
            var release = new SearchResult
            {
                Title = "Dracula - Audible Original - Bram Stoker [Spanish] [M4B]",
                Language = "English",
                ProductionType = AudiobookProductionType.FullCast
            };

            var evidence = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, release);

            Assert.False(evidence.IsAccepted);
            Assert.Contains("ConflictingReleaseLanguageMetadata", evidence.Conflicts);
        }

        [Fact]
        public void EvaluateIdentity_UsesExplicitSpanishLanguageInsteadOfGuessingFromTitleSubstrings()
        {
            var audiobook = new Audiobook
            {
                Title = "Bram Stoker's Dracula",
                Authors = ["Bram Stoker"],
                Language = "English"
            };

            var spanish = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = "Dracula en español - Bram Stoker"
            });
            var unknown = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = "Dracula - Bram Stoker"
            });

            Assert.False(spanish.IsAccepted);
            Assert.Contains("ConflictingLanguage", spanish.Conflicts);
            Assert.True(unknown.IsAccepted);
            Assert.DoesNotContain("LanguageMatch", unknown.PositiveEvidence);
        }

        [Theory]
        [InlineData("Dracula - Audible Original - Bram Stoker [M4B]")]
        [InlineData("Bram Stoker Dracula - Audible Original")]
        [InlineData("Dracula, Bram Stoker (Audible Original)")]
        public void EvaluateIdentity_AcceptsTitleVariationsForAnAudibleOriginalEdition(string title)
        {
            var audiobook = new Audiobook
            {
                Title = "Bram Stoker's Dracula",
                Authors = ["Bram Stoker"]
            };

            Assert.True(AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = title
            }).IsAccepted);
        }

        [Fact]
        public void EvaluateIdentity_RejectsAudioDramaAsAStandardUnabridgedEdition()
        {
            var audiobook = new Audiobook
            {
                Title = "Dracula",
                ProductionType = AudiobookProductionType.Standard,
                Abridged = false
            };

            var evidence = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = "Dracula - Bram Stoker - Audio Drama"
            });

            Assert.False(evidence.IsAccepted);
            Assert.Contains("IncompatibleEdition", evidence.Conflicts);
        }

        [Fact]
        public void EvaluateIdentity_UsesNarratorAndRuntimeAsPositiveEditionEvidence()
        {
            var audiobook = new Audiobook
            {
                Title = "Bram Stoker's Dracula",
                Authors = ["Bram Stoker"],
                Narrators = ["Jonathan Bailey", "Ella Purnell"],
                Runtime = 357
            };

            var evidence = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = "Dracula - Audible Original - Bram Stoker - Jonathan Bailey - 5 hours 57 minutes"
            });

            Assert.True(evidence.IsAccepted);
            Assert.Contains("NarratorMatch", evidence.PositiveEvidence);
            Assert.Contains("RuntimeMatch", evidence.PositiveEvidence);
            Assert.True(evidence.Confidence > 90);
        }

        [Fact]
        public void EvaluateIdentity_PrefersAnExplicitEditionLabel()
        {
            var audiobook = new Audiobook
            {
                Title = "Bram Stoker's Dracula",
                Authors = ["Bram Stoker"],
                Edition = "Audible Original",
                ProductionType = AudiobookProductionType.FullCast
            };

            var evidence = AudiobookSearchResultMatcher.EvaluateIdentity(audiobook, new SearchResult
            {
                Title = "Dracula - Audible Original - Bram Stoker - Full Cast"
            });

            Assert.True(evidence.IsAccepted);
            Assert.Contains("EditionMatch", evidence.PositiveEvidence);
            Assert.Contains("ProductionTypeMatch", evidence.PositiveEvidence);
        }
    }
}
