using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VMCreate.Gallery;

namespace VMCreate.Tests.GalleryTests
{
    [TestClass]
    public sealed class GalleryRefreshReconcilerTests
    {
        private static GalleryItem Item(string name, string uri, string? loader) =>
            new() { Name = name, DiskUri = uri, SourceLoader = loader };

        private static HashSet<(string, string)> Keys(params GalleryItem[] items) =>
            items.Select(i => (i.Name, i.DiskUri)).ToHashSet();

        [TestMethod]
        public void FindStale_DropsCachedItemWhoseUriChanged()
        {
            // The Omarchy case: the ISO was renamed, so the fresh item has a
            // new DiskUri and the cached one is never matched or replaced.
            var cached = Item("Omarchy 4.5.0", "https://iso.omarchy.org/omarchy-4.5.0.iso", "Omarchy");
            var fresh = Item("Omarchy 4.5.0", "https://iso.omarchy.org/omarchy-4.5.0-x86.iso", "Omarchy");

            var stale = GalleryRefreshReconciler.FindStale(new[] { cached, fresh }, Keys(fresh), new string[0]);

            CollectionAssert.AreEqual(new[] { cached }, stale);
        }

        [TestMethod]
        public void FindStale_DropsCachedItemAfterVersionBump()
        {
            var cached = Item("Omarchy 4.4.0", "https://x/omarchy-4.4.0-x86.iso", "Omarchy");
            var fresh = Item("Omarchy 4.5.0", "https://x/omarchy-4.5.0-x86.iso", "Omarchy");

            var stale = GalleryRefreshReconciler.FindStale(new[] { cached, fresh }, Keys(fresh), new string[0]);

            CollectionAssert.AreEqual(new[] { cached }, stale);
        }

        [TestMethod]
        public void FindStale_KeepsCachedItem_WhenItsLoaderFailed()
        {
            // Offline or a timed-out source: the cache is what still shows it.
            var cached = Item("Ubuntu 24.04", "https://x/ubuntu.vhdx", "Ubuntu");
            var other = Item("Kali Linux", "https://x/kali.7z", "Kali");

            var stale = GalleryRefreshReconciler.FindStale(new[] { cached, other }, Keys(other), new[] { "Ubuntu" });

            Assert.AreEqual(0, stale.Count);
        }

        [TestMethod]
        public void FindStale_UnrelatedFailedLoader_DoesNotProtectOthers()
        {
            // LoadFromLocalJsonFile "fails" (returns nothing) on most machines;
            // that must not keep every stale item alive.
            var cached = Item("Omarchy 4.5.0", "https://x/omarchy-4.5.0.iso", "Omarchy");
            var fresh = Item("Omarchy 4.5.0", "https://x/omarchy-4.5.0-x86.iso", "Omarchy");

            var stale = GalleryRefreshReconciler.FindStale(new[] { cached, fresh }, Keys(fresh), new[] { "LoadFromLocalJsonFile" });

            CollectionAssert.AreEqual(new[] { cached }, stale);
        }

        [TestMethod]
        public void FindStale_LegacyCacheEntry_DroppedWhenRefreshDeliveredItems()
        {
            var legacy = Item("Omarchy 4.5.0", "https://x/omarchy-4.5.0.iso", loader: null);
            var fresh = Item("Omarchy 4.5.0", "https://x/omarchy-4.5.0-x86.iso", "Omarchy");

            var stale = GalleryRefreshReconciler.FindStale(new[] { legacy, fresh }, Keys(fresh), new[] { "LoadFromLocalJsonFile" });

            CollectionAssert.AreEqual(new[] { legacy }, stale);
        }

        [TestMethod]
        public void FindStale_FullyOfflineRefresh_KeepsWholeCache()
        {
            var legacy = Item("Omarchy 4.5.0", "https://x/omarchy-4.5.0.iso", loader: null);
            var stamped = Item("Kali Linux", "https://x/kali.7z", "Kali");

            var stale = GalleryRefreshReconciler.FindStale(
                new[] { legacy, stamped }, new HashSet<(string, string)>(), new[] { "Kali", "Omarchy" });

            Assert.AreEqual(0, stale.Count);
        }

        [TestMethod]
        public void FindStale_KeepsConfirmedItems()
        {
            var a = Item("A", "https://x/a", "L");
            var b = Item("B", "https://x/b", null);

            var stale = GalleryRefreshReconciler.FindStale(new[] { a, b }, Keys(a, b), new string[0]);

            Assert.AreEqual(0, stale.Count);
        }

        [TestMethod]
        public async Task AggregateLoader_StampsSourceLoader()
        {
            var aggregate = new AggregateGalleryLoader(
                NullLogger<AggregateGalleryLoader>.Instance, new IGalleryLoader[] { new StubLoader() });

            var items = await aggregate.LoadGalleryItems();

            Assert.AreEqual(nameof(StubLoader), items.Single().SourceLoader);
        }

        private sealed class StubLoader : IGalleryLoader
        {
            public Task<List<GalleryItem>> LoadGalleryItems(CancellationToken cancellationToken = default)
                => Task.FromResult(new List<GalleryItem> { new() { Name = "Stub", DiskUri = "https://x/stub.iso" } });
        }
    }
}
