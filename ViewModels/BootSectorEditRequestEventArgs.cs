using System;

namespace NetImage.ViewModels
{
    /// <summary>
    /// Requests that the view show the boot-sector editor. The view sets
    /// <see cref="Confirmed"/> and <see cref="EditedBootSector"/> when the user saves.
    /// </summary>
    public class BootSectorEditRequestEventArgs : EventArgs
    {
        public BootSectorEditRequestEventArgs(byte[] bootSector)
        {
            BootSector = bootSector;
        }

        public byte[] BootSector { get; }
        public bool Confirmed { get; set; }
        public byte[]? EditedBootSector { get; set; }
    }
}
