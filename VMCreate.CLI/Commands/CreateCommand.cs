using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using System;
using System.Collections.Generic;
using System.CommandLine;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VMCreate.CLI.Progress;
using VMCreate.Cidata;
using VMCreate.Gallery;

namespace VMCreate.CLI.Commands
{
    public static class CreateCommand
    {
        public static Command Build(IServiceProvider services)
        {
            var cmd = new Command("create", "Create a new Hyper-V virtual machine.");

            // ── Image selection ────────────────────────────────────────────────
            var imageOpt = new Option<string>("--image")
            {
                Description = "Gallery image name to use (partial match). List names with 'vmcreate list'."
            };

            var imageUriOpt = new Option<string>("--image-uri")
            {
                Description = "URL or local path to a disk image (VMDK, QCOW2, VHDX, VHD, OVA, or archive)."
            };

            var checksumOpt = new Option<string>("--checksum")
            {
                Description = "Expected SHA-256 hash of the file at --image-uri."
            };

            var checksumUriOpt = new Option<string>("--checksum-uri")
            {
                Description = "URL to a checksum file for the file at --image-uri."
            };

            var nameOpt = new Option<string>("--name")
            {
                Description = "VM name. Defaults to the gallery image name."
            };

            // ── VM hardware ────────────────────────────────────────────────────
            var memoryOpt = new Option<int>("--memory")
            {
                Description = "Memory in MB (default: 4096).",
                DefaultValueFactory = _ => 4096
            };

            var cpuOpt = new Option<int>("--cpu")
            {
                Description = "Number of virtual CPUs (default: 4).",
                DefaultValueFactory = _ => 4
            };

            var diskSizeOpt = new Option<int>("--disk-size")
            {
                Description = "New disk size in GB. 0 = auto-detect from source image.",
                DefaultValueFactory = _ => 0
            };

            var noAutoDetectDiskOpt = new Option<bool>("--no-auto-detect-disk")
            {
                Description = "Disable auto-detect disk size. Requires --disk-size.",
                DefaultValueFactory = _ => false
            };

            var noNestedVirtOpt = new Option<bool>("--no-nested-virt")
            {
                Description = "Disable nested virtualization extensions.",
                DefaultValueFactory = _ => false
            };

            var noCheckpointOpt = new Option<bool>("--no-checkpoint")
            {
                Description = "Do not take the 'Clean deploy (VMCreate)' checkpoint after a successful deployment.",
                DefaultValueFactory = _ => false
            };

            var replaceOpt = new Option<bool>("--replace")
            {
                Description = "Stop and remove an existing VM with the same name before creating.",
                DefaultValueFactory = _ => false
            };

            // ── Customization ──────────────────────────────────────────────────
            var noXrdpOpt = new Option<bool>("--no-xrdp")
            {
                Description = "Disable xRDP / Enhanced Session setup. (Deprecated alias for --rdp-backend none.)",
                DefaultValueFactory = _ => false
            };

            var rdpBackendOpt = new Option<string>("--rdp-backend")
            {
                Description = "RDP server backend: auto (default — detects Wayland vs X11 in the guest post-boot and picks the best backend), xrdp (disables Wayland), wayrdp (MIT Wayland-native RDP on FreeRDP 3 — installed from a pinned public release download), or none.",
                DefaultValueFactory = _ => "auto"
            };

            var desktopOpt = new Option<string>("--desktop")
            {
                Description = "Desktop environment to install post-boot (e.g. xfce, kde, gnome). " +
                             "Only valid for images that offer desktop switching — run without the flag to keep the image's stock desktop. " +
                             "Couples with --rdp-backend: X11-only desktops cannot use wayrdp."
            };

            var releaseOpt = new Option<string>("--release")
            {
                Description = "Release variant of the image to download (e.g. kali: stable, weekly). " +
                             "Also accepts the exact version string (e.g. 2026-W26). " +
                             "Defaults to the image's recommended release; only valid for images that offer multiple releases."
            };

            var noIntegrationSvcOpt = new Option<bool>("--no-integration-services")
            {
                Description = "Disable Hyper-V integration services (maximum isolation mode).",
                DefaultValueFactory = _ => false
            };

            var skipUnattendOpt = new Option<bool>("--skip-unattend")
            {
                Description = "Skip injecting unattend.xml into Windows VHDXs. Use in non-interactive/headless runs that cannot elevate; the first boot will be interactive OOBE and post-boot automation may fail.",
                DefaultValueFactory = _ => false
            };

            var switchOpt = new Option<string>("--switch")
            {
                Description = "Hyper-V virtual switch to connect the VM's network adapter to (default: Default Switch)."
            };

            // ── VMCreate Manager ───────────────────────────────────────────────
            var folderOpt = new Option<string>("--folder")
            {
                Description = "VMCreate Manager folder to file the VM under, e.g. \"Engagements/ACME\". Missing folders are created."
            };

            var tagOpt = new Option<string[]>("--tag")
            {
                Description = "VMCreate Manager tag (repeatable, or comma-separated). E.g. --tag kali --tag acme",
                AllowMultipleArgumentsPerToken = false,
                Arity = ArgumentArity.ZeroOrMore
            };

            var staticIpOpt = new Option<string>("--static-ip")
            {
                Description = "Configure the guest with a static IPv4 address in CIDR form (e.g. 192.168.10.50/24) instead of DHCP. " +
                             "Applied via the NoCloud seed on first boot. When set, this address is used directly as the SSH target."
            };

            var gatewayOpt = new Option<string>("--gateway")
            {
                Description = "Default gateway IPv4 for --static-ip (e.g. 192.168.10.1). Optional — without it the guest gets no default route. Requires --static-ip."
            };

            var staticDnsOpt = new Option<string>("--dns")
            {
                Description = "One or comma-separated nameserver IPv4 addresses for --static-ip (e.g. 8.8.8.8 or 8.8.8.8,1.1.1.1). Requires --static-ip."
            };

            var dnsModeOpt = new Option<string>("--dns-mode")
            {
                Description = "DNS mode: host (auto-detect) or custom.",
                DefaultValueFactory = _ => "host"
            };

            var nameserversOpt = new Option<string>("--nameservers")
            {
                Description = "Comma-separated DNS nameservers. Requires --dns-mode custom."
            };

            var sshKeyOpt = new Option<string>("--ssh-key")
            {
                Description = "Path to a custom SSH public key (.pub). Defaults to auto-generated key."
            };

            var cloudInitOpt = new Option<string>("--cloud-init")
            {
                Description = "Path to a cloud-init user-data file (e.g. a #! shell script or a #cloud-config document) " +
                             "merged into the NoCloud seed for unattended cloud-image deployments. Additive: on conflicting " +
                             "cloud-config keys the built-in automation user/SSH key/sudo/growpart block wins. Implies the " +
                             "seed path for --image-uri deployments (works with any cloud-init-enabled disk image)."
            };

            var noTimezoneOpt = new Option<bool>("--no-timezone-sync")
            {
                Description = "Disable guest timezone synchronization.",
                DefaultValueFactory = _ => false
            };

            // ── HTB VPN ────────────────────────────────────────────────────────
            var htbTokenOpt = new Option<string>("--htb-token")
            {
                Description = "Hack The Box API token for downloading VPN configuration. Falls back to the token stored in settings.json (GUI Settings) when omitted."
            };

            var htbVpnOpt = new Option<string>("--htb-vpn")
            {
                Description = "Comma-separated HTB products to deploy VPN configs for: labs, sp (Starting Point), fortress. Default: every product the account can access."
            };

            // ── Elastic SIEM AI ─────────────────────────────────────────────────
            var elasticAiOpt = new Option<bool>("--elastic-ai")
            {
                Description = "Enable AI features on an Elastic SIEM deployment using the LLM endpoint stored in settings.json (GUI: Settings → AI / LLM)."
            };
            var elasticAiNoTrialOpt = new Option<bool>("--elastic-ai-no-trial")
            {
                Description = "With --elastic-ai: skip starting the 30-day Enterprise trial license (AI features need Enterprise on self-hosted stacks)."
            };

            var ovpnOpt = new Option<string>("--ovpn")
            {
                Description = "Path to a manually downloaded .ovpn file."
            };

            var noOpenVpnOpt = new Option<bool>("--no-openvpn")
            {
                Description = "Skip installing OpenVPN and the NetworkManager OpenVPN plugin.",
                DefaultValueFactory = _ => false
            };

            // ── Distribution-specific ──────────────────────────────────────────
            var optionOpt = new Option<string[]>("--option")
            {
                Description = "Distribution-specific option in key=value form (repeatable); the key is the " +
                             "option's name or its lowercase-dashed form. E.g. --option pwncloudos-sync=true",
                AllowMultipleArgumentsPerToken = false,
                Arity = ArgumentArity.ZeroOrMore
            };

            // ── Output / behaviour ─────────────────────────────────────────────
            var formatOpt = new Option<string>("--format")
            {
                Description = "Output format: text or json.",
                DefaultValueFactory = _ => "text"
            };

            var quietOpt = new Option<bool>("--quiet")
            {
                Description = "Suppress progress output; on success print only the created VM's name. Exit code still reflects success/failure.",
                DefaultValueFactory = _ => false
            };

            var nonInteractiveOpt = new Option<bool>("--non-interactive")
            {
                Description = "Fail with an error instead of prompting for missing information.",
                DefaultValueFactory = _ => false
            };

            // Register all options
            cmd.Options.Add(imageOpt);
            cmd.Options.Add(imageUriOpt);
            cmd.Options.Add(checksumOpt);
            cmd.Options.Add(checksumUriOpt);
            cmd.Options.Add(nameOpt);
            cmd.Options.Add(memoryOpt);
            cmd.Options.Add(cpuOpt);
            cmd.Options.Add(diskSizeOpt);
            cmd.Options.Add(noAutoDetectDiskOpt);
            cmd.Options.Add(noNestedVirtOpt);
            cmd.Options.Add(noCheckpointOpt);
            cmd.Options.Add(replaceOpt);
            cmd.Options.Add(noXrdpOpt);
            cmd.Options.Add(rdpBackendOpt);
            cmd.Options.Add(desktopOpt);
            cmd.Options.Add(releaseOpt);
            cmd.Options.Add(noIntegrationSvcOpt);
            cmd.Options.Add(skipUnattendOpt);
            cmd.Options.Add(switchOpt);
            cmd.Options.Add(folderOpt);
            cmd.Options.Add(tagOpt);
            cmd.Options.Add(staticIpOpt);
            cmd.Options.Add(gatewayOpt);
            cmd.Options.Add(staticDnsOpt);
            cmd.Options.Add(dnsModeOpt);
            cmd.Options.Add(nameserversOpt);
            cmd.Options.Add(sshKeyOpt);
            cmd.Options.Add(cloudInitOpt);
            cmd.Options.Add(noTimezoneOpt);
            cmd.Options.Add(htbTokenOpt);
            cmd.Options.Add(htbVpnOpt);
            cmd.Options.Add(elasticAiOpt);
            cmd.Options.Add(elasticAiNoTrialOpt);
            cmd.Options.Add(ovpnOpt);
            cmd.Options.Add(noOpenVpnOpt);
            cmd.Options.Add(optionOpt);
            cmd.Options.Add(formatOpt);
            cmd.Options.Add(quietOpt);
            cmd.Options.Add(nonInteractiveOpt);

            cmd.SetAction(async (parseResult, ct) =>
            {
                var args = new CreateArgs
                {
                    Image = parseResult.GetValue(imageOpt),
                    ImageUri = parseResult.GetValue(imageUriOpt),
                    Checksum = parseResult.GetValue(checksumOpt),
                    ChecksumUri = parseResult.GetValue(checksumUriOpt),
                    Name = parseResult.GetValue(nameOpt),
                    MemoryMb = parseResult.GetValue(memoryOpt),
                    CpuCount = parseResult.GetValue(cpuOpt),
                    DiskSizeGb = parseResult.GetValue(diskSizeOpt),
                    NoAutoDetectDisk = parseResult.GetValue(noAutoDetectDiskOpt),
                    NoNestedVirt = parseResult.GetValue(noNestedVirtOpt),
                    NoCheckpoint = parseResult.GetValue(noCheckpointOpt),
                    Replace = parseResult.GetValue(replaceOpt),
                    NoXrdp = parseResult.GetValue(noXrdpOpt),
                    RdpBackend = parseResult.GetValue(rdpBackendOpt),
                    Desktop = parseResult.GetValue(desktopOpt),
                    Release = parseResult.GetValue(releaseOpt),
                    NoIntegrationServices = parseResult.GetValue(noIntegrationSvcOpt),
                    SkipUnattend = parseResult.GetValue(skipUnattendOpt),
                    SwitchName = parseResult.GetValue(switchOpt),
                    Folder = parseResult.GetValue(folderOpt),
                    Tags = parseResult.GetValue(tagOpt) ?? Array.Empty<string>(),
                    StaticIp = parseResult.GetValue(staticIpOpt),
                    StaticGateway = parseResult.GetValue(gatewayOpt),
                    StaticDns = parseResult.GetValue(staticDnsOpt),
                    DnsMode = parseResult.GetValue(dnsModeOpt),
                    Nameservers = parseResult.GetValue(nameserversOpt),
                    SshKeyPath = parseResult.GetValue(sshKeyOpt),
                    CloudInitUserDataPath = parseResult.GetValue(cloudInitOpt),
                    NoTimezoneSync = parseResult.GetValue(noTimezoneOpt),
                    HtbToken = parseResult.GetValue(htbTokenOpt),
                    HtbVpn = parseResult.GetValue(htbVpnOpt),
                    ElasticAi = parseResult.GetValue(elasticAiOpt),
                    ElasticAiNoTrial = parseResult.GetValue(elasticAiNoTrialOpt),
                    OvpnPath = parseResult.GetValue(ovpnOpt),
                    NoOpenVpn = parseResult.GetValue(noOpenVpnOpt),
                    Options = parseResult.GetValue(optionOpt) ?? Array.Empty<string>(),
                    Format = parseResult.GetValue(formatOpt),
                    Quiet = parseResult.GetValue(quietOpt),
                    NonInteractive = parseResult.GetValue(nonInteractiveOpt),
                };

                return await RunAsync(services, args, ct);
            });

            return cmd;
        }

