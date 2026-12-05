using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using VMCreate;

namespace VMCreateTests.HyperV.Vmbus
{
    [TestClass]
    public class UsKeysTests
    {
        [TestMethod]
        public void Lowercase_IsTheLetterKeyWithoutShift()
        {
            // The sequence that unlocked Omarchy 4.6's prompt: 'O','M',... unshifted.
            var keys = UsKeys.Map("omarchy");
            CollectionAssert.AreEqual(new uint[] { 'O', 'M', 'A', 'R', 'C', 'H', 'Y' }, Array.ConvertAll(keys, k => k.Vk));
            Assert.IsTrue(Array.TrueForAll(keys, k => !k.Shift));
        }

        [DataTestMethod]
        [DataRow('A', 0x41u, true)]
        [DataRow('7', 0x37u, false)]
        [DataRow('&', 0x37u, true)]
        [DataRow('-', 0xBDu, false)]
        [DataRow('_', 0xBDu, true)]
        [DataRow('\\', 0xDCu, false)]
        [DataRow('|', 0xDCu, true)]
        [DataRow('"', 0xDEu, true)]
        [DataRow('?', 0xBFu, true)]
        [DataRow(' ', 0x20u, false)]
        public void Symbols_UseUsKeyPositions(char c, uint vk, bool shift)
        {
            var key = UsKeys.Map(c.ToString())[0];
            Assert.AreEqual(vk, key.Vk);
            Assert.AreEqual(shift, key.Shift);
        }

        [TestMethod]
        public void NonAscii_IsRefused()
            => Assert.Throws<ArgumentException>(() => UsKeys.Map("pässword"));
    }
}
