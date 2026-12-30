/*
 * Listenarr - Audiobook Management System
 * Copyright (C) 2024-2026 Listenarr Contributors
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published
 * by the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 */
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Listenarr.Tests.Builders;
using Listenarr.Tests.Common;

namespace Listenarr.Tests.Features.Api.Features.Library
{
    [Trait("Area", "LibraryApi")]
    [Trait("Name", "LibraryController_LibraryListSlimPayloadTests")]
    [Trait("Category", "LibraryController")]
    public class LibraryController_LibraryListSlimPayloadTests : BaseTests
    {
        [Theory]
        [InlineData(90d, 3, 210d)]
        [InlineData(0d, 2, null)]
        [InlineData(null, 2, null)]
        [Trait("Method", "GetAll")]
        [Trait("Scenario", "CompleteTrackDurations")]
        public async Task GetAll_OnlyTotalsFullyMeasuredRecordings(double? last, int measured, double? expected)
        {
            var book = await _audiobookRepository.AddAsync(new AudiobookBuilder().WithTitle("Performance").Build());
            foreach (var (name, seconds) in new[] { ("1.mp3", (double?)60), ("2.mp3", 60), ("3.m4b", last) })
            {
                var file = new AudiobookFileBuilder().WithAudiobook(book)
                    .WithPath(FileUtils.GetAbsolutePath("library", name)).WithFormat(Path.GetExtension(name)).Build();
                file.DurationSeconds = seconds;
                file.EmbeddedNarrator = "Reader One";
                file.EmbeddedLanguage = name == "2.mp3" ? "fra" : "eng";
                file.EmbeddedAbridged = false;
                await _audiobookFileRepository.AddAsync(file);
            }

            var response = await _provider.GetRequiredService<LibraryController>().GetAll();
            var data = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(response).Value, JsonSerializerOptions.Web);
            var item = data.EnumerateArray().Single(x => x.GetProperty("id").GetInt32() == book.Id);
            Assert.Equal("Reader One", Assert.Single(item.GetProperty("embeddedNarrators").EnumerateArray()).GetString());
            Assert.Equal(2, item.GetProperty("embeddedLanguages").GetArrayLength());
            Assert.False(Assert.Single(item.GetProperty("embeddedAbridgements").EnumerateArray()).GetBoolean());
            Assert.Equal(measured, item.GetProperty("measuredFileCount").GetInt32());
            Assert.Equal(expected, item.GetProperty("measuredDurationSeconds").Deserialize<double?>());
        }

        [Fact]
        [Trait("Method", "GetAll")]
        [Trait("Scenario", "ReturnsSlimPayload_WithServerComputedStatus")]
        public async Task GetAll_ReturnsSlimPayload_WithServerComputedStatus()
        {
            // Given
            var book = await _audiobookRepository.AddAsync(new AudiobookBuilder()
                .WithTitle("Slim Book")
                .WithAuthor("Author One")
                .WithGenre("Fantasy")
                .WithGenre("Adventure")
                .WithMonitored()
                .WithDescription("Detail-only field")
                .WithSubtitle("Detail Subtitle")
                .WithBasePath(FileUtils.GetAbsolutePath("library", "Slim Book"))
                .WithFilePath(FileUtils.GetAbsolutePath("library", "Slim Book", "book.m4b"))
                .WithFileSize(12345)
                .WithOpenLibraryId("OL123")
                .WithAuthorAsin("AUTHORASIN1")
                .Build());

            await _audiobookFileRepository.AddAsync(new AudiobookFileBuilder()
                .WithAudiobook(book)
                .WithPath(book.FilePath!)
                .WithSize(book.FileSize ?? 0)
                .WithFormat("m4b")
                .Build());

            await _downloadRepository.AddAsync(new DownloadBuilder()
                .WithAudiobookId(book.Id)
                .WithTitle(book.Title ?? string.Empty)
                .WithArtist("Author One")
                .WithStatus(DownloadStatus.Downloading)
                .Build());

            var controller = _provider.GetRequiredService<LibraryController>();

            // When
            var actionResult = await controller.GetAll();

            // Then
            var ok = Assert.IsType<OkObjectResult>(actionResult);

            var json = JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var doc = JsonDocument.Parse(json);
            var item = doc.RootElement
                .EnumerateArray()
                .Single(element => element.GetProperty("id").GetInt32() == book.Id);

            Assert.Equal("downloading", item.GetProperty("status").GetString());
            Assert.False(item.GetProperty("wanted").GetBoolean());
            Assert.True(item.TryGetProperty("genres", out var genres));
            Assert.Equal(2, genres.GetArrayLength());
            Assert.Contains(genres.EnumerateArray().Select(g => g.GetString()), value => value == "Fantasy");
            Assert.True(item.TryGetProperty("openLibraryId", out var openLibraryId));
            Assert.Equal("OL123", openLibraryId.GetString());
            Assert.Equal(book.BasePath, item.GetProperty("basePath").GetString());
            Assert.Equal(book.FilePath, item.GetProperty("filePath").GetString());
            Assert.Equal(book.FileSize, item.GetProperty("fileSize").GetInt64());
            Assert.Equal(1, item.GetProperty("fileCount").GetInt32());

            Assert.False(item.TryGetProperty("files", out _));
            Assert.False(item.TryGetProperty("description", out _));
            Assert.False(item.TryGetProperty("subtitle", out _));
        }

        [Fact]
        [Trait("Method", "GetAll")]
        [Trait("Scenario", "IncludesAllSeriesMemberships")]
        public async Task GetAll_IncludesSeriesMemberships_ForMultiSeriesBook()
        {
            // Given a book that belongs to two series (e.g. publication + chronological order)
            var book = new AudiobookBuilder()
                .WithTitle("Multi Series Book")
                .WithAuthor("Tom Clancy")
                .WithSeries("Publication Order")
                .WithSeriesNumber("1")
                .Build();
            book.SeriesMemberships = new List<AudiobookSeriesMembership>
            {
                new() { SeriesName = "Publication Order", SeriesNumber = "1", IsPrimary = true, SortOrder = 0 },
                new() { SeriesName = "Chronological Order", SeriesNumber = "3", IsPrimary = false, SortOrder = 1 },
            };
            book = await _audiobookRepository.AddAsync(book);

            var controller = _provider.GetRequiredService<LibraryController>();

            // When
            var actionResult = await controller.GetAll();

            // Then both memberships are present in the slim list payload
            var ok = Assert.IsType<OkObjectResult>(actionResult);
            var json = JsonSerializer.Serialize(ok.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var doc = JsonDocument.Parse(json);
            var item = doc.RootElement
                .EnumerateArray()
                .Single(element => element.GetProperty("id").GetInt32() == book.Id);

            Assert.True(item.TryGetProperty("seriesMemberships", out var memberships));
            Assert.Equal(2, memberships.GetArrayLength());
            var names = memberships.EnumerateArray()
                .Select(m => m.GetProperty("seriesName").GetString())
                .ToList();
            Assert.Contains("Publication Order", names);
            Assert.Contains("Chronological Order", names);
        }
    }
}
