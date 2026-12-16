using System;

namespace NetImage.ViewModels
{
    /// <summary>
    /// Requests that the view show a save-file dialog. The view sets
    /// <see cref="Confirmed"/> and <see cref="FileName"/> when the user accepts.
    /// </summary>
    public class SaveFileRequestEventArgs : EventArgs
    {
        public SaveFileRequestEventArgs(string title, string filter, string fileName)
        {
            Title = title;
            Filter = filter;
            FileName = fileName;
        }

        public string Title { get; }
        public string Filter { get; }
        public string FileName { get; set; }
        public bool Confirmed { get; set; }
    }
}
