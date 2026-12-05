using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VMCreate;

namespace VMCreateTests.HyperV.Vmbus
{
    [TestClass]
    public class LuksConsoleUnlockerTests
    {
        private const string Vm = "Omarchy 4.6";

        /// <summary>
        /// Plays back a scripted run of samples; after a typed line, the
        /// samples switch to whatever <see cref="AfterTyping"/> returns.
        /// </summary>
        private sealed class ScriptedConsole : IVmConsole
        {
            private readonly Queue<VmConsoleSample?> _samples;
            public ScriptedConsole(IEnumerable<VmConsoleSample?> samples) => _samples = new(samples);

            public List<string> Typed { get; } = new();
            public Func<int, IEnumerable<VmConsoleSample?>>? AfterTyping { get; init; }

            public Task<VmConsoleSample?> SampleAsync(string vmName, CancellationToken ct)
                => Task.FromResult(_samples.Count > 0 ? _samples.Dequeue() : null);

            public Task<ushort?> GetEnhancedSessionStateAsync(string vmName, CancellationToken ct)
                => Task.FromResult<ushort?>(null);

            public Task TypeLineAsync(string vmName, string text, CancellationToken ct)
            {
                Typed.Add(text);
                if (AfterTyping != null)
                {
                    _samples.Clear();
                    foreach (var s in AfterTyping(Typed.Count)) _samples.Enqueue(s);
                }
                return Task.CompletedTask;
            }
        }

        private static LuksConsoleUnlocker Unlocker(IVmConsole console) => new(console, NullLogger.Instance)
        {
            SampleInterval = TimeSpan.FromMilliseconds(1),
            StillSamples = 3,
            RetryAfter = TimeSpan.FromMilliseconds(200),
            BootedWithoutPrompt = TimeSpan.FromMilliseconds(100),
        };

        private static VmConsoleSample S(ulong onTime, bool hb, string screen) => new(onTime, hb, screen);

        /// <summary>The live installer: heartbeat OK, the screen moving, on-time growing.</summary>
        private static IEnumerable<VmConsoleSample?> Installer()
        {
            yield return S(1_000, false, "boot");
            yield return S(4_000, true, "install-10");
            yield return S(8_000, true, "install-50");
            yield return S(12_000, true, "install-90");
        }

        /// <summary>The installed system's first boot: a still unlock prompt, no heartbeat.</summary>
        private static IEnumerable<VmConsoleSample?> Prompt(ulong from = 100)
        {
            for (ulong t = from; t < from + 6_000; t += 1_000)
                yield return S(t, false, "prompt");
        }

        private static IEnumerable<VmConsoleSample?> Booted(ulong from = 20_000)
        {
            for (int i = 0; i < 5; i++)
                yield return S(from + (ulong)i * 1_000, true, "desktop" + i);
        }

        private static IEnumerable<VmConsoleSample?> Concat(params IEnumerable<VmConsoleSample?>[] parts)
        {
            foreach (var p in parts) foreach (var s in p) yield return s;
        }

        [TestMethod]
        public async Task Unlock_TypesOnceAtTheStillPromptAfterTheReboot()
        {
            var console = new ScriptedConsole(Concat(Installer(), Prompt()))
            {
                AfterTyping = _ => Booted(),
            };

            bool unlocked = await Unlocker(console).UnlockAfterInstallAsync(Vm, "omarchy", TimeSpan.FromSeconds(10), CancellationToken.None);

            Assert.IsTrue(unlocked);
            CollectionAssert.AreEqual(new[] { "omarchy" }, console.Typed);
        }

        [TestMethod]
        public async Task Unlock_NeverTypesIntoTheInstaller()
        {
            // A heartbeat-less, still screen before any reboot is still the
            // live installer (a pause, a splash): never typed into.
            var stillInstaller = new List<VmConsoleSample?>();
            for (ulong t = 1_000; t < 30_000; t += 1_000)
                stillInstaller.Add(S(t, false, "splash"));
            var console = new ScriptedConsole(stillInstaller);

            bool unlocked = await Unlocker(console).UnlockAfterInstallAsync(Vm, "omarchy", TimeSpan.FromMilliseconds(300), CancellationToken.None);

            Assert.IsFalse(unlocked);
            Assert.AreEqual(0, console.Typed.Count);
        }

