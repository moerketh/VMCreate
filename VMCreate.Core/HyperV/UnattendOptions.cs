using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace VMCreate
{
    /// <summary>
    /// What the unattend injection writes into a Windows VHDX: the local
    /// administrator account the answer file creates (and auto-logs on, and
    /// PowerShell Direct then uses), and which offline changes to make.
    /// </summary>
    public sealed record UnattendOptions(
        string Username,
        string Password,
        bool DisableDefender,
        bool DisableWindowsUpdate)
    {
        /// <summary>The account used when the gallery item names none.</summary>
        public const string DefaultUsername = "windev";
        public const string DefaultPassword = "windev";

        /// <summary>
        /// The options for deploying <paramref name="item"/>: its account (or the
        /// default), and an offline change wherever a planned step asks for one.
        /// </summary>
        public static UnattendOptions For(GalleryItem item, IEnumerable<ICustomizationStep> plannedSteps)
        {
            var preparations = plannedSteps.OfType<IOfflineWindowsPreparation>().ToList();
            return new UnattendOptions(
                string.IsNullOrEmpty(item.InitialUsername) ? DefaultUsername : item.InitialUsername,
                string.IsNullOrEmpty(item.InitialUsername) ? DefaultPassword : item.InitialPassword ?? string.Empty,
                preparations.Any(p => p.DisablesDefenderOffline),
                preparations.Any(p => p.DisablesWindowsUpdateOffline));
        }

        /// <summary>
        /// Encodes the options as one command-line word for the elevated
        /// child (<c>--inject-unattend &lt;vhdx&gt; &lt;options&gt;</c>): base64 of
        /// JSON, so no quoting can break.
        /// </summary>
        public string ToArgument()
            => Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(this)));

        /// <summary>Reverses <see cref="ToArgument"/>.</summary>
        /// <exception cref="FormatException">The argument is not valid options.</exception>
        public static UnattendOptions FromArgument(string argument)
        {
            try
            {
                var options = JsonSerializer.Deserialize<UnattendOptions>(Encoding.UTF8.GetString(Convert.FromBase64String(argument)));
                if (options is null || string.IsNullOrEmpty(options.Username) || options.Password is null)
                    throw new FormatException("The unattend options have no account.");
                return options;
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                throw new FormatException("The unattend options argument is not valid.", ex);
            }
        }

        /// <summary>Never print the password.</summary>
        public override string ToString()
            => $"UnattendOptions {{ Username = {Username}, DisableDefender = {DisableDefender}, DisableWindowsUpdate = {DisableWindowsUpdate} }}";
    }
}