        /// <summary>
        /// Resolves the RDP backend from --rdp-backend, with --no-xrdp as a
        /// deprecated back-compat alias for --rdp-backend none. --no-xrdp only
        /// takes effect when --rdp-backend is left at its default (auto).
        /// An unrecognized value FAILS LOUDLY — silently mapping a typo
        /// (e.g. "lamc") to Xrdp would provision a completely different
        /// desktop stack than the user asked for.
        /// Returns false (and reports a validation error) on unrecognized values;
        /// TryResolveRdpBackend is a pure parse, checked before any VM work starts.
        /// (System.CommandLine 2.0 exposes no value-validation callbacks here;
        /// the CLI validates values itself and returns exit codes instead.)
        /// <para>
        /// Note: RdpBackend.Auto (the default) is resolved at runtime in the
        /// guest by AutoRdpBackendResolveStep — the CLI just passes it through.
        /// The CLI's Program.ScannableAssemblies covers the same assembly set
        /// as the GUI's App.xaml.cs scan (pinned by CliFrontEndParityTests),
        /// so the resolver and every other VMCreate-assembly step run for
        /// CLI deployments exactly as they do in the GUI.
        /// </para>
        /// </summary>
        /// <summary>
        /// The --option key form of a step name: lowercase, every run of
        /// non-alphanumerics a single dash ("Install FLARE VM" → "install-flare-vm").
        /// </summary>
        internal static string OptionSlug(string name)
        {
            var sb = new System.Text.StringBuilder(name.Length);
            foreach (char c in name.Trim())
            {
                if (char.IsLetterOrDigit(c))
                    sb.Append(char.ToLowerInvariant(c));
                else if (sb.Length > 0 && sb[^1] != '-')
                    sb.Append('-');
            }
            return sb.ToString().TrimEnd('-');
        }

