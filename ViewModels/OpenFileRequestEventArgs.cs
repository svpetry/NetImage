using System;

namespace NetImage.ViewModels
{
    /// <summary>
    /// Requests that the view show an open-file dialog. The view sets
    /// <see cref="FileName"/> when the user selects a file.
    /// </summary>
    public class OpenFileRequestEventArgs : EventArgs
    {
        public OpenFileRequestEventArgs(string title, string filter)
        {
            Title = title;
            Filter = filter;
        }

        public string Title { get; }
        public string Filter { get; }
        public string? FileName { get; set; }
    }
}
