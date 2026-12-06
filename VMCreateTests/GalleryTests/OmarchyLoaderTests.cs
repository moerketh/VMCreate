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

            Assert.AreEqual("Omarchy", item.Name, "one item; the version lives in the release switcher");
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
            // the "Show manual-install ISOs" toggle despite being ISO media,
            // and the gallery labels it an unattended install.
            Assert.IsTrue(item.HasUnattendedInstallPath);
            Assert.AreEqual("unattended install", item.DeploySemantics);
        }

        [TestMethod]
        public async Task LoadGalleryItems_StripsLeadingVFromTag()
        {
            var factory = FactoryFor(_ => Json(
                """{"tag_name":"v5.1.0","published_at":"2027-01-01T00:00:00Z","assets":[]}"""));

            var items = await new Omarchy(factory).LoadGalleryItems();

            Assert.AreEqual("https://iso.omarchy.org/omarchy-5.1.0-x86.iso", items[0].DiskUri);
        }

        private const string Releases = """
            [
              {"tag_name":"v4.6.0-rc3","prerelease":true,"draft":false,"published_at":"2026-12-02T19:47:11Z"},
              {"tag_name":"v4.6.0-rc2","prerelease":true,"draft":false,"published_at":"2026-12-01T00:14:23Z"},
              {"tag_name":"v4.5.0","prerelease":false,"draft":false,"published_at":"2026-11-05T05:36:53Z"},
              {"tag_name":"v4.5.0-rc3","prerelease":true,"draft":false,"published_at":"2026-11-02T07:15:22Z"}
            ]
            """;

        private const string Latest450 = """{"tag_name":"v4.5.0","published_at":"2026-11-05T05:36:53Z"}""";

        /// <summary>releases/latest, the releases list, and HEAD probes answered by <paramref name="head"/>.</summary>
        private static IHttpClientFactory ReleasesFactory(string releases, Func<string, HttpStatusCode> head)
            => FactoryFor(req =>
            {
                string uri = req.RequestUri!.ToString();
                if (req.Method == HttpMethod.Head)
                    return new HttpResponseMessage(head(uri));
                return Json(uri.Contains("/releases/latest", StringComparison.Ordinal) ? Latest450 : releases);
            });

        [TestMethod]
        public async Task LoadGalleryItems_NewerPrerelease_IsOfferedAsSecondRelease()
        {
            var item = (await new Omarchy(ReleasesFactory(Releases, _ => HttpStatusCode.OK)).LoadGalleryItems())[0];

            Assert.AreEqual("4.5.0", item.Version, "the item itself is the stable release");
            Assert.AreEqual(2, item.ReleaseVariants!.Count);
            var stable = item.FindReleaseVariant(null)!;
            Assert.AreEqual("stable", stable.Id);
            Assert.AreEqual(item.DiskUri, stable.DiskUri);

            var pre = item.FindReleaseVariant("prerelease")!;
            Assert.AreEqual("4.6.0-rc3", pre.Version, "the newest pre-release");
            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.6.0-rc3-x86.iso", pre.DiskUri);
            Assert.AreEqual("https://iso.omarchy.org/omarchy-4.6.0-rc3-x86.iso.sha256", pre.ChecksumUri);
            Assert.IsFalse(pre.IsDefault);

            var resolved = item.ResolveRelease("prerelease")!;
            Assert.AreEqual(pre.DiskUri, resolved.DiskUri);
            Assert.IsTrue(resolved.HasUnattendedInstallPath, "the cidata install path survives resolution");
            Assert.AreEqual("unattended install", resolved.DeploySemantics);
            CollectionAssert.Contains(resolved.Tags, "omarchy", "the Omarchy-only steps still apply");
        }

        [TestMethod]
        public async Task LoadGalleryItems_PrereleaseOlderThanStable_IsNotOffered()
        {
            // After 4.5.0 shipped, its own release candidates are history.
            const string releases = """
                [
                  {"tag_name":"v4.5.0","prerelease":false,"draft":false,"published_at":"2026-11-05T05:36:53Z"},
                  {"tag_name":"v4.5.0-rc3","prerelease":true,"draft":false,"published_at":"2026-11-02T07:15:22Z"}
                ]
                """;
            var item = (await new Omarchy(ReleasesFactory(releases, _ => HttpStatusCode.OK)).LoadGalleryItems())[0];

            Assert.AreEqual(1, item.ReleaseVariants!.Count);
            Assert.AreEqual("stable", item.ReleaseVariants[0].Id);
        }

        [TestMethod]
        public async Task LoadGalleryItems_PrereleaseWithoutIso_IsNotOffered()
        {
            var item = (await new Omarchy(ReleasesFactory(Releases,
                uri => uri.Contains("rc3", StringComparison.Ordinal) ? HttpStatusCode.NotFound : HttpStatusCode.OK))
                .LoadGalleryItems())[0];

            Assert.IsNull(item.FindReleaseVariant("prerelease"));
        }

        [TestMethod]
        public async Task LoadGalleryItems_ReleasesListFails_StillLoadsStable()
        {
            var factory = FactoryFor(req =>
            {
                string uri = req.RequestUri!.ToString();
                if (req.Method == HttpMethod.Head) return new HttpResponseMessage(HttpStatusCode.OK);
                return uri.Contains("/releases/latest", StringComparison.Ordinal)
                    ? Json(Latest450)
                    : new HttpResponseMessage(HttpStatusCode.Forbidden); // rate limited
            });

            var item = (await new Omarchy(factory).LoadGalleryItems())[0];

            Assert.AreEqual("4.5.0", item.Version);
            Assert.AreEqual(1, item.ReleaseVariants!.Count);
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