        /// <summary>
        /// The optional step a --option key names — matched by exact name
        /// (case-insensitive) or by <see cref="OptionSlug"/> — or null.
        /// </summary>
        internal static string? ResolveOptionName(string key, IEnumerable<string> optionalStepNames)
        {
            var names = optionalStepNames.ToList();
            return names.FirstOrDefault(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase))
                ?? names.FirstOrDefault(n => OptionSlug(n) == OptionSlug(key));
        }

        /// <summary>
        /// Returns the effective memory allocation for a deployment, honoring a
        /// gallery item's minimum memory requirement if one is declared. Front
        /// ends call this so the CLI/GUI raise the allocation before the VM is
        /// created instead of failing later with an out-of-memory SSH timeout.
        /// </summary>
        internal static int ComputeEffectiveMemory(GalleryItem item, int requestedMemory)
            => item.MinimumMemoryInMB is int minMemory && requestedMemory < minMemory
                ? minMemory
                : requestedMemory;

        private static RdpBackend ResolveRdpBackend(string? rdpBackend, bool noXrdp, bool jsonMode, out bool valid)
        {
            valid = true;
            if (!string.IsNullOrEmpty(rdpBackend)
                && !string.Equals(rdpBackend, "auto", StringComparison.OrdinalIgnoreCase))
            {
                switch (rdpBackend.ToLowerInvariant())
                {
                    case "xrdp":
                        return RdpBackend.Xrdp;
                    case "wayrdp":
                        return RdpBackend.Wayrdp;
                    case "none":
                        return RdpBackend.None;
                    default:
                        valid = false;
                        PrintError(jsonMode, "validation",
                            $"Unknown --rdp-backend value '{rdpBackend}'. Valid values: auto, xrdp, wayrdp, none.");
                        return RdpBackend.Auto;
                }
            }
            return noXrdp ? RdpBackend.None : RdpBackend.Auto;
        }

        /// <summary>
        /// Validates --static-ip/--gateway/--dns and returns the values to
        /// carry into <see cref="VmCustomizations"/> (trimmed, null when
        /// absent). Fail-loudly contract (same as --rdp-backend): a typo
        /// must not silently deploy a guest nobody can reach.
        /// <para>
        /// The parsing itself lives in one place —
        /// <see cref="StaticNetworkConfig.Create"/> — because the shorthand
        /// forms <c>IPAddress.TryParse</c> accepts (<c>192.168.1</c>,
        /// <c>10</c>, <c>0x0a000001</c>) pass loose validation, land in the
        /// network-config and leave the guest with no address. The
        /// <c>--static-ip</c> prefix length is mandatory (it is the netmask
        /// that decides which destinations the guest treats as on-link);
        /// --gateway and --dns are meaningless under DHCP, so they require
        /// --static-ip.
        /// </para>
        /// </summary>
        internal static bool TryValidateStaticNetwork(
            CreateArgs args, bool jsonMode, out string? staticIp, out string? staticGateway, out string? staticDns)
        {
            staticIp = null;
            staticGateway = null;
            staticDns = null;

            if (string.IsNullOrWhiteSpace(args.StaticIp))
            {
                if (!string.IsNullOrWhiteSpace(args.StaticGateway) || !string.IsNullOrWhiteSpace(args.StaticDns))
                {
                    PrintError(jsonMode, "validation",
                        "--gateway and --dns require --static-ip (they configure the statically addressed interface).");
                    return false;
                }
                return true;
            }

            try
            {
                StaticNetworkConfig parsed = StaticNetworkConfig.Create(args.StaticIp, args.StaticGateway, args.StaticDns)!;
                staticIp = parsed.StaticIp;
                staticGateway = parsed.StaticGateway;
                staticDns = parsed.StaticDns;
                return true;
            }
            catch (ArgumentException ex)
            {
                string flag = ex.ParamName == nameof(StaticNetworkConfig.StaticIp) && ex.Message.Contains("CIDR")
                    ? "--static-ip"
                    : ex.Message.Contains("dns entry") ? "--dns" : "--gateway";
                PrintError(jsonMode, "validation",
                    $"Invalid {flag} value. {ex.Message} Expected dotted-decimal IPv4 (shorthand like 192.168.1 is not valid).");
                return false;
            }
        }

