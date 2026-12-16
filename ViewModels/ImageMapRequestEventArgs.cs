using System;
using NetImage.Workers;

namespace NetImage.ViewModels
{
    /// <summary>
    /// Requests that the view display the image/sector map dialog for the given worker.
    /// </summary>
    public class ImageMapRequestEventArgs : EventArgs
    {
        public ImageMapRequestEventArgs(DiskImageWorker worker)
        {
            Worker = worker;
        }

        public DiskImageWorker Worker { get; }
    }
}
