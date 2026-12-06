using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using VMCreate;

namespace VMCreate.Tests.GalleryTests
{
    /// <summary>
    /// Tests for <see cref="LinuxDistro"/> gating: the
    /// <see cref="LinuxDistroExtensions.SupportsWayrdp(LinuxDistro)"/> family
    /// and the <see cref="GalleryItem.LinuxDistro"/> hint used for
    /// pre-deployment UI gating.
    /// </summary>
    [TestClass]
    public sealed class LinuxDistroTests
    {
        [TestMethod]
        public void SupportsWayrdp_TrueForDebAndPacmanFamilyDistros()
        {
            // wayrdp links FreeRDP 3: libfreerdp3 on the Debian lineage, the
            // freerdp package on the Arch lineage.
            Assert.IsTrue(LinuxDistro.Ubuntu.SupportsWayrdp());
            Assert.IsTrue(LinuxDistro.Debian.SupportsWayrdp());
            Assert.IsTrue(LinuxDistro.Parrot.SupportsWayrdp());
            Assert.IsTrue(LinuxDistro.Kali.SupportsWayrdp());
            Assert.IsTrue(LinuxDistro.Arch.SupportsWayrdp());
        }

        [TestMethod]
        public void SupportsWayrdp_FalseForRpmNixAndUnknown()
        {
            Assert.IsFalse(LinuxDistro.Fedora.SupportsWayrdp());
            Assert.IsFalse(LinuxDistro.OpenSuse.SupportsWayrdp());
            Assert.IsFalse(LinuxDistro.Rocky.SupportsWayrdp());
            // Declarative distro: no package-manager install path possible.
            Assert.IsFalse(LinuxDistro.NixOs.SupportsWayrdp());
            Assert.IsFalse(LinuxDistro.Unknown.SupportsWayrdp());
        }

        [TestMethod]
        public void GalleryItem_LinuxDistro_DefaultsToUnknown()
        {
            var item = new GalleryItem();
            Assert.AreEqual(LinuxDistro.Unknown, item.LinuxDistro);
        }

        [TestMethod]
        public void WayrdpDesktopBackends_OnlyOnWayrdpDistros()
        {
            // The KDE and GNOME backends are validated on a subset of the
            // distros wayrdp installs on.
            foreach (LinuxDistro distro in Enum.GetValues(typeof(LinuxDistro)))
            {
                if (distro.SupportsWayrdpKde() || distro.SupportsWayrdpGnome())
                    Assert.IsTrue(distro.SupportsWayrdp(), $"{distro}");
            }
        }

        [TestMethod]
        public void GalleryItem_SupportsWayrdp_NullSafe()
        {
            GalleryItem? item = null;
            Assert.IsFalse(item.SupportsWayrdp());
            item = new GalleryItem { LinuxDistro = LinuxDistro.Arch, Tags = new List<string> { "omarchy" } };
            Assert.IsTrue(item.SupportsWayrdp());
        }

        [TestMethod]
        public void GalleryItem_SupportsWayrdp_OmarchyOrValidatedDistros()
        {
            // wayrdp serves Hyprland (Omarchy, wlroots backend) and KDE /
            // GNOME on its validated distros (Kali, Parrot, Arch). Other
            // wayrdp-capable distros are not targets without the omarchy tag.
            Assert.IsTrue(new GalleryItem { LinuxDistro = LinuxDistro.Kali }.SupportsWayrdp());
            Assert.IsTrue(new GalleryItem { LinuxDistro = LinuxDistro.Parrot }.SupportsWayrdp());
            Assert.IsTrue(new GalleryItem { LinuxDistro = LinuxDistro.Arch, Tags = new List<string> { "omarchy" } }.SupportsWayrdp());
            Assert.IsTrue(new GalleryItem { LinuxDistro = LinuxDistro.Arch }.SupportsWayrdp(),
                "BlackArch's KDE and GNOME desktops (Plasma 6.8, GNOME 51)");
            Assert.IsFalse(new GalleryItem { LinuxDistro = LinuxDistro.Debian }.SupportsWayrdp());
            Assert.IsFalse(new GalleryItem { LinuxDistro = LinuxDistro.Ubuntu }.SupportsWayrdp());
            Assert.IsFalse(((GalleryItem?)null).SupportsWayrdp());
            Assert.IsFalse(new GalleryItem { LinuxDistro = LinuxDistro.Fedora, Tags = new List<string> { "omarchy" } }.SupportsWayrdp(),
                "the distro must still be wayrdp-capable");
        }
    }
}