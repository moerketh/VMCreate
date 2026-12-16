namespace VMCreate
{
    /// <summary>
    /// Implemented by a Windows customization step that needs the image changed
    /// offline, before its first boot. The changes are made in the elevated
    /// unattend injection (the VHDX is mounted and its registry hives edited),
    /// where kernel-protected Defender keys can still be written. A change is
    /// made when any planned step asks for it.
    /// </summary>
    public interface IOfflineWindowsPreparation
    {
        /// <summary>
        /// Turn off Microsoft Defender: antivirus, real-time protection,
        /// Tamper Protection, SmartScreen, and their services.
        /// </summary>
        bool DisablesDefenderOffline { get; }

        /// <summary>
        /// Turn off Windows Update: its services and the automatic-update
        /// policies.
        /// </summary>
        bool DisablesWindowsUpdateOffline { get; }
    }
}
