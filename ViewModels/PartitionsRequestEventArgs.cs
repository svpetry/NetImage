using System.Collections.Generic;
using NetImage.Models;

namespace NetImage.ViewModels
{
    /// <summary>
    /// Requests that the view display MBR partition information.
    /// </summary>
    public class PartitionsRequestEventArgs : System.EventArgs
    {
        public PartitionsRequestEventArgs(IReadOnlyList<MbrPartition> partitions, uint bytesPerSector)
        {
            Partitions = partitions;
            BytesPerSector = bytesPerSector;
        }

        public IReadOnlyList<MbrPartition> Partitions { get; }
        public uint BytesPerSector { get; }
    }
}