        /// <summary>
        /// Progress front end selected for a create run. Pinned by unit tests:
        /// the redirected-text path must never reach Spectre's Live display
        /// (it throws IOException on a non-console handle — the crash behind
        /// the redirect fix), and --quiet/--format json must win over the
        /// console-shape checks regardless of environment.
        /// </summary>
        internal enum ProgressFrontEnd
        {
            /// <summary>--quiet: no progress output at all.</summary>
            None,
            /// <summary>--format json: NDJSON lines on stdout.</summary>
            Json,
            /// <summary>stdout redirected (pipe/file/CI): plain text lines.</summary>
            PlainText,
            /// <summary>Interactive terminal: Spectre Live table.</summary>
            Rich
        }

        /// <summary>
        /// Pure reporter selection: quiet → none, json → NDJSON (regardless of
        /// redirection — CI captures the lines), redirected → plain text,
        /// otherwise the rich Live display. Order matters and is load-bearing.
        /// </summary>
        internal static ProgressFrontEnd SelectProgressFrontEnd(bool quiet, bool jsonMode, bool isOutputRedirected)
        {
            if (quiet) return ProgressFrontEnd.None;
            if (jsonMode) return ProgressFrontEnd.Json;
            if (isOutputRedirected) return ProgressFrontEnd.PlainText;
            return ProgressFrontEnd.Rich;
        }

