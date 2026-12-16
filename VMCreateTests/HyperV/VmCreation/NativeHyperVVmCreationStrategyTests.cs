using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VMCreate;
using VMCreate.HyperV.VmCreation;
using VMCreate.MediaHandlers;

namespace VMCreate.Tests.HyperV.VmCreation
{
    [TestClass]
    public sealed class NativeHyperVVmCreationStrategyTests
    {
        // Fixture fields — assigned in [TestInitialize] Setup() before every test.
        private Mock<IVmLifecycleManager> _lifecycleManager = null!;
        private Mock<IVmDiskManager> _diskManager = null!;
        private Mock<IVmBootManager> _bootManager = null!;
        private Mock<IVmNetworkManager> _networkManager = null!;
        private Mock<IVmConfigManager> _configManager = null!;
        private Mock<IGuestShellFactory> _guestShellFactory = null!;
        private Mock<IUnattendInjector> _unattendInjector = null!;
        private Mock<IPostBootCustomizationService> _postBootService = null!;
        private NativeHyperVVmCreationStrategy _strategy = null!;
        private VmSettings _vmSettings = null!;
        private VmDeploymentPlan _plan = null!;
        private VmCustomizations _customizations = null!;
        private GalleryItem _item = null!;
        private string _mediaPath = null!;

