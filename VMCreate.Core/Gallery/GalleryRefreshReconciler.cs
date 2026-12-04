using System;
using System.Collections.Generic;
using System.Linq;

namespace VMCreate.Gallery
{
    /// <summary>
    /// Decides which cached gallery items a finished refresh has made stale.
    /// <para>
    /// The GUI shows the cache first and merges fresh items in by
    /// (Name, DiskUri). An item whose URL or versioned name changed upstream
    /// arrives under a new key, so without this step the cached copy stays
    /// next to the fresh one and is written back to the cache on every launch
    /// (two Omarchy cards after its ISO was renamed).
    /// </para>
    /// </summary>
    public static class GalleryRefreshReconciler
    {
        /// <summary>
        /// Returns the items in <paramref name="current"/> that the refresh did
        /// not confirm and that should be removed.
        /// </summary>
        /// <param name="current">Everything currently listed: cache plus refresh.</param>
        /// <param name="confirmedKeys">(Name, DiskUri) of every item the refresh delivered.</param>
        /// <param name="failedLoaders">Loaders that failed, timed out or returned nothing.</param>
        /// <remarks>
        /// An unconfirmed item is kept when its loader failed, because that is
        /// what the cache is for. An item from a cache written before
        /// <see cref="GalleryItem.SourceLoader"/> existed can't be attributed;
        /// it is dropped when the refresh delivered anything at all, so a
        /// fully offline launch keeps the whole cache.
        /// </remarks>
        public static List<GalleryItem> FindStale(
            IEnumerable<GalleryItem> current,
            IReadOnlySet<(string Name, string DiskUri)> confirmedKeys,
            IEnumerable<string> failedLoaders)
        {
            ArgumentNullException.ThrowIfNull(current);
            ArgumentNullException.ThrowIfNull(confirmedKeys);
            ArgumentNullException.ThrowIfNull(failedLoaders);

            var failed = new HashSet<string>(failedLoaders, StringComparer.Ordinal);
            bool refreshDelivered = confirmedKeys.Count > 0;

            return current
                .Where(item => item.Name != null && item.DiskUri != null)
                .Where(item => !confirmedKeys.Contains((item.Name, item.DiskUri)))
                .Where(item => item.SourceLoader is { } loader
                    ? !failed.Contains(loader)
                    : refreshDelivered)
                .ToList();
        }
    }
}