        private static async Task<int> RunAsync(IServiceProvider services, CreateArgs args, CancellationToken ct)
        {
            bool jsonMode = string.Equals(args.Format, "json", StringComparison.OrdinalIgnoreCase);

            // ── Resolve gallery item ─────────────────────────────────────────
            GalleryItem galleryItem;

            if (!string.IsNullOrEmpty(args.ImageUri))
            {
                // Custom image URI — build a synthetic GalleryItem
                galleryItem = new GalleryItem
                {
                    Name = args.Name ?? Path.GetFileNameWithoutExtension(args.ImageUri),
                    Publisher = "Custom",
                    DiskUri = args.ImageUri,
                    Checksum = args.Checksum,
                    ChecksumUri = args.ChecksumUri,
                    ChecksumAlgorithm = "sha256",
                };

                if (!string.IsNullOrEmpty(args.Release))
                {
                    PrintError(jsonMode, "validation",
                        "--release cannot be combined with --image-uri — a custom URI is already one specific release.");
                    return ExitCodes.InvalidArguments;
                }
            }
            else if (!string.IsNullOrEmpty(args.Image))
            {
                var resolved = await ResolveGalleryItemAsync(services, args.Image, jsonMode, ct);
                if (resolved == null)
                    return ExitCodes.ImageNotFound;
                galleryItem = resolved;
            }
            else
            {
                PrintError(jsonMode, "validation", "Either --image or --image-uri is required.");
                return ExitCodes.InvalidArguments;
            }

            // ── --cloud-init: validate the file and the deployment shape ──
            // Both checks run BEFORE the download starts: a bad user-data file
            // must fail as InvalidArguments, not as a multi-gigabyte download
            // that dies at VM creation. LoadUserDataFile is the same loader
            // the seed builder uses, so what was validated is exactly what
            // the seed embeds.
            if (!string.IsNullOrEmpty(args.CloudInitUserDataPath))
            {
                if (galleryItem.IsWindows)
                {
                    PrintError(jsonMode, "validation",
                        "--cloud-init is only valid for Linux cloud images (cloud-init user-data).");
                    return ExitCodes.InvalidArguments;
                }

                if (galleryItem.IsNativeHyperV)
                {
                    PrintError(jsonMode, "validation",
                        "--cloud-init cannot be combined with a native Hyper-V image — native images attach no seed and run no post-boot cloud-init.");
                    return ExitCodes.InvalidArguments;
                }

                if (!galleryItem.IsPreInstalled)
                {
                    PrintError(jsonMode, "validation",
                        "--cloud-init is only valid for pre-installed disk images, not ISO installers.");
                    return ExitCodes.InvalidArguments;
                }

                try
                {
                    // Validate now; the strategy re-reads the file when it
                    // builds the seed. The read is cheap and catches missing
                    // files before the multi-gigabyte download starts.
                    _ = CloudInitSeedBuilder.LoadUserDataFile(args.CloudInitUserDataPath);
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    PrintError(jsonMode, "validation", ex.Message);
                    return ExitCodes.InvalidArguments;
                }
            }

            // ── Static addressing: validate the deployment shape ─────────
            // The same gates the strategies enforce (as the library-side
            // safety net) — evaluated here so an unsupported combination
            // fails as InvalidArguments BEFORE the multi-gigabyte download,
            // not at VM creation. Static addressing rides a NoCloud seed;
            // only cloud-init items, --cloud-init-flagged images and the
            // unattended Omarchy install consume one.
            if (!string.IsNullOrWhiteSpace(args.StaticIp))
            {
                if (galleryItem.IsNativeHyperV)
                {
                    PrintError(jsonMode, "validation",
                        "--static-ip cannot be combined with a native Hyper-V image — VMCreate does not configure its addressing. " +
                        "Deploy it with DHCP and set the address inside the guest.");
                    return ExitCodes.InvalidArguments;
                }

                if (!galleryItem.IsPreInstalled)
                {
                    if (!galleryItem.HasTag(EnablePasswordlessSudoStep.OmarchyTag))
                    {
                        PrintError(jsonMode, "validation",
                            "--static-ip requires an image whose first boot consumes a NoCloud seed (cloud-init images, or " +
                            $"'--cloud-init' on a cloud image, or the unattended Omarchy install). '{galleryItem.Name}' is a " +
                            "manual ISO install — VMCreate never configures its network.");
                        return ExitCodes.InvalidArguments;
                    }
                }
                else if (!galleryItem.HasTag("cloud-init") && string.IsNullOrEmpty(args.CloudInitUserDataPath))
                {
                    PrintError(jsonMode, "validation",
                        $"--static-ip requires an image whose first boot consumes a NoCloud seed (cloud-init tagged images, " +
                        $"e.g. Elastic SIEM, or any cloud image with '--cloud-init'). '{galleryItem.Name}' is customized via " +
                        "the cloning ISO, which cannot deliver static addressing; deploy it with DHCP instead.");
                    return ExitCodes.InvalidArguments;
                }
            }

            // ── --switch: fail a mistyped name before the download ────────
            // Connect-VMNetworkAdapter would reject it much later, after the
            // VM skeleton exists.
            if (!string.IsNullOrWhiteSpace(args.SwitchName))
            {
                bool switchExists = await services.GetRequiredService<IVmNetworkManager>()
                    .SwitchExistsAsync(args.SwitchName, ct);
                if (!switchExists)
                {
                    PrintError(jsonMode, "validation",
                        $"No Hyper-V switch named '{args.SwitchName}' exists on this host. " +
                        "List switches with Get-VMSwitch.");
                    return ExitCodes.InvalidArguments;
                }
            }

            // ── --skip-unattend: only meaningful for Windows native Hyper-V images ──
            if (args.SkipUnattend && !galleryItem.IsWindows)
            {
                PrintError(jsonMode, "validation",
                    "--skip-unattend only applies to Windows gallery images.");
                return ExitCodes.InvalidArguments;
            }

            // ── Elevation gate for non-interactive Windows native Hyper-V deploys ──
            // Injecting unattend.xml into a Windows VHDX requires a full
            // Administrator token (Mount-VHD). In --non-interactive mode there is
            // no one to approve the UAC prompt, so fail fast before the
            // multi-gigabyte download starts unless the caller explicitly opts
            // out of unattended setup with --skip-unattend.
            if (args.NonInteractive
                && galleryItem.IsWindows
                && galleryItem.IsNativeHyperV
                && !args.SkipUnattend
                && !ElevatedUnattendInjector.IsCurrentProcessElevated())
            {
                PrintError(jsonMode, "validation",
                    "This Windows image requires Administrator elevation to inject unattend.xml. " +
                    "Run the CLI from an elevated prompt, or add --skip-unattend to deploy without unattended setup " +
                    "(interactive OOBE; PowerShell Direct post-boot steps may fail).");
                return ExitCodes.InvalidArguments;
            }

            // ── PowerShell warmup (overlaps download/extract) ────────────────
            // The first Hyper-V PowerShell call of the process pays ~600 ms
            // InitialSessionState build + ~2.3 s first-runspace-open (module
            // import + JIT). Deploys don't touch PowerShell until CreateVM —
            // after download and extraction — so warming in the background
            // now hides that cost entirely. Fire-and-forget: Warmup()
            // swallows failures (no Hyper-V role), and each Run* call opens
            // its own runspace, so this cannot affect deploy behavior.
            _ = Task.Run(() =>
            {
                try { services.GetRequiredService<VMCreate.HyperV.IPowerShellExecutor>().Warmup(); }
                catch { /* warmup is best-effort; deploys keep lazy semantics */ }
            });

            // ── Validate & resolve --release against the item's variants ──
            // Same fail-loudly contract as --desktop: an unknown or unoffered
            // release must not silently deploy the default release.
            if (!string.IsNullOrEmpty(args.Release))
            {
                // Accept the variant id ("weekly") or the exact version
                // string ("2026-W26").
                var variant = galleryItem.ReleaseVariants?.FirstOrDefault(v =>
                    string.Equals(v.Id, args.Release, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(v.Version, args.Release, StringComparison.OrdinalIgnoreCase));

                if (variant == null)
                {
                    string offered = galleryItem.ReleaseVariants is { Count: > 0 } vs
                        ? $"valid values for this image: {string.Join(", ", vs.Select(v => v.Id))}"
                        : "this image offers no release variants";
                    PrintError(jsonMode, "validation",
                        $"Unknown --release value '{args.Release}' ({offered}).");
                    return ExitCodes.InvalidArguments;
                }

                if (!variant.IsDefault)
                {
                    var effective = galleryItem.ResolveRelease(variant.Id);
                    if (effective == null)
                    {
                        PrintError(jsonMode, "validation",
                            $"Failed to resolve release '{variant.Id}' for image '{galleryItem.Name}'.");
                        return ExitCodes.InvalidArguments;
                    }
                    galleryItem = effective;
                }
            }

            // ── Enforce per-gallery-item minimum memory before VM creation ──
            int effectiveMemory = ComputeEffectiveMemory(galleryItem, args.MemoryMb);
            if (effectiveMemory > args.MemoryMb)
            {
                string warning = $"{galleryItem.Name} requires at least {galleryItem.MinimumMemoryInMB} MB RAM; " +
                                 $"using {effectiveMemory} MB instead of the requested {args.MemoryMb} MB.";
                if (!args.Quiet)
                {
                    if (jsonMode)
                        Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(
                            new { phase = "warning", message = warning },
                            new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));
                    else
                        AnsiConsole.MarkupLine($"[yellow]Warning:[/] {Markup.Escape(warning)}");
                }
            }

            // ── Build VmSettings ─────────────────────────────────────────────
            // The VM name becomes a host path component (per-VM disk directory,
            // .vhdx/.iso filenames) and defaults to the gallery-item name,
            // which remote feeds control — validate before any file is touched.
            string effectiveName = args.Name ?? galleryItem.Name;
            try
            {
                VmDeploymentPlan.ValidateVmName(effectiveName);
            }
            catch (ArgumentException ex)
            {
                PrintError(jsonMode, "validation", ex.Message);
                return ExitCodes.InvalidArguments;
            }

            var vmSettings = new VmSettings
            {
                VMName = effectiveName,
                MemoryInMB = ComputeEffectiveMemory(galleryItem, args.MemoryMb),
                CPUCount = args.CpuCount,
                VirtualizationEnabled = !args.NoNestedVirt,
                AutoDetectDiskSize = !args.NoAutoDetectDisk && args.DiskSizeGb == 0,
                NewDriveSizeInGB = args.DiskSizeGb > 0 ? args.DiskSizeGb : 150,
                ReplacePreviousVm = args.Replace,
                EnhancedSessionTransportType = galleryItem.EnhancedSessionTransportType,
                // Honor the item's SecureBoot metadata; the template is a
                // separate field (SecureBootTemplate), not the "true"/"false" flag.
                SecureBoot = string.Equals(galleryItem.SecureBoot, "true", StringComparison.OrdinalIgnoreCase),
                SecureBootTemplate = galleryItem.SecureBootTemplate ?? "MicrosoftUEFICertificateAuthority",
                SwitchName = args.SwitchName,
                CreateCleanCheckpoint = !args.NoCheckpoint,
                Folder = string.IsNullOrWhiteSpace(args.Folder) ? null : args.Folder.Trim().Trim('/'),
                Tags = VMCreate.Metadata.MetadataOperations.ParseTags(string.Join(",", args.Tags)),
            };

            // ── Parse --option key=value pairs ───────────────────────────────
            // Keys name an optional step of the selected image, by its name or
            // its slug (--option pwncloudos-sync=true → "PwnCloudOS Sync").
            var optionalStepNames = services.GetServices<ICustomizationStep>()
                .OfType<IConfigurableCustomizationStep>()
                .Where(s => s.IsOptional && s.IsVisibleFor(galleryItem))
                .Select(s => s.Name)
                .ToList();
            var distributionOptions = new List<DistributionOptionSelection>();
            foreach (var kv in args.Options)
            {
                var eq = kv.IndexOf('=');
                if (eq < 0)
                {
                    PrintError(jsonMode, "validation", $"Invalid --option format '{kv}'. Expected key=value.");
                    return ExitCodes.InvalidArguments;
                }
                var key = kv[..eq].Trim();
                var val = kv[(eq + 1)..].Trim();
                var stepName = ResolveOptionName(key, optionalStepNames);
                if (stepName == null)
                {
                    PrintError(jsonMode, "validation",
                        $"Unknown --option '{key}' for {galleryItem.Name}. " +
                        (optionalStepNames.Count == 0
                            ? "This image has no distribution options."
                            : "Valid keys: " + string.Join(", ", optionalStepNames.Select(OptionSlug)) + "."));
                    return ExitCodes.InvalidArguments;
                }
                distributionOptions.Add(new DistributionOptionSelection
                {
                    Name = stepName,
                    IsEnabled = val.Equals("true", StringComparison.OrdinalIgnoreCase)
                                || val.Equals("1", StringComparison.OrdinalIgnoreCase)
                                || val.Equals("yes", StringComparison.OrdinalIgnoreCase)
                });
            }

            // ── Build VmCustomizations ───────────────────────────────────────
            // --htb-token falls back to the stored HTB App Token (settings.json,
            // DPAPI-encrypted) so credentials are provided once per machine.
            var effectiveHtbToken = args.HtbToken;
            if (string.IsNullOrEmpty(effectiveHtbToken))
            {
                try
                {
                    effectiveHtbToken = services.GetRequiredService<IUserPreferencesStore>()
                        .Load().HtbApiToken;
                }
                catch (Exception ex)
                {
                    PrintError(jsonMode, "HtbApi", $"Failed to read stored preferences: {ex.Message}");
                }
            }

            bool hasHtbVpn = !string.IsNullOrEmpty(effectiveHtbToken) || !string.IsNullOrEmpty(args.OvpnPath);

            RdpBackend rdpBackend = ResolveRdpBackend(args.RdpBackend, args.NoXrdp, jsonMode, out bool rdpBackendValid);
            if (!rdpBackendValid)
                return ExitCodes.InvalidArguments;

            // ── Validate & resolve --desktop against the image's catalog ────
            // Same fail-loudly contract as --rdp-backend: an unknown or
            // unoffered desktop must not silently deploy the stock desktop.
            string? desktopEnvironmentId = null;
            var desktopCatalog = services.GetServices<IDesktopEnvironmentCatalog>().ForItem(galleryItem);
            DesktopEnvironmentOption? desktopOption = desktopCatalog?.Default;
            if (!string.IsNullOrEmpty(args.Desktop))
            {
                desktopOption = desktopCatalog?.Resolve(args.Desktop);

                if (desktopOption == null)
                {
                    string offered = desktopCatalog == null
                        ? "this image offers no desktop switching"
                        : $"valid values for this image: {string.Join(", ", desktopCatalog.Options.Select(o => o.Id))}";
                    PrintError(jsonMode, "validation",
                        $"Unknown --desktop value '{args.Desktop}' ({offered}).");
                    return ExitCodes.InvalidArguments;
                }

                // Selecting the stock desktop explicitly is the same as
                // keeping the default — no switch step needed.
                if (!desktopOption.IsDefault)
                    desktopEnvironmentId = desktopOption.Id;
            }

            // Desktop/RDP coupling (the GUI enforces the same rules at
            // selection time): xrdp only on X11 desktops, wayrdp on
            // Omarchy, or KDE / GNOME where validated. Checked against the
            // stock desktop too when --desktop is absent.
            if (RdpDesktopCompatibility.Validate(galleryItem, rdpBackend, desktopOption) is { } rdpDesktopError)
            {
                PrintError(jsonMode, "validation", $"--rdp-backend {args.RdpBackend}: {rdpDesktopError}");
                return ExitCodes.InvalidArguments;
            }

            // ── Validate static addressing ────────────────────────────────────
            // Fail-loudly contract (same as --rdp-backend/--desktop): a typo
            // must not silently deploy a guest nobody can reach. The CIDR
            // prefix is part of the address contract — it is the netmask that
            // decides which destinations the guest treats as on-link — so a
            // bare address is rejected rather than guessing /24.
            if (!TryValidateStaticNetwork(args, jsonMode, out string? staticIp, out string? staticGateway, out string? staticDns))
                return ExitCodes.InvalidArguments;

            var vmCustomizations = new VmCustomizations
            {
                RdpBackend = rdpBackend,
                DesktopEnvironmentId = desktopEnvironmentId,
                EnableIntegrationServices = !args.NoIntegrationServices,
                SkipUnattend = args.SkipUnattend,
                DnsMode = string.Equals(args.DnsMode, "custom", StringComparison.OrdinalIgnoreCase)
                    ? DnsMode.Custom
                    : DnsMode.Host,
                CustomNameservers = args.Nameservers,
                StaticIp = staticIp,
                StaticGateway = staticGateway,
                StaticDns = staticDns,
                CustomSshPublicKeyPath = args.SshKeyPath,
                // Non-null only when the validation above passed; the strategy
                // re-reads the file when building the seed.
                CloudInitUserDataPath = args.CloudInitUserDataPath,
                SyncTimezone = !args.NoTimezoneSync,
                InstallOpenVpn = !args.NoOpenVpn,
                ConfigureHtbVpn = hasHtbVpn,
                OvpnFilePath = args.OvpnPath,
                HtbVpnKeys = new List<HtbVpnKey>(),
                HtbVpnProducts = args.HtbVpn,
                DistributionOptions = distributionOptions,
            };

            // ── Elastic SIEM AI: hydrate from the machine-level store ─────
            if (args.ElasticAi)
            {
                var aiPrefs = services.GetRequiredService<IUserPreferencesStore>().Load();
                if (!aiPrefs.HasLlmConfiguration)
                {
                    PrintError(jsonMode, "validation",
                        "--elastic-ai requires a stored LLM configuration. Set it via the GUI (Settings → AI / LLM) or settings.json first.");
                    return ExitCodes.InvalidArguments;
                }
                vmCustomizations.ElasticAi = new ElasticAiSettings
                {
                    Enabled = true,
                    StartTrialLicense = !args.ElasticAiNoTrial,
                    ChatCompletionsUrl = aiPrefs.LlmChatCompletionsUrl,
                    ApiKey = aiPrefs.LlmApiKey,
                    Model = aiPrefs.LlmModel,
                };
            }

            // Auto-populate FLARE VM optional distribution options if none were explicitly provided
            if (distributionOptions.Count == 0 &&
                string.Equals(galleryItem.Name, "FLARE VM", StringComparison.OrdinalIgnoreCase))
            {
                vmCustomizations.DistributionOptions.Add(new DistributionOptionSelection { Name = "Install FLARE VM", IsEnabled = true });
            }

            // Auto-populate PwnCloudOS optional option if none were explicitly provided
            if (distributionOptions.Count == 0 &&
                string.Equals(galleryItem.Name, "PwnCloudOS", StringComparison.OrdinalIgnoreCase))
            {
                vmCustomizations.DistributionOptions.Add(new DistributionOptionSelection { Name = "PwnCloudOS Sync", IsEnabled = true });
            }

            // ── Download HTB VPN keys for an explicit --htb-token ─────────────
            // With only the stored token, DeployVpnConfigsStep downloads them
            // at deploy time, as it does for the GUI.
            if (!string.IsNullOrEmpty(args.HtbToken))
            {
                var htbResult = await DownloadHtbKeysAsync(services, effectiveHtbToken, args.HtbVpn, jsonMode, ct);
                if (htbResult == null)
                    return ExitCodes.VmCreationFailed;
                vmCustomizations.HtbVpnKeys = htbResult;
            }

            // ── Validate custom DNS mode ─────────────────────────────────────
            if (vmCustomizations.DnsMode == DnsMode.Custom && string.IsNullOrWhiteSpace(args.Nameservers))
            {
                PrintError(jsonMode, "validation", "--nameservers is required when --dns-mode is custom.");
                return ExitCodes.InvalidArguments;
            }

            // ── Set up progress reporter ─────────────────────────────────────
            var frontEnd = SelectProgressFrontEnd(args.Quiet, jsonMode, Console.IsOutputRedirected);

            // The created VM's name carries a timestamp suffix
            // (<name>_yyyyMMddHHmmss) that only CreateVM knows; every front end
            // reports it so scripts can find the VM.
            if (frontEnd == ProgressFrontEnd.None)
            {
                var (quietExit, quietName) = await CreateVmAsync(services, vmSettings, vmCustomizations, galleryItem,
                    new NullProgressReporter(), jsonMode, ct);
                if (quietExit == ExitCodes.Success && quietName != null)
                    Console.WriteLine(quietName);
                return quietExit;
            }

            if (frontEnd == ProgressFrontEnd.Json)
            {
                var jsonReporter = new JsonProgressReporter();
                var (jsonExit, jsonName) = await CreateVmAsync(services, vmSettings, vmCustomizations, galleryItem,
                    jsonReporter, jsonMode, ct);
                if (jsonExit == ExitCodes.Success && jsonName != null)
                    Console.WriteLine(JsonProgressReporter.DoneLine(jsonName));
                return jsonExit;
            }

            // Redirected stdout (pipe/file/CI): Spectre's Live display needs a
            // real console handle and crashes with IOException otherwise.
            if (frontEnd == ProgressFrontEnd.PlainText)
            {
                var (plainExit, plainName) = await CreateVmAsync(services, vmSettings, vmCustomizations, galleryItem,
                    new PlainTextProgressReporter(), jsonMode, ct);
                Console.WriteLine(plainExit == ExitCodes.Success
                    ? $"[Done] VM '{plainName ?? vmSettings.VMName}' created successfully."
                    : "[Done] VM creation failed.");
                return plainExit;
            }

            // Rich console output
            AnsiConsole.MarkupLine($"[bold]Creating VM:[/] {Markup.Escape(vmSettings.VMName)}");
            AnsiConsole.MarkupLine($"  Image    : {Markup.Escape(galleryItem.Name ?? string.Empty)}" +
                (string.IsNullOrEmpty(galleryItem.Version) || galleryItem.Version == "Unknown"
                    ? ""
                    : $" ({Markup.Escape(galleryItem.Version)})"));
            AnsiConsole.MarkupLine($"  Memory   : {vmSettings.MemoryInMB} MB");
            AnsiConsole.MarkupLine($"  CPUs     : {vmSettings.CPUCount}");
            if (!string.IsNullOrEmpty(vmSettings.SwitchName))
                AnsiConsole.MarkupLine($"  Switch   : {Markup.Escape(vmSettings.SwitchName)}");
            if (!string.IsNullOrEmpty(vmSettings.Folder))
                AnsiConsole.MarkupLine($"  Folder   : {Markup.Escape(vmSettings.Folder)}");
            if (vmSettings.Tags.Count > 0)
                AnsiConsole.MarkupLine($"  Tags     : {Markup.Escape(string.Join(", ", vmSettings.Tags))}");
            if (vmCustomizations.HasStaticNetwork)
            {
                string network = vmCustomizations.StaticIp!;
                if (!string.IsNullOrEmpty(vmCustomizations.StaticGateway))
                    network += $" gw {vmCustomizations.StaticGateway}";
                if (!string.IsNullOrEmpty(vmCustomizations.StaticDns))
                    network += $" dns {vmCustomizations.StaticDns}";
                AnsiConsole.MarkupLine($"  Network  : {Markup.Escape(network)} (static)");
            }
            AnsiConsole.MarkupLine(string.Empty);

            int exitCode = ExitCodes.Success;
            string? createdName = null;
            ConsoleProgressReporter? consoleReporter = null;

            var table = new Table().Border(TableBorder.Rounded);
            table.AddColumn("[bold]Phase[/]");
            table.AddColumn("[bold]Status[/]");

            await AnsiConsole.Live(table)
                .StartAsync(async liveCtx =>
                {
                    consoleReporter = new ConsoleProgressReporter(table, liveCtx);
                    (exitCode, createdName) = await CreateVmAsync(services, vmSettings, vmCustomizations, galleryItem,
                        consoleReporter, jsonMode, ct);
                });

            if (exitCode == ExitCodes.Success)
                AnsiConsole.MarkupLine($"\n[green bold]✓ VM '{Markup.Escape(createdName ?? vmSettings.VMName)}' created successfully.[/]");
            else
                AnsiConsole.MarkupLine($"\n[red bold]✗ VM creation failed.[/]");

            return exitCode;
        }