        [TestMethod]
        public async Task Unlock_WaitsForTheScreenToSettle()
        {
            // The boot menu and kernel messages change the screen: no typing
            // until it has been still for StillSamples samples.
            var moving = new List<VmConsoleSample?>(Installer());
            for (ulong t = 100; t < 5_000; t += 1_000)
                moving.Add(S(t, false, "menu" + t));
            var console = new ScriptedConsole(Concat(moving, Prompt(6_000)))
            {
                AfterTyping = _ => Booted(),
            };

            bool unlocked = await Unlocker(console).UnlockAfterInstallAsync(Vm, "omarchy", TimeSpan.FromSeconds(10), CancellationToken.None);

            Assert.IsTrue(unlocked);
            Assert.AreEqual(1, console.Typed.Count);
        }

        [TestMethod]
        public async Task Unlock_RetriesWhenAnAttemptIsSwallowed()
        {
            // The first attempt leaves the prompt up (keys lost, as a whole
            // word sent at once was): type again once the retry delay passes.
            var console = new ScriptedConsole(Concat(Installer(), Prompt()))
            {
                AfterTyping = n => n == 1 ? Prompt(7_000).Concat(Prompt(13_000)).Concat(Prompt(19_000)).Concat(Prompt(25_000)) : Booted(40_000),
            };

            bool unlocked = await Unlocker(console).UnlockAfterInstallAsync(Vm, "omarchy", TimeSpan.FromSeconds(10), CancellationToken.None);

            Assert.IsTrue(unlocked);
            Assert.AreEqual(2, console.Typed.Count);
        }

        [TestMethod]
        public async Task Unlock_GivesUpAfterMaxAttempts()
        {
            var endlessPrompt = new List<VmConsoleSample?>();
            for (ulong t = 100; t < 400_000; t += 1_000)
                endlessPrompt.Add(S(t, false, "prompt"));
            var console = new ScriptedConsole(Concat(Installer(), endlessPrompt));
            var unlocker = new LuksConsoleUnlocker(console, NullLogger.Instance)
            {
                SampleInterval = TimeSpan.FromMilliseconds(1),
                RetryAfter = TimeSpan.Zero,
            };

            bool unlocked = await unlocker.UnlockAfterInstallAsync(Vm, "omarchy", TimeSpan.FromSeconds(30), CancellationToken.None);

            Assert.IsFalse(unlocked);
            Assert.AreEqual(LuksConsoleUnlocker.MaxAttempts, console.Typed.Count);
        }

        [TestMethod]
        public async Task Unlock_UnencryptedBoot_ReturnsWithoutTyping()
        {
            // After the reboot the heartbeat comes up by itself and stays:
            // there was no prompt to answer.
            var booted = new List<VmConsoleSample?>(Installer());
            for (ulong t = 100; t < 300_000; t += 1_000)
                booted.Add(S(t, true, "desktop"));
            var console = new ScriptedConsole(booted);

            bool unlocked = await Unlocker(console).UnlockAfterInstallAsync(Vm, "omarchy", TimeSpan.FromSeconds(10), CancellationToken.None);

            Assert.IsTrue(unlocked);
            Assert.AreEqual(0, console.Typed.Count);
        }

        [TestMethod]
        public async Task Unlock_ToleratesSamplesWhileTheVmIsBetweenStates()
        {
            // During the reboot the VM is briefly not running (null samples).
            var console = new ScriptedConsole(Concat(Installer(), new VmConsoleSample?[] { null, null }, Prompt()))
            {
                AfterTyping = _ => Booted(),
            };

            bool unlocked = await Unlocker(console).UnlockAfterInstallAsync(Vm, "omarchy", TimeSpan.FromSeconds(10), CancellationToken.None);

            Assert.IsTrue(unlocked);
            Assert.AreEqual(1, console.Typed.Count);
        }
    }
}
