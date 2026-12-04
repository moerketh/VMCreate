using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using VMCreate;
using VMCreate.Gallery;

namespace VMCreate.Tests.GalleryTests
{
    /// <summary>
    /// Tests for the <see cref="Omarchy"/> gallery loader. The GitHub
    /// releases/latest response and the HEAD probes of the ISO mirror are
    /// mocked, so these tests need no network.
    /// </summary>
    [TestClass]
    public sealed class OmarchyLoaderTests
    {
        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };

        private static IHttpClientFactory FactoryFor(Func<HttpRequestMessage, HttpResponseMessage> send)
        {
            var handler = new FuncHandler(send);
            var mock = new Mock<IHttpClientFactory>();
            mock.Setup(f => f.CreateClient(It.IsAny<string>()))
                .Returns(() => new HttpClient(handler, disposeHandler: false));
            return mock.Object;
        }

        private sealed class FuncHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _send;
            public FuncHandler(Func<HttpRequestMessage, HttpResponseMessage> send) => _send = send;

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var response = _send(request);
                response.RequestMessage ??= request;
                return Task.FromResult(response);
            }
        }

        [TestMethod]
        public async Task LoadGalleryItems_LatestRelease_ProducesCidataReadyItem()
        {
            var factory = FactoryFor(_ => Json(
                """
                {"tag_name":"v4.0.4","published_at":"2026-09-15T21:39:29Z","assets":[]}
                """));

            var items = await new Omarchy(factory).LoadGalleryItems();

            Assert.AreEqual(1, items.Count);
            var item = items[0];

            Assert.AreEqual("Omarchy 4.0.4", item.Name);
            Assert.AreEqual("Security", item.Category);
            Assert.AreEqual(LinuxDistro.Arch, item.LinuxDistro);
            Assert.IsFalse(item.IsWindows);

            // ISO + GNU-format sha256 sidecar, both derived from the release tag.
            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.0.4-x86.iso", item.DiskUri);
            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.0.4-x86.iso.sha256", item.ChecksumUri);
            Assert.AreEqual("sha256", item.ChecksumAlgorithm);
            Assert.AreEqual("ISO", item.FileType);
            Assert.IsFalse(item.NeedsExtraction);

            // Credentials consumed by the cidata seed builder at deploy time.
            Assert.AreEqual("omarchy", item.InitialUsername);
            Assert.IsFalse(string.IsNullOrEmpty(item.InitialPassword));
            Assert.AreEqual("false", item.SecureBoot);
            Assert.AreEqual("4.0.4", item.Version);

            // Unattended via the cidata seed ISO, so it stays visible without
            // the "Show ISO installers" toggle despite being ISO media.
            Assert.IsTrue(item.HasUnattendedInstallPath);
        }

        [TestMethod]
        public async Task LoadGalleryItems_StripsLeadingVFromTag()
        {
            var factory = FactoryFor(_ => Json(
                """{"tag_name":"v5.1.0","published_at":"2027-01-01T00:00:00Z","assets":[]}"""));

            var items = await new Omarchy(factory).LoadGalleryItems();

            Assert.AreEqual("https://iso.omarchy.org/omarchy-5.1.0-x86.iso", items[0].DiskUri);
        }

        private const string Release450 = """{"tag_name":"v4.5.0","assets":[]}""";

        /// <summary>GitHub answers with the release; HEAD probes get <paramref name="head"/>.</summary>
        private static IHttpClientFactory MirrorFactory(Func<string, HttpResponseMessage> head, List<string>? probed = null)
            => FactoryFor(req =>
            {
                if (req.Method != HttpMethod.Head)
                    return Json(Release450);
                string uri = req.RequestUri!.ToString();
                probed?.Add(uri);
                return head(uri);
            });

        [TestMethod]
        public async Task LoadGalleryItems_PrefersCurrentX86Name_WhenMirrorHasIt()
        {
            // Upstream renamed the ISO in 4.5.0; the old name 404s for every release.
            var probed = new List<string>();
            var factory = MirrorFactory(_ => new HttpResponseMessage(HttpStatusCode.OK), probed);

            var item = (await new Omarchy(factory).LoadGalleryItems())[0];

            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.5.0-x86.iso", item.DiskUri);
            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.5.0-x86.iso.sha256", item.ChecksumUri);
            CollectionAssert.AreEqual(new[] { "https://iso.omarchy.org/omarchy-4.5.0-x86.iso" }, probed,
                "the first confirmed candidate ends the probing");
        }

        [TestMethod]
        public async Task LoadGalleryItems_FallsBackToLegacyName_WhenOnlyItExists()
        {
            var factory = MirrorFactory(uri => new HttpResponseMessage(
                uri.EndsWith("-x86.iso", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.OK));

            var item = (await new Omarchy(factory).LoadGalleryItems())[0];

            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.5.0.iso", item.DiskUri);
            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.5.0.iso.sha256", item.ChecksumUri);
        }

        [TestMethod]
        public async Task LoadGalleryItems_UsesCurrentName_WhenNoCandidateConfirmed()
        {
            var factory = MirrorFactory(_ => new HttpResponseMessage(HttpStatusCode.NotFound));

            var item = (await new Omarchy(factory).LoadGalleryItems())[0];

            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.5.0-x86.iso", item.DiskUri);
        }

        [TestMethod]
        public async Task LoadGalleryItems_StillListsItem_WhenMirrorUnreachable()
        {
            var factory = MirrorFactory(_ => throw new HttpRequestException("mirror down"));

            var items = await new Omarchy(factory).LoadGalleryItems();

            Assert.AreEqual(1, items.Count);
            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.5.0-x86.iso", items[0].DiskUri);
        }

        [TestMethod]
        public async Task BlackArchOmarchy_UsesTheSameResolvedIso()
        {
            var factory = MirrorFactory(uri => new HttpResponseMessage(
                uri.EndsWith("-x86.iso", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.OK));

            var item = (await new BlackArchOmarchy(factory).LoadGalleryItems())[0];

            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.5.0.iso", item.DiskUri);
        }

        [TestMethod]
        public async Task LoadGalleryItems_MissingTagName_Throws()
        {
            var factory = FactoryFor(_ => Json("""{"message":"Not Found"}"""));

            await Assert.ThrowsAsync<Exception>(() => new Omarchy(factory).LoadGalleryItems());
        }

        [TestMethod]
        public async Task LoadGalleryItems_ServerError_Throws()
        {
            var factory = FactoryFor(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
            {
                Content = new StringContent("boom")
            });

            await Assert.ThrowsAsync<HttpRequestException>(() => new Omarchy(factory).LoadGalleryItems());
        }
    }
}