        /// <summary>
        /// Runs the deployment; on success also returns the created VM's
        /// actual (timestamped) name.
        /// </summary>
        private static async Task<(int ExitCode, string? VmName)> CreateVmAsync(
            IServiceProvider services,
            VmSettings vmSettings,
            VmCustomizations vmCustomizations,
            GalleryItem galleryItem,
            IProgress<CreateVMProgressInfo> reporter,
            bool jsonMode,
            CancellationToken ct)
        {
            try
            {
                var creator = services.GetRequiredService<CreateVM>();
                string vmName = await creator.StartCreateVMAsync(vmSettings, vmCustomizations, galleryItem, ct, reporter);
                return (ExitCodes.Success, vmName);
            }
            catch (OperationCanceledException)
            {
                PrintError(jsonMode, "Cancelled", "VM creation was cancelled.");
                return (ExitCodes.Cancelled, null);
            }
            catch (Exception ex) when (IsHyperVException(ex))
            {
                PrintError(jsonMode, "HyperV", ex.Message);
                return (ExitCodes.HyperVError, null);
            }
            catch (Exception ex)
            {
                PrintError(jsonMode, "Error", ex.Message);
                return (ExitCodes.VmCreationFailed, null);
            }
        }

        private static async Task<GalleryItem?> ResolveGalleryItemAsync(
            IServiceProvider services,
            string search,
            bool jsonMode,
            CancellationToken ct)
        {
            var galleryService = services.GetRequiredService<IGalleryService>();
            var items = new List<GalleryItem>();
            var droppedLegacy = false;
            foreach (var cached in galleryService.LoadFromCache())
            {
                // Migration: pre-variant caches hold the old Kali stable/weekly
                // twins; drop them and refetch so the single multi-release
                // item is available immediately instead of after the TTL.
                if (cached.IsLegacyReleaseCacheEntry())
                {
                    droppedLegacy = true;
                    continue;
                }
                items.Add(cached);
            }
            if (items.Count == 0 || droppedLegacy)
            {
                var all = new List<GalleryItem>();
                var seen = new HashSet<(string, string)>();
                await galleryService.LoadFromSourcesStreamingAsync(seen, batch => all.AddRange(batch), ct);
                galleryService.SaveCache(all);
                items = all;
            }

            // Exact name match first, then partial
            var match = items.FirstOrDefault(i =>
                string.Equals(i.Name, search, StringComparison.OrdinalIgnoreCase));

            if (match == null)
                match = items.FirstOrDefault(i =>
                    i.Name != null && i.Name.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);
            if (match == null)
                PrintError(jsonMode, "ImageNotFound",
                    $"No gallery image found matching '{search}'. Run 'vmcreate list' to see available images. " +
                    "Release variants (e.g. Kali weekly) are chosen with --release, not as a separate image name.");

            return match;
        }

