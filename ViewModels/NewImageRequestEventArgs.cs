using System;

namespace NetImage.ViewModels
{
    /// <summary>
    /// Requests that the view show the new-disk-image dialog. The view fills in the
    /// selected geometry and sets <see cref="Confirmed"/> when the user accepts.
    /// </summary>
    public class NewImageRequestEventArgs : EventArgs
    {
        public bool Confirmed { get; set; }
        public long SelectedSize { get; set; }
        public bool IsHardDisk { get; set; }
        public uint Cylinders { get; set; }
        public uint Heads { get; set; }
        public uint SectorsPerTrack { get; set; }
    }
}
