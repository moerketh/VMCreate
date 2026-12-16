using System;
using System.Collections.Generic;
using System.IO;

namespace VMCreate
{
    public class GalleryItem
    {
        // JSON-deserialized DTO (gallery.json + loader-parsed items). Fields may
        // be absent from source JSON; downstream code guards with IsNullOrEmpty.
        // null! is the documented System.Text.Json DTO pattern — the deserializer
        // is trusted to populate, and no runtime behavior changes.
        public string Name { get; set; } = null!;
        public string Publisher { get; set; } = null!;
        public string Description { get; set; } = null!;
        public string? ThumbnailUri { get; set; }
        public string DiskUri { get; set; } = null!;
        public string? SymbolUri { get; set; }
        public string SecureBoot { get; set; } = null!;
        public string EnhancedSessionTransportType { get; set; } = null!;
        public string Version { get; set; } = null!;
        public string? LastUpdated { get; set; }

        /// <summary>
        /// Infers the download type from <see cref="DiskUri"/>.
        /// For archives (OVA, ZIP, 7Z) the actual disk type is unknown until extraction;
        /// use <see cref="DiskFileDetector.DetectFileType"/> on the extracted file instead.
        /// </summary>
        public string FileType
        {
            get
            {
                // A loader's explicit declaration (e.g. qcow2 data in an
                // ".img" file) always wins over extension inference.
                if (!string.IsNullOrEmpty(FileTypeOverride))
                    return FileTypeOverride!;

                if (string.IsNullOrEmpty(DiskUri))
                    return "Unknown";

                // Peel off compression wrappers to find the real extension.
                // e.g. "image.vmdk.xz" → "image.vmdk" → ".vmdk"
                //      "image.vmdk.gz" → "image.vmdk" → ".vmdk"
                string name = GetFileNameFromUri(DiskUri);
                string ext = Path.GetExtension(name).ToLowerInvariant().TrimStart('.');

                // Strip compression and archive wrappers to reach the inner extension.
                // e.g. "image.vmdk.xz" → ".vmdk", "image.vhdx.zip" → ".vhdx"
                // Only unwraps when a recognized disk extension is inside;
                // a plain "archive.zip" with no inner disk extension stays as Archive.
                if (ext is "xz" or "gz" or "bz2" or "lz" or "zst" or "zip")
                {
                    string inner = Path.GetExtension(Path.GetFileNameWithoutExtension(name))
                                       .ToLowerInvariant().TrimStart('.');
                    if (inner is "vmdk" or "qcow2" or "vhdx" or "vhd" or "iso" or "ova")
                    {
                        name = Path.GetFileNameWithoutExtension(name);
                        ext = inner;
                    }
                }

                return ext switch
                {
                    "vmdk"  => "VMDK",
                    "qcow2" => "QCOW2",
                    "vhdx"  => "VHDX",
                    "vhd"   => "VHD",
                    "iso"   => "ISO",
                    "ova"   => "OVA",
                    "zip" or "7z" or "rar" or "tar" => "Archive",
                    _ => "Other"
                };
            }
        }

        private static string GetFileNameFromUri(string uri)
        {
            // Handle both local file paths and HTTP URIs
            if (Uri.TryCreate(uri, UriKind.Absolute, out var parsed) && !parsed.IsFile)
                return Path.GetFileName(parsed.LocalPath);
            return Path.GetFileName(uri);
        }

        public string? InitialUsername { get; set; }
        public string? InitialPassword { get; set; }

        /// <summary>
        /// Explicit media type that overrides the <see cref="FileType"/>
        /// inference from <see cref="DiskUri"/> when the filename extension is
        /// ambiguous — e.g. Ubuntu cloud images ship qcow2 data in
        /// <c>.img</c> files. Loaders that scrape such sources set this;
        /// consumers that need a <see cref="DiskImageFormat"/> should map
        /// through it. Null (default) keeps pure extension-based inference.
        /// </summary>
        public string? FileTypeOverride { get; set; }

        /// <summary>
        /// Hint identifying the Linux distribution family of this gallery item.
        /// Populated by gallery loaders so customization steps and the pre-deployment
        /// UI can gate distribution-specific options (e.g. wayrdp) without
        /// requiring a live SSH shell. Defaults to <see cref="LinuxDistro.Unknown"/>
        /// for Windows VMs and unclassified Linux images. Re-verified at execution
        /// time by <see cref="DistroDetector"/>. Ignored for Windows items.
        /// </summary>
        public LinuxDistro LinuxDistro { get; set; } = LinuxDistro.Unknown;

        /// <summary>
        /// URL to a checksum file for verifying download integrity.
        /// Supports GNU coreutils format (<c>hash  filename</c>), BSD-style
        /// (<c>SHA256 (filename) = hash</c>), and bare hash (single-line) files.
        /// When set, the downloaded file is verified before extraction.
        /// </summary>
        public string? ChecksumUri { get; set; }

