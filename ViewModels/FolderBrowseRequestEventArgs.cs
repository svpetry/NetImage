using System;

namespace NetImage.ViewModels
{
    /// <summary>
    /// Requests that the view show a folder-browse dialog. The view sets
    /// <see cref="FolderName"/> when the user selects a folder.
    /// </summary>
    public class FolderBrowseRequestEventArgs : EventArgs
    {
        public FolderBrowseRequestEventArgs(string title)
        {
            Title = title;
        }

        public string Title { get; }
        public string? FolderName { get; set; }
    }
}
