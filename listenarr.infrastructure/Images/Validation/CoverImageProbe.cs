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

using Microsoft.Extensions.Logging;
using MetadataExtractor;
using MetadataExtractor.Formats.Gif;
using MetadataExtractor.Formats.Jpeg;
using MetadataExtractor.Formats.Png;
using MetadataExtractor.Formats.WebP;

namespace Listenarr.Infrastructure.Images.Validation
{
    public class CoverImageProbe : ICoverImageProbe
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger<CoverImageProbe> _logger;

        public CoverImageProbe(HttpClient httpClient, ILogger<CoverImageProbe> logger)
        {
            _httpClient = httpClient;
            _logger = logger;
        }

        internal static ImageDimensions? Measure(byte[] data)
        {
            using var stream = new MemoryStream(data, writable: false);
            foreach (var directory in ImageMetadataReader.ReadMetadata(stream))
            {
                var (widthTag, heightTag) = directory switch
                {
                    JpegDirectory => (JpegDirectory.TagImageWidth, JpegDirectory.TagImageHeight),
                    PngDirectory => (PngDirectory.TagImageWidth, PngDirectory.TagImageHeight),
                    GifHeaderDirectory => (GifHeaderDirectory.TagImageWidth, GifHeaderDirectory.TagImageHeight),
                    WebPDirectory => (WebPDirectory.TagImageWidth, WebPDirectory.TagImageHeight),
                    _ => (-1, -1)
                };
                if (widthTag >= 0 && directory.TryGetInt32(widthTag, out var width) &&
                    directory.TryGetInt32(heightTag, out var height) && width > 0 && height > 0)
                    return new ImageDimensions(width, height);
            }
            return null;
        }

        public async Task<ImageDimensions?> ProbeAsync(string url, CancellationToken cancellationToken = default)
        {
            try
            {
                using var resp = await _httpClient.GetAsync(url, cancellationToken);
                if (!resp.IsSuccessStatusCode)
                    return null;

                return Measure(await resp.Content.ReadAsByteArrayAsync(cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException && ex is not StackOverflowException)
            {
                _logger.LogDebug(ex, "Failed to measure image dimensions for cover {Url}", url);
                return null;
            }
        }
    }
}