        /// <summary>
        /// Inline expected hash of the downloaded file.
        /// Use this instead of <see cref="ChecksumUri"/> when the hash is known at compile time.
        /// </summary>
        public string? Checksum { get; set; }

        /// <summary>
        /// Digest fetched from publisher metadata (docs page, release JSON) at
        /// gallery-load time. Proves transport consistency between the
        /// publisher's metadata and the downloaded bytes, but a compromise of
        /// that metadata controls both — it must never surface as
        /// "verified against a digest pinned in VMCreate's source" (see
        /// <see cref="HasChecksum"/>). <see cref="Checksum"/> stays null for
        /// runtime-digested items so the verified badge keys only on pins.
        /// </summary>
        public string? RuntimeChecksum { get; set; }

        /// <summary>
        /// Hash algorithm used for verification: "sha256" (default) or "sha512".
        /// Applies to both <see cref="ChecksumUri"/> and <see cref="Checksum"/>.
        /// </summary>
        public string ChecksumAlgorithm { get; set; } = "sha256";

        /// <summary>Category label, e.g. "Security" or "General". Defaults to null (treated as General).</summary>
        public string? Category { get; set; }

        /// <summary>When true, this item is surfaced at the very top of the list as officially recommended.</summary>
        public bool IsRecommended { get; set; }

        /// <summary>
        /// True when the image is a native Hyper-V disk that needs no conversion,
        /// no customization ISO, and no post-boot Linux steps (e.g. Windows dev environments).
        /// Auto-detected from the DiskUri (".HyperV." in the filename, or a .zip
        /// hosted on download.microsoft.com) or set explicitly.
        /// </summary>
        public bool IsNativeHyperV
        {
            get => _isNativeHyperV
                   || (!string.IsNullOrEmpty(DiskUri) && IsNativeHyperVUri(DiskUri));
            set => _isNativeHyperV = value;
        }
        private bool _isNativeHyperV;

