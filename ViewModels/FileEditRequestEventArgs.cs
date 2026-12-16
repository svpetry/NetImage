using System;

namespace NetImage.ViewModels
{
    /// <summary>
    /// Requests that the view show the text-file editor. The view sets
    /// <see cref="Confirmed"/> and <see cref="EditedContent"/> when the user saves.
    /// </summary>
    public class FileEditRequestEventArgs : EventArgs
    {
        public FileEditRequestEventArgs(string fileName, byte[] content, long? fileSize, DateTime? modified)
        {
            FileName = fileName;
            Content = content;
            FileSize = fileSize;
            Modified = modified;
        }

        public string FileName { get; }
        public byte[] Content { get; }
        public long? FileSize { get; }
        public DateTime? Modified { get; }
        public bool Confirmed { get; set; }
        public byte[]? EditedContent { get; set; }
    }
}
