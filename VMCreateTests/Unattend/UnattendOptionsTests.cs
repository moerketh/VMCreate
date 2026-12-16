using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using VMCreate.Gallery;

namespace VMCreate.Tests.Unattend
{
    [TestClass]
    public sealed class UnattendOptionsTests
    {
        private static readonly string UnattendXmlPath = Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory, "Unattend", "unattend.xml");

        [TestMethod]
        public void Argument_RoundTrips_ThroughTheElevatedChildsCommandLine()
        {
            var options = new UnattendOptions("windev", "p\"a ss<&>", DisableDefender: true, DisableWindowsUpdate: false);

            string argument = options.ToArgument();

            Assert.IsFalse(argument.Any(c => char.IsWhiteSpace(c) || c == '"'),
                "the argument is one unquoted command-line word");
            Assert.AreEqual(options, UnattendOptions.FromArgument(argument));
        }

        [TestMethod]
        public void FromArgument_RejectsGarbage()
        {
            Assert.ThrowsExactly<FormatException>(() => UnattendOptions.FromArgument("not base64!"));
            Assert.ThrowsExactly<FormatException>(() => UnattendOptions.FromArgument(Convert.ToBase64String(new byte[] { 0x7B, 0x7D })));
        }

        [TestMethod]
        public void ToString_NeverShowsThePassword()
        {
            var options = new UnattendOptions("windev", "hunter2", true, true);

            StringAssert.DoesNotMatch(options.ToString(), new System.Text.RegularExpressions.Regex("hunter2"));
        }

        [TestMethod]
        public void For_AsksForOfflineChanges_OnlyWhenAPlannedStepDoes()
        {
            var item = new GalleryItem { IsWindows = true };

            var none = UnattendOptions.For(item, Array.Empty<ICustomizationStep>());
            var defender = UnattendOptions.For(item, new ICustomizationStep[] { new DisableDefenderStep() });
            var flare = UnattendOptions.For(item, new ICustomizationStep[] { new FlareVmDisableDefenderStep(), new FlareVmDisableUpdatesStep() });

            Assert.IsFalse(none.DisableDefender || none.DisableWindowsUpdate);
            Assert.IsTrue(defender.DisableDefender);
            Assert.IsFalse(defender.DisableWindowsUpdate);
            Assert.IsTrue(flare.DisableDefender && flare.DisableWindowsUpdate,
                "FLARE VM keeps both offline changes it always had");
        }

        [TestMethod]
        public void Template_NamesNoAccount_AndRendersTheGivenOne()
        {
            string template = File.ReadAllText(UnattendXmlPath);
            Assert.IsFalse(template.Contains("flare", StringComparison.OrdinalIgnoreCase),
                "the account comes from the gallery item, not the template");

            string xml = UnattendInjector.RenderUnattend(template, new UnattendOptions("lab<1>", "p&w", false, false));

            XNamespace ns = "urn:schemas-microsoft-com:unattend";
            var doc = XDocument.Parse(xml);
            var account = doc.Descendants(ns + "LocalAccount").Single();
            Assert.AreEqual("lab<1>", account.Element(ns + "Name")?.Value);
            Assert.AreEqual("p&w", account.Element(ns + "Password")?.Element(ns + "Value")?.Value);
            Assert.AreEqual("lab<1>", doc.Descendants(ns + "AutoLogon").Single().Element(ns + "Username")?.Value);
            Assert.IsFalse(xml.Contains("{{"), "every placeholder is filled");
        }

        [TestMethod]
        public void MarkWindows11_MakesTheFeedImageAWindowsItem()
        {
            var win11 = new GalleryItem { Name = "Windows 11 dev environment", IsNativeHyperV = true };
            var msix = new GalleryItem { Name = "Windows 10 MSIX packaging environment", IsNativeHyperV = true };
            var ubuntu = new GalleryItem { Name = "Ubuntu 22.04 LTS" };

            foreach (var item in new[] { win11, msix, ubuntu })
                LoadFromMicrosoftURI.MarkWindows11(item);

            Assert.IsTrue(win11.IsWindows);
            Assert.AreEqual(UnattendOptions.DefaultUsername, win11.InitialUsername);
            Assert.AreEqual("MicrosoftWindows", win11.SecureBootTemplate);
            Assert.IsTrue(new DisableDefenderStep().IsVisibleFor(win11), "the Defender checkbox shows for Windows 11");
            Assert.IsFalse(msix.IsWindows);
            Assert.IsFalse(ubuntu.IsWindows);
        }
    }
}
