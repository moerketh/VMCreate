using Microsoft.VisualStudio.TestTools.UnitTesting;
using VMCreate;
using VMCreate.CLI.Commands;

namespace VMCreate.Tests
{
    /// <summary>
    /// Pins the per-gallery-item minimum memory enforcement in the CLI create
    /// command: images that declare <see cref="GalleryItem.MinimumMemoryInMB"/>
    /// have their requested memory raised before VM creation.
    /// </summary>
    [TestClass]
    public sealed class CreateCommandMemoryTests
    {
        [TestMethod]
        public void ComputeEffectiveMemory_NoMinimum_KeepsRequestedValue()
        {
            var item = new GalleryItem { Name = "Ubuntu", DiskUri = "https://x/u.qcow2" };

            Assert.AreEqual(2048, CreateCommand.ComputeEffectiveMemory(item, 2048));
            Assert.AreEqual(4096, CreateCommand.ComputeEffectiveMemory(item, 4096));
        }

        [TestMethod]
        public void ComputeEffectiveMemory_RequestBelowMinimum_RaisesToMinimum()
        {
            var item = new GalleryItem
            {
                Name = "Elastic SIEM",
                DiskUri = "https://x/Rocky.vhdx.xz",
                MinimumMemoryInMB = 8192,
            };

            Assert.AreEqual(8192, CreateCommand.ComputeEffectiveMemory(item, 4096));
            Assert.AreEqual(8192, CreateCommand.ComputeEffectiveMemory(item, 8191));
        }

        [TestMethod]
        public void ComputeEffectiveMemory_RequestAtOrAboveMinimum_KeepsRequestedValue()
        {
            var item = new GalleryItem
            {
                Name = "Elastic SIEM",
                DiskUri = "https://x/Rocky.vhdx.xz",
                MinimumMemoryInMB = 8192,
            };

            Assert.AreEqual(8192, CreateCommand.ComputeEffectiveMemory(item, 8192));
            Assert.AreEqual(16384, CreateCommand.ComputeEffectiveMemory(item, 16384));
        }
    }
}
