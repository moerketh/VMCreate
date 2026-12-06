using System.Threading;
using System.Threading.Tasks;

namespace VMCreate
{
    /// <summary>
    /// Detects the <see cref="LinuxDistro"/> of a running guest VM by reading
    /// <c>/etc/os-release</c> over SSH. Used as a defensive re-check inside
    /// customization steps at execution time (the pre-deployment UI gates on the
    /// <see cref="GalleryItem.LinuxDistro"/> metadata hint instead, since no shell
    /// exists yet on the customization page). Each call re-queries the guest;
    /// there is no cross-step cache (the Auto resolver and the wayrdp install
    /// each read it once per deployment).
    /// </summary>
    public static class DistroDetector
    {
        /// <summary>
        /// Reads <c>/etc/os-release</c> on the guest and maps <c>ID</c> /
        /// <c>ID_LIKE</c> to a <see cref="LinuxDistro"/>. Returns
        /// <see cref="LinuxDistro.Unknown"/> when the guest is reachable and
        /// answers, but its release file is missing, empty, or names an
        /// unclassified distro (a genuine "not a supported distro" verdict).
        /// Returns <see langword="null"/> when the read itself failed — the
        /// command threw (SSH transport error, timeout) — meaning detection
        /// produced NO verdict and callers must not treat the result as a
        /// distro mismatch. Callers decide how to react (retry, abort with a
        /// transport-error message); this method never throws for non-canceled
        /// failures.
        /// </summary>
        public static async Task<LinuxDistro?> DetectAsync(IGuestShell shell, CancellationToken ct)
        {
            string release;
            try
            {
                release = await shell.RunCommandAsync(
                    "cat /etc/os-release 2>/dev/null", ct);
            }
            catch (System.OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }

            if (string.IsNullOrWhiteSpace(release))
                return LinuxDistro.Unknown;

            string id = ExtractField(release, "ID");
            string idLike = ExtractField(release, "ID_LIKE");

            return Classify(id, idLike);
        }

        private static string ExtractField(string osRelease, string field)
        {
            // Lines look like: ID=ubuntu   or   ID="debian"   or   ID_LIKE=debian
            foreach (var line in osRelease.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith(field + "="))
                {
                    var value = trimmed.Substring(field.Length + 1).Trim('"', '\'');
                    return value.ToLowerInvariant();
                }
            }
            return string.Empty;
        }

        /// <summary>
        /// Maps <c>os-release</c> ID / ID_LIKE values to a distro. Exposed for
        /// tests (the SSH path only adds transport around this mapping).
        /// </summary>
        internal static LinuxDistro ClassifyForTest(string id, string idLike) => Classify(id, string.IsNullOrEmpty(idLike) ? "" : idLike);

        private static LinuxDistro Classify(string id, string idLike)
        {
            // ALL exact-ID checks BEFORE any ID_LIKE fallback. Parrot ships
            // ID=parrot with ID_LIKE=debian; checking families per-distro
            // (ubuntu||like-ubuntu, then debian||like-debian, ...) made the
            // debian line match Parrot's ID_LIKE before the parrot line was
            // ever reached — the exact Parrot branch was unreachable.
            if (Is(id, "ubuntu")) return LinuxDistro.Ubuntu;
            if (Is(id, "debian")) return LinuxDistro.Debian;
            if (Is(id, "fedora")) return LinuxDistro.Fedora;
            if (Is(id, "rocky")) return LinuxDistro.Rocky;
            if (Is(id, "almalinux")) return LinuxDistro.Rocky;
            if (Is(id, "opensuse-tumbleweed") || Is(id, "opensuse-leap")
                || Is(id, "opensuse") || Is(id, "suse")) return LinuxDistro.OpenSuse;
            if (Is(id, "parrot")) return LinuxDistro.Parrot;
            if (Is(id, "kali")) return LinuxDistro.Kali;
            if (Is(id, "arch")) return LinuxDistro.Arch;
            // Athena OS: the installed Arch variant reports itself either by
            // its own ID or as plain Arch (ID_LIKE=arch handled below); the
            // Nix variant reports athenaos (live airootfs and installed hosts).
            if (Is(id, "athena")) return LinuxDistro.Arch;
            if (Is(id, "athenaos") || Is(id, "athena-nix")) return LinuxDistro.NixOs;
            if (Is(id, "nixos")) return LinuxDistro.NixOs;

            // ID_LIKE fallbacks for derivatives (e.g. Linux Mint has
            // ID=linuxmint ID_LIKE=ubuntu; Kali has ID=kali ID_LIKE=debian).
            if (HasLike(idLike, "ubuntu")) return LinuxDistro.Ubuntu;
            if (HasLike(idLike, "debian")) return LinuxDistro.Debian;
            if (HasLike(idLike, "fedora")) return LinuxDistro.Fedora;
            if (HasLike(idLike, "rhel") || HasLike(idLike, "rocky") || HasLike(idLike, "almalinux")) return LinuxDistro.Rocky;
            if (HasLike(idLike, "opensuse") || HasLike(idLike, "suse")) return LinuxDistro.OpenSuse;
            if (HasLike(idLike, "parrot")) return LinuxDistro.Parrot;
            // Arch derivatives (e.g. Manjaro, EndeavourOS) ship ID_LIKE=arch.
            // ID_LIKE=archlinux is rare — CachyOS is one of the few that set it.
            // Omarchy itself is plain ID=arch.
            if (HasLike(idLike, "arch") || HasLike(idLike, "archlinux")) return LinuxDistro.Arch;

            return LinuxDistro.Unknown;
        }

        private static bool Is(string id, string expected)
            => string.Equals(id, expected, System.StringComparison.Ordinal);

        private static bool HasLike(string idLike, string expected)
        {
            if (string.IsNullOrEmpty(idLike)) return false;
            foreach (var part in idLike.Split(' '))
                if (Is(part, expected)) return true;
            return false;
        }
    }
}