        private static bool IsNativeHyperVUri(string uri)
        {
            if (uri.IndexOf(".HyperV.", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            // Microsoft's own gallery only ships native Hyper-V zips
            if (uri.IndexOf("download.microsoft.com/download/", StringComparison.OrdinalIgnoreCase) >= 0
                && uri.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                return true;

            // Canonical ships native Hyper-V VHDX images for Ubuntu
            if (uri.IndexOf("partner-images.canonical.com/hyper-v/", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            return false;
        }

        /// <summary>
        /// True when the item boots entirely into guest RAM (live ISO) and no virtual
        /// hard disk should be created or attached. The VM boots straight from the
        /// attached DVD and is stateless: powering off discards every change made
        /// during the session. Selects <c>RamBootVmCreationStrategy</c>.
        /// </summary>
        public bool IsDiskless { get; set; }

        /// <summary>
        /// True when the downloaded file is wrapped in a compression or archive
        /// format that must be extracted before the disk can be used.
        /// Unlike <see cref="FileType"/> (which reports the inner disk type),
        /// this checks the outermost extension of the URI.
        /// </summary>
        public bool NeedsExtraction
        {
            get
            {
                if (string.IsNullOrEmpty(DiskUri))
                    return false;

                string name = GetFileNameFromUri(DiskUri);
                string ext = Path.GetExtension(name).ToLowerInvariant().TrimStart('.');
                return ext is "xz" or "gz" or "bz2" or "lz" or "zst"
                           or "zip" or "7z" or "rar" or "tar" or "ova";
            }
        }

        /// <summary>
        /// Secure Boot template to use when SecureBoot is enabled.
        /// Defaults to "MicrosoftUEFICertificateAuthority" (Linux-friendly).
        /// Set to "MicrosoftWindows" for Windows VMs.
        /// </summary>
        public string SecureBootTemplate { get; set; } = "MicrosoftUEFICertificateAuthority";

        /// <summary>
        /// Optional tags that describe the distribution's role or family (e.g. "flare-vm", "pwncloudos").
        /// Customization steps can use these to decide visibility without coupling to the display name.
        /// </summary>
        public List<string> Tags { get; set; } = new();

        /// <summary>
        /// Minimum RAM in MB required to deploy this gallery item reliably.
        /// When set, front ends (CLI and GUI wizard) raise the requested memory
        /// to at least this value before creating the VM. Null means the image
        /// has no special memory requirement and the user's preference/default
        /// is honored.
        /// </summary>
        public int? MinimumMemoryInMB { get; set; }

        /// <summary>Downloadable releases offered for this item (e.g. Kali stable +
        /// weekly), populated by gallery loaders. Null or empty for
        /// single-release images. The item's own fields always describe the
        /// <c>IsDefault</c> variant; resolve a non-default release via
        /// <see cref="GalleryItemReleaseExtensions.ResolveRelease"/> when
        /// deployment starts.
        /// </summary>
        public List<ReleaseVariant>? ReleaseVariants { get; set; }

        /// <summary>
        /// True when this gallery item represents a Windows VM.
        /// Used to select PowerShell Direct (instead of SSH) for post-boot
        /// customization and to attach an unattend.xml floppy for automated install.
        /// </summary>
        public bool IsWindows { get; set; }

        /// <summary>
        /// Type name of the gallery loader that produced this item, stamped by
        /// the aggregate loader and kept in the gallery cache. A refresh uses
        /// it to tell a cached item whose loader failed (keep it) from one its
        /// loader no longer returns (drop it). Null in caches written before
        /// it existed.
        /// </summary>
        public string? SourceLoader { get; set; }

        /// <summary>Returns true when Category is "Security" (case-insensitive).</summary>
        public bool IsSecurity =>
            string.Equals(Category, "Security", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Set by loaders whose ISO deployment does not require interactive
        /// console setup: the install is scripted end-to-end (Windows ISOs via
        /// an attached unattend.xml floppy; Omarchy via its native cidata seed
        /// ISO). The gallery page shows ISO items only behind the "Show ISO
        /// installers" toggle unless this flag is set, so unattended ISOs stay
        /// visible in the default view alongside pre-installed images.
        /// </summary>
        public bool HasUnattendedInstallPath { get; set; }

        /// <summary>
        /// For archives that hold several disks (the Whonix OVA ships the
        /// Gateway and the Workstation): deploy the disk whose file name
        /// contains this text, case-insensitively. When no disk matches, the
        /// deploy fails rather than picking another one. Null picks the
        /// largest disk.
        /// </summary>
        public string? DiskFileNameHint { get; set; }

        /// <summary>
        /// Name of a private Hyper-V switch (VM-to-VM only, no host or outside
        /// access) the VM is attached to. It is created when missing. By
        /// default the VM keeps its usual NIC and gets a second one on this
        /// switch (the Whonix Gateway); see <see cref="PrivateSwitchOnly"/>.
        /// </summary>
        public string? PrivateSwitchName { get; set; }

        /// <summary>
        /// With <see cref="PrivateSwitchName"/>: the VM's only NIC is on the
        /// private switch (the Whonix Workstation, which reaches the network
        /// through the Gateway).
        /// </summary>
        public bool PrivateSwitchOnly { get; set; }

        /// <summary>
        /// The image must not be changed through the guest at deploy time: no
        /// package installs, automation user, SSH or post-boot steps. The ISO
        /// stage, when one is needed, mounts the disk and runs only steps
        /// marked <see cref="ICustomizationStep.OfflineSafe"/>; without such a
        /// step the image boots as converted. For privacy appliances (Whonix),
        /// whose package sources only work over Tor and whose design rules out
        /// deploy-time changes.
        /// </summary>
        public bool OfflineCustomizationOnly { get; set; }

        /// <summary>
        /// Returns true for pre-installed disk images (VHDX, VHD, VMDK, QCOW2, OVA)
        /// as opposed to ISO installers that require manual installation.
        /// </summary>
        public bool IsPreInstalled
        {
            get
            {
                var ft = FileType;
                return ft != "ISO" && ft != "Unknown" && ft != "Other";
            }
        }

        /// <summary>
        /// True when the image bytes can be verified against a digest the
        /// download mirror cannot alter — a hash pinned in this application's
        /// source (<see cref="Checksum"/>). A <see cref="ChecksumUri"/> fetched
        /// from the same mirror as the image, or a <see cref="RuntimeChecksum"/>
        /// scraped from publisher pages, only proves transport consistency, never
        /// publisher authenticity. The gallery shows no verified/unverified badge
        /// (a pinned hash copied from the publisher's site proves no more), but
        /// every available digest is still checked on download.
        /// </summary>
        public bool HasChecksum => !string.IsNullOrEmpty(Checksum);

        /// <summary>
        /// What Deploy will actually do with this image, in the user-facing
        /// transparency vocabulary: boots as-is / converts / unattended install
        /// / runs from RAM / manual install. Sets expectations before the user
        /// clicks Deploy. An ISO is only a manual install when VMCreate has no
        /// way to drive its installer and it isn't a live (diskless) boot.
        /// </summary>
        public string DeploySemantics => FileType switch
        {
            "VHDX" or "VHD" => "boots as-is",
            "VMDK" or "QCOW2" or "OVA" => "converts",
            "ISO" when HasUnattendedInstallPath => "unattended install",
            "ISO" when IsDiskless => "runs from RAM",
            "ISO" => "manual install",
            _ => "unknown format"
        };

        /// <summary>
        /// An ISO whose OS the user has to install by hand inside the VM:
        /// VMCreate can't drive its installer (no
        /// <see cref="HasUnattendedInstallPath"/>) and it isn't a live
        /// (<see cref="IsDiskless"/>) boot. The gallery hides these behind
        /// "Show manual-install ISOs"; it's the "manual install" case of
        /// <see cref="DeploySemantics"/>.
        /// </summary>
        public bool RequiresManualInstall => FileType == "ISO" && !HasUnattendedInstallPath && !IsDiskless;

    }
}
