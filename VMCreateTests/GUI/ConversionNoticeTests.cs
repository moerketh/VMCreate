using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;

namespace VMCreate.Tests.GUI
{
    /// <summary>
    /// The yellow "Conversion required" banner on the Configure and Customize
    /// pages: only disk images that are converted to VHDX show it. An ISO
    /// (Omarchy, Kali's installer) installs onto a new VHDX, so it showed a
    /// banner about a conversion that never happens.
    /// </summary>
    [TestClass]
    public sealed class ConversionNoticeTests
    {
        private static (bool Settings, bool Customize) Notice(GalleryItem item)
        {
            var wizardData = new WizardData { SelectedItem = item };
            var settings = new VmSettingsPageViewModel(wizardData, NullLogger.Instance);
            var customize = new VmCustomizationPageViewModel(
                wizardData, NullLogger.Instance, Enumerable.Empty<IConfigurableCustomizationStep>());
            return (settings.ShowConversionNotice, customize.ShowConversionNotice);
        }

        [DataTestMethod]
        [DataRow("https://iso.omarchy.org/omarchy-4.6.0.iso")]
        [DataRow("https://cdimage.kali.org/kali-2026.4/kali-linux-2026.4-installer-amd64.iso")]
        public void IsoInstaller_ShowsNoConversionNotice(string uri)
        {
            var (settings, customize) = Notice(new GalleryItem { Name = "Installer", DiskUri = uri });
            Assert.IsFalse(settings, "Configure page");
            Assert.IsFalse(customize, "Customize page");
        }

        [DataTestMethod]
        [DataRow("https://example.com/kali-2026.4.qcow2")]
        [DataRow("https://example.com/remnux.vmdk")]
        [DataRow("https://example.com/disk.vhd")]
        public void ConvertedDiskImage_ShowsTheNotice(string uri)
        {
            var (settings, customize) = Notice(new GalleryItem { Name = "Disk", DiskUri = uri });
            Assert.IsTrue(settings, "Configure page");
            Assert.IsTrue(customize, "Customize page");
        }

        [TestMethod]
        public void Vhdx_ShowsNoNotice()
        {
            var (settings, customize) = Notice(new GalleryItem { Name = "Disk", DiskUri = "https://example.com/disk.vhdx" });
            Assert.IsFalse(settings);
            Assert.IsFalse(customize);
        }

        [TestMethod]
        public void DisklessImage_ShowsNoNotice()
        {
            var (settings, customize) = Notice(new GalleryItem { Name = "Live", DiskUri = "https://example.com/live.iso", IsDiskless = true });
            Assert.IsFalse(settings);
            Assert.IsFalse(customize);
        }

        [TestMethod]
        public void IsoInstaller_StillAsksForADiskSize()
        {
            // The banner goes; the disk-size section an ISO install needs stays.
            var vm = new VmSettingsPageViewModel(
                new WizardData { SelectedItem = new GalleryItem { Name = "Omarchy", DiskUri = "https://iso.omarchy.org/omarchy-4.6.0.iso" } },
                NullLogger.Instance);
            Assert.IsTrue(vm.ShowDiskSizeSection);
        }
    }
}
