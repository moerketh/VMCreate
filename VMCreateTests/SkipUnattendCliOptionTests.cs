using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.CommandLine;
using System.Linq;
using VMCreate.CLI.Commands;

namespace VMCreate.Tests
{
    /// <summary>
    /// Pins the <c>--skip-unattend</c> flag's parse-level contract and default.
    /// </summary>
    [TestClass]
    public sealed class SkipUnattendCliOptionTests
    {
        private static bool ParseSkipUnattend(params string[] args)
        {
            var cmd = CreateCommand.Build(new ServiceCollection().BuildServiceProvider());
            var option = (Option<bool>)cmd.Options.Single(o => o.Name == "--skip-unattend");
            var parse = cmd.Parse(args);
            Assert.AreEqual(0, parse.Errors.Count);
            return parse.GetValue(option);
        }

        [TestMethod]
        public void SkipUnattend_OmittedLeavesUnattendEnabled()
        {
            Assert.IsFalse(ParseSkipUnattend("--image", "kali"));
            Assert.IsFalse(new VmCustomizations().SkipUnattend, "GUI and CLI default: perform unattend injection on Windows images");
        }

        [TestMethod]
        public void SkipUnattend_FlagOptsOut()
        {
            Assert.IsTrue(ParseSkipUnattend("--image", "kali", "--skip-unattend"));
        }
    }
}
