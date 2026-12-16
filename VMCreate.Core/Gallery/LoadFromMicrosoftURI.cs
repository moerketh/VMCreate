using Microsoft.Extensions.Logging;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VMCreate.Gallery
{
    public class LoadFromMicrosoftURI : IGalleryLoader
    {
        private readonly ILogger<LoadFromMicrosoftURI> _logger;
        private readonly IGalleryItemsParser _parser;

        public LoadFromMicrosoftURI(ILogger<LoadFromMicrosoftURI> logger, IGalleryItemsParser parser)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _parser = parser ?? throw new ArgumentNullException(nameof(parser));
        }

        /// <summary>
        /// Load Microsoft Default Hyper-V Gallery Items from URI
        /// </summary>
        public async Task<List<GalleryItem>> LoadGalleryItems(CancellationToken cancellationToken = default)
        {
            var galleryItems = new List<GalleryItem>();
            try
            {
                galleryItems = await _parser.LoadJsonFromUrl("https://go.microsoft.com/fwlink/?linkid=851584", cancellationToken);
                foreach (var item in galleryItems)
                    MarkWindows11(item);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading gallery items from Microsoft URI: {ErrorMessage}", ex.Message);
            }
            return galleryItems;
        }

        /// <summary>
        /// Deploys the feed's Windows 11 image the way VMCreate deploys Windows:
        /// an unattend answer file provisions a local administrator so OOBE needs
        /// no input and PowerShell Direct can run the Windows steps (such as the
        /// optional "Disable Microsoft Defender"). The feed names no account and
        /// gives the generic UEFI CA template, which does not trust the Windows
        /// boot manager; FLARE VM boots this same VHDX with MicrosoftWindows.
        /// </summary>
        internal static void MarkWindows11(GalleryItem item)
        {
            if (item.Name?.StartsWith("Windows 11", StringComparison.OrdinalIgnoreCase) != true)
                return;

            item.IsWindows = true;
            item.InitialUsername ??= UnattendOptions.DefaultUsername;
            item.InitialPassword ??= UnattendOptions.DefaultPassword;
            item.SecureBootTemplate = "MicrosoftWindows";
            item.Tags ??= new();
            if (!item.Tags.Contains("windows"))
                item.Tags.Add("windows");
        }
    }
}