        [TestInitialize]
        public void Setup()
        {
            _lifecycleManager = new Mock<IVmLifecycleManager>();
            _diskManager = new Mock<IVmDiskManager>();
            _bootManager = new Mock<IVmBootManager>();
            _networkManager = new Mock<IVmNetworkManager>();
            _configManager = new Mock<IVmConfigManager>();
            _guestShellFactory = new Mock<IGuestShellFactory>();
            _unattendInjector = new Mock<IUnattendInjector>();
            _postBootService = new Mock<IPostBootCustomizationService>();

            _vmSettings = new VmSettings { VMName = "TestVM", MemoryInMB = 4096 };
            _plan = VmDeploymentPlan.FromSettings(_vmSettings);
            _customizations = new VmCustomizations();
            _item = new GalleryItem { Name = "TestImage", IsNativeHyperV = true };
            _mediaPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vhdx");

            File.WriteAllBytes(_mediaPath, new byte[0]);

            _strategy = new NativeHyperVVmCreationStrategy(
                _lifecycleManager.Object,
                _diskManager.Object,
                _bootManager.Object,
                _networkManager.Object,
                _configManager.Object,
                _guestShellFactory.Object,
                _unattendInjector.Object,
                _postBootService.Object,
                new Mock<ILogger<NativeHyperVVmCreationStrategy>>().Object,
                Mock.Of<IVmPathService>(s => s.DefaultVmPath == @"C:\Hyper-V"),
                new PostBootStepPlanner(new ICustomizationStep[] { new DisableDefenderStep() }));

            var shell = new Mock<IGuestShell>();
            shell.Setup(s => s.WaitForReadyAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
            _guestShellFactory.Setup(f => f.CreateForWindows(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
                .Returns(shell.Object);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { File.Delete(_mediaPath); } catch { }
        }

        [TestMethod]
        public void CanHandle_ReturnsTrue_WhenNativeHyperV()
        {
            Assert.IsTrue(_strategy.CanHandle(new GalleryItem { IsNativeHyperV = true }, DiskImageFormat.Vhdx));
        }

        [TestMethod]
        public void CanHandle_ReturnsFalse_WhenNotNativeHyperV()
        {
            Assert.IsFalse(_strategy.CanHandle(new GalleryItem { IsNativeHyperV = false }, DiskImageFormat.Vhdx));
        }

        [TestMethod]
        public async Task CreateVMAsync_CreatesVmSkeleton_Windows()
        {
            _item.IsWindows = true;
            _unattendInjector.Setup(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            await ExecuteAsync();

            _lifecycleManager.Verify(h => h.CreateVMAsync(_plan, @"C:\Hyper-V", 2, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task CreateVMAsync_ClearsReadOnlyFlag_Windows()
        {
            _item.IsWindows = true;
            _unattendInjector.Setup(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            File.SetAttributes(_mediaPath, FileAttributes.ReadOnly);

            await ExecuteAsync();

            Assert.IsFalse(File.GetAttributes(_mediaPath).HasFlag(FileAttributes.ReadOnly));
        }

        [TestMethod]
        public async Task CreateVMAsync_AttachesExistingHardDrive()
        {
            await ExecuteAsync();

            _diskManager.Verify(h => h.AddExistingHardDrive(_plan, _mediaPath, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task CreateVMAsync_SetsBootToHardDrive()
        {
            await ExecuteAsync();

            _bootManager.Verify(h => h.SetFirstBootToHardDrive(_plan, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task CreateVMAsync_SetsEnhancedSessionTransportBeforeFirstStart()
        {
            // Hyper-V only polls the guest's Enhanced Session listener on a
            // worker STARTED with the HvSocket transport; setting it on a
            // running VM leaves Enhanced Session unavailable until a restart.
            var calls = new List<string>();
            _configManager.Setup(c => c.SetEnhancedSession(_plan, It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("SetEnhancedSession")).Returns(Task.CompletedTask);
            _lifecycleManager.Setup(l => l.StartVM(_plan, It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("StartVM")).Returns(Task.CompletedTask);

            await ExecuteAsync();

            CollectionAssert.Contains(calls, "SetEnhancedSession");
            Assert.AreEqual("SetEnhancedSession", calls[0],
                $"the transport must be set before the first StartVM (calls: {string.Join(", ", calls)})");
        }

        [TestMethod]
        public async Task CreateVMAsync_UsesVmBusTransport_Windows()
        {
            // Windows guests serve Enhanced Session over VMBus only: on an
            // HvSocket worker EnhancedSessionModeState stays 6 (no listener),
            // even when the gallery item asks for HvSocket.
            _item.IsWindows = true;
            _plan = _plan with { EnhancedSessionTransportType = "HvSocket" };
            _unattendInjector.Setup(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            var calls = new List<string>();
            _configManager.Setup(c => c.SetEnhancedSession(It.IsAny<VmDeploymentPlan>(), It.IsAny<CancellationToken>()))
                .Callback<VmDeploymentPlan, CancellationToken>((p, _) => calls.Add("SetEnhancedSession:" + p.EnhancedSessionTransportType))
                .Returns(Task.CompletedTask);
            _lifecycleManager.Setup(l => l.StartVM(It.IsAny<VmDeploymentPlan>(), It.IsAny<CancellationToken>()))
                .Callback(() => calls.Add("StartVM")).Returns(Task.CompletedTask);

            await ExecuteAsync();

            CollectionAssert.AreEqual(new[] { "SetEnhancedSession:VMBus", "StartVM" }, calls);
        }

        [TestMethod]
        public async Task CreateVMAsync_KeepsItemTransport_Linux()
        {
            _item.IsWindows = false;
            _plan = _plan with { EnhancedSessionTransportType = "HvSocket" };

            await ExecuteAsync();

            _configManager.Verify(c => c.SetEnhancedSession(
                It.Is<VmDeploymentPlan>(p => p.EnhancedSessionTransportType == "HvSocket"),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task CreateVMAsync_Throws_WhenUnattendInjectionFails_Windows()
        {
            _item.IsWindows = true;
            _unattendInjector.Setup(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);

            bool threw = false;
            try
            {
                await ExecuteAsync();
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }

            Assert.IsTrue(threw, "Expected InvalidOperationException when unattend injection fails.");
        }

        [TestMethod]
        public async Task CreateVMAsync_DisablesDefenderOffline_WhenTheOptionIsTicked_Windows()
        {
            _item.IsWindows = true;
            _customizations.DistributionOptions.Add(new DistributionOptionSelection { Name = "Disable Microsoft Defender", IsEnabled = true });
            UnattendOptions? captured = null;
            _unattendInjector.Setup(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()))
                .Callback<string, UnattendOptions, CancellationToken>((_, o, _) => captured = o)
                .ReturnsAsync(true);

            await ExecuteAsync();

            Assert.IsNotNull(captured);
            Assert.IsTrue(captured.DisableDefender);
            Assert.IsFalse(captured.DisableWindowsUpdate);
        }

        [TestMethod]
        public async Task CreateVMAsync_LeavesDefenderOn_WhenTheOptionIsNotTicked_Windows()
        {
            // Defender used to be disabled for every injected image; now only
            // when a planned step asks for it.
            _item.IsWindows = true;
            UnattendOptions? captured = null;
            _unattendInjector.Setup(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()))
                .Callback<string, UnattendOptions, CancellationToken>((_, o, _) => captured = o)
                .ReturnsAsync(true);

            await ExecuteAsync();

            Assert.IsNotNull(captured);
            Assert.IsFalse(captured.DisableDefender);
            Assert.IsFalse(captured.DisableWindowsUpdate);
        }

        [TestMethod]
        public async Task CreateVMAsync_ProvisionsTheItemsAccount_AndUsesItForPowerShellDirect_Windows()
        {
            _item.IsWindows = true;
            _item.InitialUsername = "flare";
            _item.InitialPassword = "flare-pw";
            UnattendOptions? captured = null;
            _unattendInjector.Setup(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()))
                .Callback<string, UnattendOptions, CancellationToken>((_, o, _) => captured = o)
                .ReturnsAsync(true);

            await ExecuteAsync();

            Assert.AreEqual("flare", captured?.Username);
            Assert.AreEqual("flare-pw", captured?.Password);
            _guestShellFactory.Verify(f => f.CreateForWindows(It.IsAny<string>(), "flare", "flare-pw"), Times.Once);
        }

        [TestMethod]
        public async Task CreateVMAsync_FallsBackToTheDefaultAccount_WhenTheItemNamesNone_Windows()
        {
            _item.IsWindows = true;
            UnattendOptions? captured = null;
            _unattendInjector.Setup(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()))
                .Callback<string, UnattendOptions, CancellationToken>((_, o, _) => captured = o)
                .ReturnsAsync(true);

            await ExecuteAsync();

            Assert.AreEqual(UnattendOptions.DefaultUsername, captured?.Username);
            _guestShellFactory.Verify(f => f.CreateForWindows(It.IsAny<string>(),
                UnattendOptions.DefaultUsername, UnattendOptions.DefaultPassword), Times.Once);
        }

        [TestMethod]
        public async Task CreateVMAsync_SkipsUnattendInjection_WhenSkipUnattendRequested_Windows()
        {
            _item.IsWindows = true;
            _customizations.SkipUnattend = true;

            await ExecuteAsync();

            _unattendInjector.Verify(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()), Times.Never);
            _diskManager.Verify(h => h.AddExistingHardDrive(_plan, _mediaPath, It.IsAny<CancellationToken>()), Times.Once);
        }

        [TestMethod]
        public async Task CreateVMAsync_StillClearsReadOnlyFlag_WhenSkipUnattendRequested_Windows()
        {
            _item.IsWindows = true;
            _customizations.SkipUnattend = true;
            File.SetAttributes(_mediaPath, FileAttributes.ReadOnly);

            await ExecuteAsync();

            Assert.IsFalse(File.GetAttributes(_mediaPath).HasFlag(FileAttributes.ReadOnly));
        }

        [TestMethod]
        public async Task CreateVMAsync_DoesNotInjectUnattend_Linux()
        {
            _item.IsWindows = false;

            await ExecuteAsync();

            _unattendInjector.Verify(u => u.InjectAsync(It.IsAny<string>(), It.IsAny<UnattendOptions>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task CreateVMAsync_UsesPreparedMediaPath_NotOriginalSourceFile()
        {
            string originalSourceFile = Path.Combine(Path.GetTempPath(), "original-downloaded.vhdx");
            string preparedMediaPath = Path.Combine(Path.GetTempPath(), $"prepared-{Guid.NewGuid():N}.vhdx");
            File.WriteAllBytes(preparedMediaPath, new byte[0]);

            var context = new VmCreationContext(
                _plan,
                _customizations,
                originalSourceFile,
                _item,
                new MediaPreparationResult(preparedMediaPath, 2),
                CancellationToken.None,
                new Progress<CreateVMProgressInfo>());

            await _strategy.CreateVMAsync(context);

            _diskManager.Verify(h => h.AddExistingHardDrive(_plan, preparedMediaPath, It.IsAny<CancellationToken>()), Times.Once);
            _diskManager.Verify(h => h.AddExistingHardDrive(_plan, originalSourceFile, It.IsAny<CancellationToken>()), Times.Never);

            try { File.Delete(preparedMediaPath); } catch { }
        }

        [TestMethod]
        public async Task CreateVMAsync_MultiDiskAppliance_AttachesBootDiskFirstThenDataDisks()
        {
            // GNS3 VM layout: the media handler picked the boot disk and renamed
            // it; the data disk was extracted next to it in the VM's own folder.
            string vmDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), _plan.VmName);
            Directory.CreateDirectory(vmDir);
            try
            {
                string bootDisk = Path.Combine(vmDir, _plan.VmName + ".vhdx");
                string dataDisk = Path.Combine(vmDir, "gns3vm-disk2.vhdx");
                File.WriteAllBytes(bootDisk, new byte[0]);
                File.WriteAllBytes(dataDisk, new byte[0]);

                await _strategy.CreateVMAsync(new VmCreationContext(
                    _plan, _customizations, bootDisk, _item,
                    new MediaPreparationResult(bootDisk, 2),
                    CancellationToken.None, new Progress<CreateVMProgressInfo>()));

                var attached = _diskManager.Invocations
                    .Where(i => i.Method.Name == nameof(IVmDiskManager.AddExistingHardDrive))
                    .Select(i => (string)i.Arguments[1])
                    .ToList();
                CollectionAssert.AreEqual(new[] { bootDisk, dataDisk }, attached);
            }
            finally
            {
                Directory.Delete(Path.GetDirectoryName(vmDir)!, true);
            }
        }

        [TestMethod]
        public void FindDataDisks_OutsideTheVmsOwnFolder_AttachesNothing()
        {
            // The media path's folder isn't named after the VM (here: %TEMP%),
            // so other .vhdx files there must never be attached.
            string stray = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vhdx");
            File.WriteAllBytes(stray, new byte[0]);
            try
            {
                Assert.AreEqual(0, NativeHyperVVmCreationStrategy.FindDataDisks(_plan, _mediaPath).Count);
            }
            finally
            {
                File.Delete(stray);
            }
        }

        private async Task ExecuteAsync()
        {
            var context = new VmCreationContext(
                _plan,
                _customizations,
                _mediaPath,
                _item,
                new MediaPreparationResult(_mediaPath, 2),
                CancellationToken.None,
                new Progress<CreateVMProgressInfo>());

            await _strategy.CreateVMAsync(context);
        }
    }
}