        private static async Task<List<HtbVpnKey>?> DownloadHtbKeysAsync(
            IServiceProvider services,
            string token,
            string? types,
            bool jsonMode,
            CancellationToken ct)
        {
            try
            {
                var htbClient = services.GetRequiredService<IHtbApiClient>();
                var results = await htbClient.DownloadAllKeysAsync(token, ct);

                var keys = results
                    .Where(r => r.Success && r.Key != null &&
                                HtbApiClient.MatchesProductFilter(r.Product, types))
                    .Select(r => r.Key!)
                    .ToList();

                return keys;
            }
            catch (Exception ex)
            {
                PrintError(jsonMode, "HtbApi", $"Failed to download HTB VPN keys: {ex.Message}");
                return null;
            }
        }

        private static bool IsHyperVException(Exception ex) =>
            ex.Message.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("virtual machine management", StringComparison.OrdinalIgnoreCase)
            || ex.GetType().FullName?.Contains("PowerShell", StringComparison.OrdinalIgnoreCase) == true;

        private static void PrintError(bool jsonMode, string phase, string message)
        {
            if (jsonMode)
            {
                Console.Error.WriteLine(
                    System.Text.Json.JsonSerializer.Serialize(new { phase, error = message },
                    new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase }));
            }
            else
            {
                AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(message)}");
            }
        }

        private sealed class NullProgressReporter : IProgress<CreateVMProgressInfo>
        {
            public void Report(CreateVMProgressInfo value) { }
        }
    }

    internal sealed class CreateArgs
    {
        // All string members are optional CLI options — null means "not provided".
        public string? Image { get; set; }
        public string? ImageUri { get; set; }
        public string? Checksum { get; set; }
        public string? ChecksumUri { get; set; }
        public string? Name { get; set; }
        public int MemoryMb { get; set; }
        public int CpuCount { get; set; }
        public int DiskSizeGb { get; set; }
        public bool NoAutoDetectDisk { get; set; }
        public bool NoNestedVirt { get; set; }
        public bool NoCheckpoint { get; set; }
        public bool Replace { get; set; }
        public bool NoXrdp { get; set; }
        public string? RdpBackend { get; set; }
        public string? Desktop { get; set; }
        public string? Release { get; set; }
        public bool NoIntegrationServices { get; set; }
        public bool SkipUnattend { get; set; }
        public string? SwitchName { get; set; }
        public string? Folder { get; set; }
        public string[] Tags { get; set; } = Array.Empty<string>();
        public string? StaticIp { get; set; }
        public string? StaticGateway { get; set; }
        public string? StaticDns { get; set; }
        public string? DnsMode { get; set; }
        public string? Nameservers { get; set; }
        public string? SshKeyPath { get; set; }
        public string? CloudInitUserDataPath { get; set; }
        public bool NoTimezoneSync { get; set; }
        public string? HtbToken { get; set; }
        public string? HtbVpn { get; set; }
        public bool ElasticAi { get; set; }
        public bool ElasticAiNoTrial { get; set; }
        public string? OvpnPath { get; set; }
        public bool NoOpenVpn { get; set; }
        public string[] Options { get; set; } = Array.Empty<string>();
        public string? Format { get; set; }
        public bool Quiet { get; set; }
        public bool NonInteractive { get; set; }
    }
}
