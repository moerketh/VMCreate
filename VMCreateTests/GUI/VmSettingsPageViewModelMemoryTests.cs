using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace VMCreate.Tests.GUI
{
    /// <summary>
    /// Memory-minimum tests for <see cref="VmSettingsPageViewModel"/>: the
    /// wizard clamps the default/user memory to the selected gallery item's
    /// declared minimum and refuses to proceed below it.
    /// </summary>
    [TestClass]
    public sealed class VmSettingsPageViewModelMemoryTests
    {
        private static VmSettingsPageViewModel Create(GalleryItem item, WizardData? wizardData = null)
        {
            wizardData ??= new WizardData { SelectedItem = item };
            return new VmSettingsPageViewModel(wizardData, NullLogger.Instance);
        }

        private static VmSettingsPageViewModel Create(GalleryItem item, out WizardData wizardData)
        {
            wizardData = new WizardData { SelectedItem = item };
            return new VmSettingsPageViewModel(wizardData, NullLogger.Instance);
        }

        private static GalleryItem ElasticSiem() => new()
        {
            Name = "Elastic SIEM",
            DiskUri = "https://x/Rocky.vhdx.xz",
            MinimumMemoryInMB = 8192,
        };

        private static GalleryItem PlainLinux() => new()
        {
            Name = "Ubuntu",
            DiskUri = "https://x/u.qcow2",
        };

        [TestMethod]
        public void Constructor_ItemWithoutMinimum_UsesDefaultMemory()
        {
            var vm = Create(PlainLinux());

            Assert.AreEqual(4096, vm.MemoryMB, "default VmSettings memory is 4096 MB");
            Assert.AreEqual(512, vm.MinimumMemoryMB, "no declared minimum falls back to the hard floor");
        }

        [TestMethod]
        public void Constructor_ItemWithMinimum_ClampsMemoryUp()
        {
            var vm = Create(ElasticSiem());

            Assert.AreEqual(8192, vm.MinimumMemoryMB);
            Assert.AreEqual(8192, vm.MemoryMB, "memory is raised to the gallery item's minimum");
            Assert.AreEqual("8 GB", vm.MemoryDisplay);
            Assert.AreEqual("8 GB", vm.MinimumMemoryDisplay);
        }

        [TestMethod]
        public void Constructor_UserMemoryAboveMinimum_PreservesUserValue()
        {
            // The cap depends on the host's RAM (12 GB on a GitHub runner), so
            // choose a value between the minimum and this host's cap.
            int userMemory = Math.Min(16384, Create(ElasticSiem()).MaxMemoryMB);
            if (userMemory <= 8192)
                Assert.Inconclusive($"This host caps VM memory at {userMemory} MB, not above Elastic SIEM's 8 GB minimum.");

            var wizardData = new WizardData { SelectedItem = ElasticSiem() };
            wizardData.Settings.MemoryInMB = userMemory;

            var vm = Create(ElasticSiem(), wizardData);

            Assert.AreEqual(userMemory, vm.MemoryMB, "user-chosen memory above the minimum is preserved");
        }

        [TestMethod]
        public void Next_MemoryBelowMinimum_FailsValidation()
        {
            var vm = Create(ElasticSiem(), out var wizardData);
            vm.MemoryMB = 4096;

            vm.NextCommand.Execute(null);

            Assert.IsTrue(vm.HasValidationError);
            StringAssert.Contains(vm.ValidationError, "Elastic SIEM requires at least 8 GB of memory");
        }

        [TestMethod]
        public void Next_MemoryAtMinimum_PassesValidation()
        {
            var vm = Create(ElasticSiem(), out var wizardData);

            vm.NextCommand.Execute(null);

            Assert.IsFalse(vm.HasValidationError);
            Assert.AreEqual(8192, wizardData.Settings.MemoryInMB);
        }
    }
}
