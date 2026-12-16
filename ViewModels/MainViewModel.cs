using NetImage.Models;
using NetImage.Utils;
using NetImage.Workers;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace NetImage.ViewModels
{
    public class MainViewModel : INotifyPropertyChanged
    {
        private const string ApplicationName = "NetImage";
        private const string RepositoryUrl = "https://github.com/svpetry/NetImage";
        private string _statusText = "Ready";
        private string _diskSpaceText = string.Empty;
        private string _filesystemTypeText = string.Empty;
        private DiskImageWorker? _imageWorker;
        private TreeItem? _currentFolder;
        private TreeItem? _selectedItem;
        private readonly ObservableCollection<TreeItem> _selectedItems = new();
        private bool _hasUnsavedChanges;
        private bool _isBusy;
        private bool _hasImageError;
        private string _imageErrorMessage = string.Empty;
        private bool _isProgressVisible;
        private bool _isProgressIndeterminate;
        private double _progressValue;
        private string _progressText = string.Empty;
        private bool _isSaveInProgress;
        private bool _isCloseInProgress;
        private readonly Func<string?> _promptForSavePath;

        public event EventHandler<string>? AddError;
        public event EventHandler<string>? NewImageError;

        // Dialog requests. The view owns all WPF dialog types; the view model only
        // asks for a result through these events (see AGENTS.md MVVM rules).
        public event EventHandler<NewImageRequestEventArgs>? NewImageRequested;
        public event EventHandler<OpenFileRequestEventArgs>? OpenFileRequested;
        public event EventHandler<SaveFileRequestEventArgs>? SaveFileRequested;
        public event EventHandler<FolderBrowseRequestEventArgs>? FolderBrowseRequested;
        public event EventHandler<FileEditRequestEventArgs>? FileEditRequested;
        public event EventHandler<BootSectorEditRequestEventArgs>? BootSectorEditRequested;
        public event EventHandler<ImageMapRequestEventArgs>? ImageMapRequested;
        public event EventHandler<PartitionsRequestEventArgs>? PartitionsRequested;

        public event EventHandler<CreateFolderRequestEventArgs>? CreateFolderRequested;
        public event EventHandler<AboutRequestEventArgs>? AboutRequested;
        public event EventHandler<string>? CreateFolderError;
        public event EventHandler<string>? DeleteError;

        public event EventHandler<string>? ExtractError;
        public event EventHandler<FormatRequestEventArgs>? FormatRequested;

        public event EventHandler<string>? SaveError;
        public event EventHandler<CloseImageRequestEventArgs>? CloseImageRequested;

        public event EventHandler<RenameRequestEventArgs>? RenameRequested;
        public event EventHandler<string>? RenameError;
        public event EventHandler<string>? MoveError;
        public event EventHandler? TreeViewBuilt;
        public event EventHandler<FolderSizeEventArgs>? FolderSizeRequested;

        public MainViewModel()
        {
            AboutCommand = new ActionCommand(ExecuteAbout);
            NewCommand = new ActionCommand(ExecuteNew);
            OpenCommand = new ActionCommand(ExecuteOpen);
            CloseCommand = new ActionCommand(ExecuteClose) { Enabled = false };
            AddCommand = new ActionCommand(ExecuteAdd) { Enabled = false };
            AddFolderCommand = new ActionCommand(ExecuteAddFolder) { Enabled = false };
            CreateFolderCommand = new ActionCommand(ExecuteCreateFolder) { Enabled = false };
            DeleteCommand = new ActionCommand(ExecuteDelete) { Enabled = false };
            ExtractCommand = new ActionCommand(ExecuteExtract) { Enabled = false };
            FormatCommand = new ActionCommand(ExecuteFormat) { Enabled = false };
            EditCommand = new ActionCommand(ExecuteEdit) { Enabled = false };
            RenameCommand = new ActionCommand(ExecuteRename) { Enabled = false };
            BootSectorCommand = new ActionCommand(ExecuteBootSector) { Enabled = false };
            PartitionsCommand = new ActionCommand(ExecutePartitions) { Enabled = false };
            ImageMapCommand = new ActionCommand(ExecuteImageMap) { Enabled = false };
            SizeCommand = new ActionCommand(ExecuteSize) { Enabled = false };
            SaveCommand = new ActionCommand(ExecuteSave) { Enabled = false };
            SaveAsCommand = new ActionCommand(ExecuteSaveAs) { Enabled = false };
            TreeItems = new ObservableCollection<TreeItem>();

            _promptForSavePath = () =>
            {
                var fileName = _imageWorker != null && !string.IsNullOrEmpty(_imageWorker.FilePath)
                    ? System.IO.Path.GetFileName(_imageWorker.FilePath)
                    : "newdisk.img";

                return PromptForSaveFile("Save Disk Image As", fileName);
            };

            System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        /// <summary>Returns the standard disk-image file filter used by save dialogs.</summary>
        private const string DiskImageFilter = "Disk Image Files|*.ima;*.img|All Files|*.*";

        private string? PromptForOpenFile(string title, string filter)
        {
            var args = new OpenFileRequestEventArgs(title, filter);
            OpenFileRequested?.Invoke(this, args);
            return string.IsNullOrEmpty(args.FileName) ? null : args.FileName;
        }

        private string? PromptForSaveFile(string title, string fileName)
        {
            var args = new SaveFileRequestEventArgs(title, DiskImageFilter, fileName);
            SaveFileRequested?.Invoke(this, args);
            return args.Confirmed && !string.IsNullOrEmpty(args.FileName) ? args.FileName : null;
        }

        private string? PromptForFolder(string title)
        {
            var args = new FolderBrowseRequestEventArgs(title);
            FolderBrowseRequested?.Invoke(this, args);
            return string.IsNullOrEmpty(args.FolderName) ? null : args.FolderName;
        }

        private NewImageRequestEventArgs RequestNewImage()
        {
            var args = new NewImageRequestEventArgs();
            NewImageRequested?.Invoke(this, args);
            return args;
        }

        public ActionCommand AboutCommand { get; }
        public ActionCommand NewCommand { get; }
        public ActionCommand OpenCommand { get; }
        public ActionCommand CloseCommand { get; }
        public ActionCommand AddCommand { get; }
        public ActionCommand AddFolderCommand { get; }
        public ActionCommand CreateFolderCommand { get; }
        public ActionCommand DeleteCommand { get; }
        public ActionCommand ExtractCommand { get; }
        public ActionCommand FormatCommand { get; }
        public ActionCommand EditCommand { get; }
        public ActionCommand RenameCommand { get; }
        public ActionCommand BootSectorCommand { get; }
        public ActionCommand PartitionsCommand { get; }
        public ActionCommand ImageMapCommand { get; }
        public ActionCommand SizeCommand { get; }
        public ActionCommand SaveCommand { get; }
        public ActionCommand SaveAsCommand { get; }
        public string ApplicationVersion => GetApplicationVersion();
        public string WindowTitle => $"{ApplicationName} {ApplicationVersion}";

        public string StatusText
        {
            get => _statusText;
            set
            {
                _statusText = value;
                OnPropertyChanged();
            }
        }

        public string DiskSpaceText
        {
            get => _diskSpaceText;
            private set
            {
                _diskSpaceText = value;
                OnPropertyChanged();
            }
        }

        public string FilesystemTypeText
        {
            get => _filesystemTypeText;
            private set
            {
                _filesystemTypeText = value;
                OnPropertyChanged();
            }
        }

        public bool IsBusy
        {
            get => _isBusy;
            private set
            {
                if (_isBusy == value)
                    return;

                _isBusy = value;
                OnPropertyChanged();
            }
        }

        public bool HasImageError
        {
            get => _hasImageError;
            private set
            {
                if (_hasImageError == value)
                    return;

                _hasImageError = value;
                OnPropertyChanged();
            }
        }

        public string ImageErrorMessage
        {
            get => _imageErrorMessage;
            private set
            {
                if (string.Equals(_imageErrorMessage, value, StringComparison.Ordinal))
                    return;

                _imageErrorMessage = value;
                OnPropertyChanged();
            }
        }

        public bool IsProgressVisible
        {
            get => _isProgressVisible;
            private set
            {
                if (_isProgressVisible == value)
                    return;

                _isProgressVisible = value;
                OnPropertyChanged();
            }
        }

        public bool IsProgressIndeterminate
        {
            get => _isProgressIndeterminate;
            private set
            {
                if (_isProgressIndeterminate == value)
                    return;

                _isProgressIndeterminate = value;
                OnPropertyChanged();
            }
        }

        public double ProgressValue
        {
            get => _progressValue;
            private set
            {
                if (double.IsNaN(value) || double.IsInfinity(value))
                {
                    value = 0;
                }

                if (Math.Abs(_progressValue - value) < double.Epsilon)
                    return;

                _progressValue = value;
                OnPropertyChanged();
            }
        }

        public string ProgressText
        {
            get => _progressText;
            private set
            {
                if (string.Equals(_progressText, value, StringComparison.Ordinal))
                    return;

                _progressText = value;
                OnPropertyChanged();
            }
        }

        public ObservableCollection<TreeItem> TreeItems { get; }

        public bool HasUnsavedChanges
        {
            get => _hasUnsavedChanges;
            private set
            {
                _hasUnsavedChanges = value;
                OnPropertyChanged();
            }
        }

        public TreeItem? CurrentFolder
        {
            get => _currentFolder;
            set
            {
                _currentFolder = value;
                OnPropertyChanged();
            }
        }

        /// <summary>The currently selected node in the tree view, set from code-behind.</summary>
        public TreeItem? SelectedItem
        {
            get => _selectedItem;
            set
            {
                _selectedItem = value;
                OnPropertyChanged();
                UpdateCommandStates();
            }
        }

        /// <summary>Collection of selected items in the ListView (supports multiselect).</summary>
        public ObservableCollection<TreeItem> SelectedItems => _selectedItems;

        /// <summary>
        /// Returns true if the file has a known binary extension.
        /// Based on common DOS/Windows binary file types from the DOS era and beyond.
        /// </summary>
        private static bool IsBinaryFile(string fileName)
        {
            var extension = System.IO.Path.GetExtension(fileName).ToUpperInvariant();
            return BinaryExtensions.Contains(extension);
        }

        // Known binary file extensions (DOS era and common Windows formats)
        private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            // Executables
            ".COM", ".EXE", ".PIF", ".SCR", ".DRV", ".DLL",
            // Archives
            ".ZIP", ".ARC", ".LZH", ".LHA", ".ARJ", ".CAB", ".TAR", ".GZ", ".BZ2",
            // Disk images
            ".IMG", ".IMA", ".ISO", ".BIN", ".FDI", ".DD",
            // Compiled code / object files
            ".OBJ", ".O", ".LIB", ".A",
            // Bitmapped images
            ".BMP", ".GIF", ".JPG", ".JPEG", ".PNG", ".TIF", ".TIFF", ".ICO", ".CUR", ".PCX", ".TGA",
            // Audio/video
            ".WAV", ".MP3", ".WMA", ".AVI", ".MPG", ".MPEG", ".MOV", ".RM", ".ASF",
            // Fonts
            ".FON", ".TTF", ".OTF", ".FNT",
            // Database / data files
            ".DBF", ".MDB", ".ACCDB",
            // Microsoft Office (pre-2007 binary formats)
            ".XLS", ".PPT",
            // Compiled HTML
            ".CHM",
            // Cabinet / compressed
            ".CAB", ".Z",
            // Other binary
            ".PRN", ".PS", ".PCL", ".EOT", ".CAB"
        };

        private async void ExecuteNew(object? parameter) => await ExecuteNewAsync();

        private async Task ExecuteNewAsync()
        {
            if (_imageWorker != null && _hasUnsavedChanges)
            {
                var args = new CloseImageRequestEventArgs();
                CloseImageRequested?.Invoke(this, args);

                if (!args.AllowClose)
                    return;

                if (args.SaveChanges && !await SaveCurrentImageBeforeDiscardingAsync())
                    return;
            }

            var request = RequestNewImage();
            if (!request.Confirmed || request.SelectedSize == 0)
                return;

            // Create new image worker with blank FAT image, keeping the previous state so a failed
            // creation can be rolled back instead of leaving a half-initialized image in place.
            var previousWorker = _imageWorker;
            var previousHasUnsavedChanges = _hasUnsavedChanges;

            try
            {
                var worker = new DiskImageWorker(string.Empty);

                if (request.IsHardDisk)
                {
                    await Task.Run(() => worker.CreateHardDiskImage(request.Cylinders, request.Heads, request.SectorsPerTrack, "DISK"));
                }
                else
                {
                    await Task.Run(() => worker.CreateBlankImage(request.SelectedSize, "DISK"));
                }

                _imageWorker = worker;
                HasUnsavedChanges = false;
                HasImageError = false;
                ImageErrorMessage = string.Empty;
                ResetProgress();
            }
            catch (Exception ex)
            {
                _imageWorker = previousWorker;
                HasUnsavedChanges = previousHasUnsavedChanges;

                BuildTreeView();
                RefreshDiskSpaceText();
                UpdateCommandStates();

                NewImageError?.Invoke(this, $"Could not create disk image:\n{ex.Message}");
                return;
            }

            BuildTreeView();
            RefreshDiskSpaceText();
            UpdateCommandStates();

            var sizeMB = request.SelectedSize / (1024.0 * 1024.0);
            StatusText = request.IsHardDisk
                ? $"New {sizeMB:F2} MB hard disk image created ({request.Cylinders}x{request.Heads}x{request.SectorsPerTrack})"
                : $"New {request.SelectedSize / 1024} KB floppy disk image created";
        }

        private void ExecuteAbout(object? parameter)
        {
            AboutRequested?.Invoke(this, new AboutRequestEventArgs(ApplicationName, ApplicationVersion, RepositoryUrl));
        }

        private async void ExecuteOpen(object? parameter) => await ExecuteOpenAsync();

        private async Task ExecuteOpenAsync()
        {
            if (_imageWorker != null && _hasUnsavedChanges)
            {
                var args = new CloseImageRequestEventArgs();
                CloseImageRequested?.Invoke(this, args);

                if (!args.AllowClose)
                    return;

                if (args.SaveChanges && !await SaveCurrentImageBeforeDiscardingAsync())
                    return;
            }

            var fileName = PromptForOpenFile("Open Disk Image", DiskImageFilter);
            if (!string.IsNullOrEmpty(fileName))
            {
                await OpenImageFileAsync(fileName);
            }
        }

        /// <summary>
        /// Opens an image file by path. Used for command-line arguments and file associations.
        /// </summary>
        public async Task OpenImageFileAsync(string filePath)
        {
            var worker = new DiskImageWorker(filePath);
            try
            {
                await RunBusyOperationAsync(
                    "Opening image...",
                    () => Task.Run(() => worker.OpenAsync()),
                    progressText: System.IO.Path.GetFileName(filePath));
            }
            catch (Exception ex)
            {
                var message = $"Could not open image: {ex.Message}";
                StatusText = message;
                ImageErrorMessage = message;
                HasImageError = true;
                return;
            }

            if (!worker.IsLoaded)
            {
                var message = worker.FilesystemType == DiskImageWorker.FatType.Fat32
                    ? "FAT32 images are not supported"
                    : "Image is not formatted or has an unsupported format";
                StatusText = message;
                ImageErrorMessage = message;
                HasImageError = true;
                return;
            }

            // A successful open replaces all previous state; never carry a stale
            // dirty flag, progress display, or selection into the new image.
            _imageWorker = worker;
            HasUnsavedChanges = false;
            HasImageError = false;
            ImageErrorMessage = string.Empty;
            ResetProgress();
            ClearSelectedItems();
            BuildTreeView();
            RefreshDiskSpaceText();
            UpdateCommandStates();
            StatusText = $"Opened: {filePath}";
        }

        private void BuildTreeView()
        {
            var currentFolderPath = GetFolderPathToRestore();
            var expandedPaths = CollectExpandedPaths(TreeItems);

            TreeItems.Clear();
            ClearSelectedItems();
            CurrentFolder = null;
            SelectedItem = null;

            var rootNode = new TreeItem(_imageWorker?.VolumeLabel ?? string.Empty, string.Empty);
            var nodeByPath = new Dictionary<string, TreeItem>(StringComparer.OrdinalIgnoreCase);
            nodeByPath[""] = rootNode;

            if (_imageWorker == null || _imageWorker.FilesAndFolders.Count == 0)
            {
                rootNode.IsExpanded = true;
                TreeItems.Add(rootNode);
                CurrentFolder = rootNode;
                SelectedItem = rootNode;
                rootNode.IsSelected = true;
                TreeViewBuilt?.Invoke(this, EventArgs.Empty);
                return;
            }

            foreach (var entry in _imageWorker.FilesAndFolders)
            {
                var parts = entry.Path.Split('\\');
                TreeItem currentParent = rootNode;
                var pathSoFar = string.Empty;

                for (int i = 0; i < parts.Length; i++)
                {
                    var part = parts[i];
                    var isLeaf = i == parts.Length - 1;
                    var nodePath = i == 0 ? part : $"{pathSoFar}\\{part}";

                    if (!nodeByPath.TryGetValue(nodePath, out var node))
                    {
                        node = new TreeItem(part, nodePath, isLeaf ? entry.Size : null, isLeaf ? entry.Modified : null);
                        nodeByPath[nodePath] = node;

                        if (node.IsFolder)
                        {
                            currentParent.Children.Add(node);
                        }
                        currentParent.Items.Add(node);
                    }

                    currentParent = node;
                    pathSoFar = nodePath;
                }
            }

            rootNode.IsExpanded = true;
            TreeItems.Add(rootNode);

            var restoredFolder = ResolveFolderToRestore(nodeByPath, currentFolderPath);

            // Restore expansion state for all previously expanded folders
            foreach (var path in expandedPaths)
            {
                if (nodeByPath.TryGetValue(path, out var node))
                    node.IsExpanded = true;
            }
            ExpandFolderPath(nodeByPath, restoredFolder.Path);

            CurrentFolder = restoredFolder;
            SelectedItem = restoredFolder;
            restoredFolder.IsSelected = true;
            restoredFolder.IsExpanded = true;

            // Notify the view that the tree has been rebuilt
            TreeViewBuilt?.Invoke(this, EventArgs.Empty);
        }

        private static HashSet<string> CollectExpandedPaths(IEnumerable<TreeItem> nodes)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var stack = new Stack<IEnumerator<TreeItem>>();

            var enumerator = nodes.GetEnumerator();
            while (true)
            {
                while (enumerator.MoveNext())
                {
                    var node = enumerator.Current;
                    if (node.IsExpanded && node.IsFolder)
                        paths.Add(node.Path);

                    if (node.IsExpanded && node.Children.Count > 0)
                    {
                        stack.Push(enumerator);
                        enumerator = node.Children.GetEnumerator();
                    }
                }

                enumerator.Dispose();
                if (stack.Count == 0)
                    break;

                enumerator = stack.Pop();
            }

            return paths;
        }

        private string? GetFolderPathToRestore()
        {
            if (_currentFolder != null)
                return _currentFolder.Path;

            if (_selectedItem == null)
                return null;

            return _selectedItem.IsFolder ? _selectedItem.Path : GetParentFolderPath(_selectedItem.Path);
        }

        private static TreeItem ResolveFolderToRestore(IReadOnlyDictionary<string, TreeItem> nodeByPath, string? folderPath)
        {
            var candidatePath = folderPath;
            while (candidatePath != null)
            {
                if (nodeByPath.TryGetValue(candidatePath, out var folder))
                    return folder;

                candidatePath = GetParentFolderPath(candidatePath);
            }

            return nodeByPath[string.Empty];
        }

        private static void ExpandFolderPath(IReadOnlyDictionary<string, TreeItem> nodeByPath, string folderPath)
        {
            if (string.IsNullOrEmpty(folderPath))
                return;

            var pathParts = folderPath.Split('\\');
            var pathSoFar = string.Empty;
            foreach (var part in pathParts)
            {
                pathSoFar = string.IsNullOrEmpty(pathSoFar) ? part : $"{pathSoFar}\\{part}";
                if (nodeByPath.TryGetValue(pathSoFar, out var folder))
                {
                    folder.IsExpanded = true;
                }
            }
        }

        private void ClearSelectedItems()
        {
            while (_selectedItems.Count > 0)
            {
                _selectedItems.RemoveAt(0);
            }
        }

        private async void ExecuteClose(object? parameter) => await CloseImageAsync();

        /// <summary>
        /// Closes the current image, saving first when the view requests it.
        /// Returns true when the image was closed (or no image was open) and false
        /// when the user cancelled or saving failed. Callers such as the window
        /// closing handler can await this instead of guessing when the save finished.
        /// </summary>
        public async Task<bool> CloseImageAsync()
        {
            // Never start a second close while one is pending, and never race a
            // save (including the one started by SaveImageAsync) against closing.
            if (_isCloseInProgress || _isSaveInProgress || IsBusy)
                return false;

            if (_imageWorker == null)
                return true;

            _isCloseInProgress = true;
            try
            {
                if (_hasUnsavedChanges)
                {
                    var args = new CloseImageRequestEventArgs();
                    CloseImageRequested?.Invoke(this, args);

                    if (!args.AllowClose)
                        return false;

                    if (args.SaveChanges && !await SaveCurrentImageBeforeDiscardingAsync())
                        return false;
                }

                _imageWorker = null;
                HasUnsavedChanges = false;
                HasImageError = false;
                ImageErrorMessage = string.Empty;
                TreeItems.Clear();
                CurrentFolder = null;
                SelectedItem = null;
                ClearSelectedItems();
                ClearDiskSpaceText();
                FilesystemTypeText = string.Empty;
                ResetProgress();
                UpdateCommandStates();
                StatusText = "Ready";
                return true;
            }
            finally
            {
                _isCloseInProgress = false;
            }
        }

        private async void ExecuteCreateFolder(object? parameter) => await ExecuteCreateFolderAsync();

        private async Task ExecuteCreateFolderAsync()
        {
            if (_imageWorker == null || IsBusy)
                return;

            var worker = _imageWorker;
            var args = new CreateFolderRequestEventArgs();
            CreateFolderRequested?.Invoke(this, args);

            if (string.IsNullOrWhiteSpace(args.FolderName))
                return;

            var targetDir = GetSelectedFolderPath();

            try
            {
                await RunBusyOperationAsync(
                    "Creating folder...",
                    () => Task.Run(() => worker.CreateFolder(targetDir, args.FolderName)),
                    progressText: args.FolderName);
            }
            catch (Exception ex)
            {
                CreateFolderError?.Invoke(this, $"Could not create folder:\n{ex.Message}");
                return;
            }

            BuildTreeView();
            RefreshDiskSpaceText();
            HasUnsavedChanges = true;

            var location = string.IsNullOrEmpty(targetDir) ? "root" : targetDir;
            StatusText = $"Created folder '{args.FolderName}' in {location}";
        }

        private async void ExecuteAdd(object? parameter) => await ExecuteAddAsync();

        private async Task ExecuteAddAsync()
        {
            if (_imageWorker == null || IsBusy)
                return;

            var worker = _imageWorker;
            var hostPath = PromptForOpenFile("Select file to add to disk image", "All Files|*.*");
            if (string.IsNullOrEmpty(hostPath))
                return;

            var fileName = System.IO.Path.GetFileName(hostPath);
            var targetDir = GetSelectedFolderPath();

            try
            {
                await RunBusyOperationAsync(
                    "Adding file...",
                    async () =>
                    {
                        var content = await Task.Run(() => System.IO.File.ReadAllBytes(hostPath));
                        var freeBytes = worker.GetFreeBytes();
                        if (content.Length > freeBytes)
                        {
                            throw new InvalidOperationException(BuildNotEnoughSpaceMessage("File size", content.Length, freeBytes));
                        }

                        await Task.Run(() => worker.AddFile(targetDir, fileName, content));
                    },
                    progressText: fileName);
            }
            catch (Exception ex)
            {
                AddError?.Invoke(this, $"Could not add the selected file:\n{ex.Message}");
                return;
            }

            BuildTreeView();
            RefreshDiskSpaceText();
            HasUnsavedChanges = true;

            var location = string.IsNullOrEmpty(targetDir) ? "root" : targetDir;
            StatusText = $"Added '{fileName}' to {location}";
        }

        private async void ExecuteAddFolder(object? parameter) => await ExecuteAddFolderAsync();

        private async Task ExecuteAddFolderAsync()
        {
            if (_imageWorker == null || IsBusy)
                return;

            var worker = _imageWorker;
            var hostPath = PromptForFolder("Select folder to add to disk image");
            if (string.IsNullOrEmpty(hostPath))
                return;

            var folderName = new DirectoryInfo(hostPath).Name;

            var targetDir = GetSelectedFolderPath();

            try
            {
                await RunBusyOperationAsync(
                    "Scanning folder...",
                    async () =>
                    {
                        var totalSize = await Task.Run(() => CalculateDirectorySize(hostPath));
                        var freeBytes = worker.GetFreeBytes();
                        if (totalSize > freeBytes)
                        {
                            throw new InvalidOperationException(BuildNotEnoughSpaceMessage("Folder size", totalSize, freeBytes));
                        }

                        ApplyOperationProgress("Adding folder...", new OperationProgress(0, totalSize, folderName));
                        await worker.AddHostDirectoryAsync(
                            targetDir,
                            hostPath,
                            totalSize,
                            CreateProgressReporter("Adding folder..."));
                    },
                    progressText: folderName);
            }
            catch (Exception ex)
            {
                AddError?.Invoke(this, $"Could not add the selected folder:\n{ex.Message}");
                return;
            }

            BuildTreeView();
            RefreshDiskSpaceText();
            HasUnsavedChanges = true;

            var location = string.IsNullOrEmpty(targetDir) ? "root" : targetDir;
            StatusText = $"Added folder '{folderName}' to {location}";
        }

        private async void ExecuteDelete(object? parameter) => await ExecuteDeleteAsync();

        private async Task ExecuteDeleteAsync()
        {
            if (_imageWorker == null || IsBusy)
                return;

            // Get items to delete: use SelectedItems if multiselect, otherwise fall back to _selectedItem
            var itemsToDelete = _selectedItems.Count > 0
                ? _selectedItems.ToList()
                : (_selectedItem != null ? new List<TreeItem> { _selectedItem } : null);

            if (itemsToDelete == null || itemsToDelete.Count == 0)
                return;

            // Filter out the root node (empty path) - cannot be deleted
            var rootNode = itemsToDelete.FirstOrDefault(i => string.IsNullOrEmpty(i.Path));
            if (rootNode != null)
            {
                itemsToDelete.Remove(rootNode);
                if (itemsToDelete.Count == 0)
                    return;
            }

            var worker = _imageWorker;

            try
            {
                var paths = itemsToDelete.Select(item => item.Path).ToList();
                await RunBusyOperationAsync(
                    "Deleting...",
                    () => Task.Run(() => worker.DeleteEntries(paths)),
                    isIndeterminate: true,
                    progressText: itemsToDelete.Count > 1 ? $"{itemsToDelete.Count} items" : itemsToDelete[0].Name);
            }
            catch (Exception ex)
            {
                DeleteError?.Invoke(this, ex.Message);
                return;
            }

            BuildTreeView();
            RefreshDiskSpaceText();
            HasUnsavedChanges = true;
            StatusText = itemsToDelete.Count > 1
                ? $"Deleted {itemsToDelete.Count} items"
                : $"Deleted '{itemsToDelete[0].Name}'";
        }

        public async Task MoveItemsAsync(IEnumerable<TreeItem> itemsToMove, string targetDirectory)
        {
            if (_imageWorker == null || IsBusy)
                return;

            var worker = _imageWorker;
            var itemList = itemsToMove.ToList();

            // Filter out folders (cannot move folders for now)
            var filesToMove = itemList.Where(i => !i.IsFolder).ToList();

            // Filter out files already in the target directory
            filesToMove = filesToMove
                .Where(f => !string.Equals(GetParentFolderPath(f.Path), targetDirectory, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (filesToMove.Count == 0)
                return;

            try
            {
                var paths = filesToMove.Select(item => item.Path).ToList();
                await RunBusyOperationAsync(
                    "Moving...",
                    () => Task.Run(() => worker.MoveEntries(paths, targetDirectory)),
                    isIndeterminate: true,
                    progressText: filesToMove.Count > 1 ? $"{filesToMove.Count} files" : filesToMove[0].Name);
            }
            catch (Exception ex)
            {
                MoveError?.Invoke(this, ex.Message);
                return;
            }

            BuildTreeView();
            RefreshDiskSpaceText();
            HasUnsavedChanges = true;
            StatusText = filesToMove.Count > 1
                ? $"Moved {filesToMove.Count} files"
                : $"Moved '{filesToMove[0].Name}'";
        }

        private async void ExecuteExtract(object? parameter) => await ExecuteExtractAsync();

        private async Task ExecuteExtractAsync()
        {
            if (_imageWorker == null || IsBusy)
                return;

            // Get items to extract: use SelectedItems if multiselect, otherwise fall back to _selectedItem
            var itemsToExtract = _selectedItems.Count > 0
                ? _selectedItems.ToList()
                : (_selectedItem != null ? new List<TreeItem> { _selectedItem } : null);

            if (itemsToExtract == null || itemsToExtract.Count == 0)
                return;

            var worker = _imageWorker;

            // Determine extraction mode based on selection
            var hasFolders = itemsToExtract.Any(i => i.IsFolder);
            var hasFiles = itemsToExtract.Any(i => !i.IsFolder);
            var isSingleItem = itemsToExtract.Count == 1;

            // If mixed selection or multiple folders, require folder destination
            if (hasFolders && hasFiles || (hasFolders && itemsToExtract.Count > 1))
            {
                var destPath = PromptForFolder("Select Destination Folder");
                if (string.IsNullOrEmpty(destPath))
                    return;

                try
                {
                    await RunBusyOperationAsync(
                        "Extracting...",
                        async () =>
                        {
                            long totalBytes = 0;
                            foreach (var item in itemsToExtract)
                            {
                                if (item.IsFolder)
                                {
                                    var destFullPath = DiskImageWorker.ResolveSafeDestinationPath(destPath, item.Name);
                                    if (destFullPath == null)
                                        continue;
                                    var folderSize = CalculateFolderSize(item.Path);
                                    totalBytes += folderSize;
                                    await worker.ExtractFolderAsync(item.Path, destPath, destFullPath, CreateProgressReporter("Extracting..."));
                                }
                                else
                                {
                                    var content = worker.GetFileContent(item.Path);
                                    if (content != null)
                                    {
                                        if (!DiskImageWorker.TryWriteFileWithinRoot(destPath, item.Name, content))
                                            continue;
                                        totalBytes += content.Length;
                                    }
                                }
                            }
                        },
                        progressText: $"{itemsToExtract.Count} items");
                    StatusText = $"Extracted {itemsToExtract.Count} items to '{destPath}'";
                }
                catch (Exception ex)
                {
                    ExtractError?.Invoke(this, $"Failed to extract items:\n{ex.Message}");
                }
            }
            else if (hasFolders)
            {
                // Only folders selected
                var targetFolder = PromptForFolder("Select Destination Folder");
                if (string.IsNullOrEmpty(targetFolder))
                    return;

                try
                {
                    foreach (var item in itemsToExtract)
                    {
                        if (item.IsFolder)
                        {
                            var destPath = isSingleItem && string.IsNullOrEmpty(item.Path)
                                ? targetFolder
                                : DiskImageWorker.ResolveSafeDestinationPath(targetFolder, item.Name);

                            if (destPath == null)
                                continue;

                            await RunBusyOperationAsync(
                                "Extracting folder...",
                                () => worker.ExtractFolderAsync(item.Path, targetFolder, destPath, CreateProgressReporter("Extracting folder...")),
                                progressText: item.Name);
                        }
                    }

                    StatusText = itemsToExtract.Count > 1
                        ? $"Extracted {itemsToExtract.Count} folders to '{targetFolder}'"
                        : $"Extracted folder '{itemsToExtract[0].Name}' to '{targetFolder}'";
                }
                catch (Exception ex)
                {
                    ExtractError?.Invoke(this, $"Failed to extract folder(s):\n{ex.Message}");
                }
            }
            else
            {
                // Only files selected
                if (isSingleItem)
                {
                    // Single file: ask the view for an explicit destination path
                    var args = new SaveFileRequestEventArgs("Extract File", "All Files|*.*", itemsToExtract[0].Name);
                    SaveFileRequested?.Invoke(this, args);

                    if (args.Confirmed && !string.IsNullOrEmpty(args.FileName))
                    {
                        try
                        {
                            await RunBusyOperationAsync(
                                "Extracting file...",
                                async () =>
                                {
                                    var item = itemsToExtract[0];
                                    var content = await Task.Run(() => worker.GetFileContent(item.Path));
                                    if (content == null)
                                    {
                                        throw new InvalidOperationException($"Could not extract '{item.Name}'. File not found or read error.");
                                    }

                                    await Task.Run(() => System.IO.File.WriteAllBytes(args.FileName, content));
                                },
                                progressText: itemsToExtract[0].Name);
                            StatusText = $"Extracted '{itemsToExtract[0].Name}' to '{args.FileName}'";
                        }
                        catch (Exception ex)
                        {
                            ExtractError?.Invoke(this, $"Failed to save extracted file:\n{ex.Message}");
                        }
                    }
                }
                else
                {
                    // Multiple files: require folder destination
                    var destPath = PromptForFolder("Select Destination Folder");
                    if (string.IsNullOrEmpty(destPath))
                        return;

                    try
                    {
                        await RunBusyOperationAsync(
                            "Extracting files...",
                            async () =>
                            {
                                foreach (var item in itemsToExtract)
                                {
                                    var content = await Task.Run(() => worker.GetFileContent(item.Path));
                                    if (content != null)
                                    {
                                        await Task.Run(() => DiskImageWorker.TryWriteFileWithinRoot(destPath, item.Name, content));
                                    }
                                }
                            },
                            progressText: $"{itemsToExtract.Count} files");
                        StatusText = $"Extracted {itemsToExtract.Count} files to '{destPath}'";
                    }
                    catch (Exception ex)
                    {
                        ExtractError?.Invoke(this, $"Failed to extract files:\n{ex.Message}");
                    }
                }
            }
        }

        private async void ExecuteFormat(object? parameter) => await ExecuteFormatAsync();

        private async Task ExecuteFormatAsync()
        {
            if (_imageWorker == null || IsBusy)
                return;

            var args = new FormatRequestEventArgs();
            FormatRequested?.Invoke(this, args);

            if (!args.ConfirmFormat)
                return;

            var worker = _imageWorker;

            try
            {
                await RunBusyOperationAsync(
                    "Formatting image...",
                    () => Task.Run(() => worker.FormatImage()),
                    progressText: "Formatting");

                BuildTreeView();
                RefreshDiskSpaceText();
                HasUnsavedChanges = true;
                StatusText = "Disk image formatted successfully.";
            }
            catch (Exception ex)
            {
                StatusText = $"Could not format image: {ex.Message}";
            }
        }

        private async void ExecuteEdit(object? parameter) => await ExecuteEditAsync();

        private async Task ExecuteEditAsync()
        {
            if (_imageWorker == null || _selectedItem == null || IsBusy)
                return;

            var worker = _imageWorker;
            var item = _selectedItem;
            byte[]? content = null;

            try
            {
                await RunBusyOperationAsync(
                    "Loading file...",
                    async () =>
                    {
                        content = await Task.Run(() => worker.GetFileContent(item.Path));
                    },
                    progressText: item.Name);
            }
            catch (Exception ex)
            {
                StatusText = $"Could not read '{item.Name}': {ex.Message}";
                return;
            }

            if (content == null)
            {
                StatusText = $"Could not read '{item.Name}'. File not found or read error.";
                return;
            }

            // Ask the view to show the text editor.
            var request = new FileEditRequestEventArgs(item.Name, content, item.Size, item.Modified);
            FileEditRequested?.Invoke(this, request);

            if (!request.Confirmed || request.EditedContent == null)
                return;

            var editedContent = request.EditedContent;
            try
            {
                await RunBusyOperationAsync(
                    "Saving file changes...",
                    () => Task.Run(() => worker.UpdateFile(item.Path, editedContent)),
                    progressText: item.Name);
                BuildTreeView();
                RefreshDiskSpaceText();
                HasUnsavedChanges = true;
                StatusText = $"Saved changes to '{item.Name}'";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to save file: {ex.Message}";
            }
        }

        private void ExecuteRename(object? parameter)
        {
            if (_imageWorker == null || _selectedItem == null || IsBusy)
                return;

            RenameRequested?.Invoke(this, new RenameRequestEventArgs(_selectedItem));
        }

        public void PerformRename(TreeItem item, string newName)
        {
            if (_imageWorker == null)
                return;

            if (newName == item.Name)
                return;

            try
            {
                // Check if renaming the root node (empty path) - this changes the volume label
                if (string.IsNullOrEmpty(item.Path))
                {
                    _imageWorker.SetVolumeLabel(newName);
                    StatusText = $"Volume label changed to '{newName}'";
                }
                else
                {
                    _imageWorker.RenameEntry(item.Path, newName);
                    StatusText = $"Renamed '{item.Name}' to '{newName}'";
                }
                BuildTreeView();
                RefreshDiskSpaceText();
                HasUnsavedChanges = true;
            }
            catch (Exception ex)
            {
                RenameError?.Invoke(this, $"Failed to rename: {ex.Message}");
            }
        }

        private async void ExecuteBootSector(object? parameter) => await ExecuteBootSectorAsync();

        private async Task ExecuteBootSectorAsync()
        {
            if (_imageWorker == null || IsBusy)
                return;

            var worker = _imageWorker;

            // Read only the 512-byte boot header through the worker; cloning the
            // whole image just to extract 512 bytes is wasteful for large images.
            byte[] bootSector;
            try
            {
                bootSector = await Task.Run(() => worker.GetBootSector());
            }
            catch (Exception ex)
            {
                StatusText = $"Could not read boot sector: {ex.Message}";
                return;
            }

            // Ask the view to show the boot-sector editor.
            var request = new BootSectorEditRequestEventArgs(bootSector);
            BootSectorEditRequested?.Invoke(this, request);

            if (!request.Confirmed || request.EditedBootSector == null)
                return;

            var editedBootSector = request.EditedBootSector;
            // Save the edited boot sector back to the image
            try
            {
                await RunBusyOperationAsync(
                    "Saving boot sector...",
                    () => Task.Run(() =>
                        worker.UpdateBootSector(worker.GetBootSectorOffset(), editedBootSector)),
                    progressText: "Boot Sector");

                // Boot-sector edits can change the volume label and FAT geometry,
                // so rebuild the tree and disk-space information as well.
                BuildTreeView();
                RefreshDiskSpaceText();
                HasUnsavedChanges = true;
                StatusText = "Boot sector saved.";
            }
            catch (Exception ex)
            {
                StatusText = $"Failed to save boot sector: {ex.Message}";
            }
        }

        private void ExecuteImageMap(object? parameter)
        {
            if (_imageWorker == null || IsBusy)
                return;

            ImageMapRequested?.Invoke(this, new ImageMapRequestEventArgs(_imageWorker));
        }

        private void ExecuteSize(object? parameter)
        {
            if (_imageWorker == null || _selectedItem == null || !_selectedItem.IsFolder || IsBusy)
                return;

            var folderPath = _selectedItem.Path;
            var folderName = string.IsNullOrEmpty(folderPath) ? _imageWorker.VolumeLabel : _selectedItem.Name;

            var prefix = string.IsNullOrEmpty(folderPath) ? string.Empty : folderPath + "\\";
            var entries = _imageWorker.FilesAndFolders
                .Where(entry => string.IsNullOrEmpty(prefix) || entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var totalSize = entries.Sum(e => e.Size ?? 0L);
            var fileCount = entries.Count(e => e.Size != null);
            var folderCount = entries.Count(e => e.Size == null);

            FolderSizeRequested?.Invoke(this, new FolderSizeEventArgs(folderName, totalSize, fileCount, folderCount));
        }

        private async void ExecuteSave(object? parameter) => await SaveImageAsync();

        /// <summary>
        /// Saves the current image. Images without a path trigger the same Save As
        /// prompt used before discarding, so "Save" never silently drops a new image.
        /// Returns true when the image was saved and false on cancellation or error.
        /// </summary>
        public Task<bool> SaveImageAsync() => SaveCurrentImageBeforeDiscardingAsync();

        private void ExecutePartitions(object? parameter)
        {
            if (_imageWorker == null || _imageWorker.Partitions.Count == 0 || IsBusy)
                return;

            PartitionsRequested?.Invoke(
                this,
                new PartitionsRequestEventArgs(_imageWorker.Partitions, _imageWorker.BytesPerSector));
        }

        private async void ExecuteSaveAs(object? parameter) => await ExecuteSaveAsAsync();

        private async Task ExecuteSaveAsAsync()
        {
            if (_imageWorker == null || IsBusy || _isSaveInProgress || _isCloseInProgress)
                return;

            _isSaveInProgress = true;
            try
            {
                var worker = _imageWorker;
                var fileName = string.IsNullOrEmpty(worker.FilePath) ? "newdisk.img" : System.IO.Path.GetFileName(worker.FilePath);
                var targetPath = PromptForSaveFile("Save Disk Image As", fileName);
                if (string.IsNullOrEmpty(targetPath))
                    return;

                await RunBusyOperationAsync(
                    "Saving image...",
                    () => Task.Run(() => worker.SaveAsync(targetPath)),
                    progressText: System.IO.Path.GetFileName(targetPath));
                worker.FilePath = targetPath;
                HasUnsavedChanges = false;
                UpdateCommandStates();
                StatusText = $"Saved as: {targetPath}";
            }
            catch (Exception ex)
            {
                SaveError?.Invoke(this, $"Could not save image:\n{ex.Message}");
            }
            finally
            {
                _isSaveInProgress = false;
            }
        }

        /// <summary>
        /// Saves the current image before it is discarded, replaced, or closed.
        /// For images with a known path this saves in place; for a new (path-less) image it runs a
        /// Save As prompt. Returns true only when the save succeeded; false means the caller must
        /// abort so unsaved work is never silently discarded.
        /// </summary>
        private async Task<bool> SaveCurrentImageBeforeDiscardingAsync()
        {
            if (_imageWorker == null || _isSaveInProgress || IsBusy)
                return false;

            _isSaveInProgress = true;
            try
            {
                var worker = _imageWorker;

                if (!string.IsNullOrEmpty(worker.FilePath))
                {
                    await RunBusyOperationAsync(
                        "Saving image...",
                        () => Task.Run(() => worker.SaveAsync(worker.FilePath)),
                        progressText: System.IO.Path.GetFileName(worker.FilePath));
                    HasUnsavedChanges = false;
                    StatusText = $"Saved: {worker.FilePath}";
                    return true;
                }

                var targetPath = _promptForSavePath();
                if (string.IsNullOrEmpty(targetPath))
                    return false;

                await RunBusyOperationAsync(
                    "Saving image...",
                    () => Task.Run(() => worker.SaveAsync(targetPath)),
                    progressText: System.IO.Path.GetFileName(targetPath));

                worker.FilePath = targetPath;
                HasUnsavedChanges = false;
                UpdateCommandStates();
                StatusText = $"Saved as: {targetPath}";
                return true;
            }
            catch (Exception ex)
            {
                SaveError?.Invoke(this, $"Could not save image:\n{ex.Message}");
                return false;
            }
            finally
            {
                _isSaveInProgress = false;
            }
        }

        /// <summary>
        /// Returns the target folder path for a new file based on tree selection.
        /// - Nothing selected  → empty string (root)
        /// - Folder selected   → that folder's path
        /// - File selected     → parent folder's path
        /// </summary>
        private string GetSelectedFolderPath()
        {
            if (_selectedItem == null)
                return string.Empty;

            // A folder has no Size (Size == null)
            if (_selectedItem.IsFolder)
                return _selectedItem.Path;

            return GetParentFolderPath(_selectedItem.Path) ?? string.Empty;
        }

        private static string? GetParentFolderPath(string path)
        {
            var lastSlash = path.LastIndexOf('\\');
            return lastSlash >= 0 ? path[..lastSlash] : string.Empty;
        }

        private async Task RunBusyOperationAsync(string statusText, Func<Task> operation, bool isIndeterminate = true, string? progressText = null)
        {
            BeginBusy(statusText, isIndeterminate, progressText);
            try
            {
                await operation();
            }
            finally
            {
                EndBusy();
            }
        }

        private void BeginBusy(string statusText, bool isIndeterminate, string? progressText)
        {
            IsBusy = true;
            StatusText = statusText;
            IsProgressVisible = true;
            IsProgressIndeterminate = isIndeterminate;
            ProgressValue = 0;
            ProgressText = progressText ?? statusText;
            UpdateCommandStates();
        }

        private void EndBusy()
        {
            IsBusy = false;
            ResetProgress();
            UpdateCommandStates();
        }

        private void ResetProgress()
        {
            IsProgressVisible = false;
            IsProgressIndeterminate = false;
            ProgressValue = 0;
            ProgressText = string.Empty;
        }

        private IProgress<OperationProgress> CreateProgressReporter(string statusText)
        {
            return new Progress<OperationProgress>(progress => ApplyOperationProgress(statusText, progress));
        }

        private void ApplyOperationProgress(string statusText, OperationProgress progress)
        {
            StatusText = statusText;
            IsProgressVisible = true;
            IsProgressIndeterminate = progress.TotalBytes <= 0;
            ProgressValue = progress.TotalBytes <= 0
                ? 0
                : Math.Clamp(progress.ProcessedBytes * 100.0 / progress.TotalBytes, 0, 100);

            var progressSummary = progress.TotalBytes <= 0
                ? "Working..."
                : $"{FormatBytes(progress.ProcessedBytes)} / {FormatBytes(progress.TotalBytes)}";
            ProgressText = string.IsNullOrWhiteSpace(progress.CurrentItem)
                ? progressSummary
                : $"{progressSummary} - {progress.CurrentItem}";
        }

        private void UpdateCommandStates()
        {
            var hasLoadedImage = _imageWorker != null && _imageWorker.IsLoaded;
            var hasWorker = _imageWorker != null;
            var hasSelection = _selectedItems.Count > 0;
            var hasTreeSelection = _selectedItem != null && _selectedItem.IsFolder;
            var canDelete = (hasSelection || hasTreeSelection) && 
                            !(_selectedItem != null && string.IsNullOrEmpty(_selectedItem.Path));

            NewCommand.Enabled = !IsBusy;
            OpenCommand.Enabled = !IsBusy;
            CloseCommand.Enabled = hasWorker && !IsBusy;
            AddCommand.Enabled = hasLoadedImage && !IsBusy;
            AddFolderCommand.Enabled = hasLoadedImage && !IsBusy;
            CreateFolderCommand.Enabled = hasLoadedImage && !IsBusy;
            DeleteCommand.Enabled = hasLoadedImage && canDelete && !IsBusy;
            ExtractCommand.Enabled = hasLoadedImage && (hasSelection || hasTreeSelection) && !IsBusy;
            FormatCommand.Enabled = hasLoadedImage && !IsBusy;
            EditCommand.Enabled = hasLoadedImage &&
                                  _selectedItem != null &&
                                  _selectedItems.Count == 1 &&
                                  !_selectedItem.IsFolder &&
                                  !IsBinaryFile(_selectedItem.Name) &&
                                  !IsBusy;
            RenameCommand.Enabled = hasLoadedImage &&
                                    (_selectedItem != null && (hasSelection || hasTreeSelection)) &&
                                    !IsBusy;
            BootSectorCommand.Enabled = hasLoadedImage && !IsBusy;
            PartitionsCommand.Enabled = hasLoadedImage && _imageWorker!.Partitions.Count > 0 && !IsBusy;
            ImageMapCommand.Enabled = hasLoadedImage && !IsBusy;
            SizeCommand.Enabled = hasLoadedImage && hasTreeSelection && !IsBusy;
            SaveCommand.Enabled = hasLoadedImage && !IsBusy;
            SaveAsCommand.Enabled = hasLoadedImage && !IsBusy;
        }

        private static long CalculateDirectorySize(string hostPath)
        {
            long totalSize = 0;
            foreach (var file in Directory.EnumerateFiles(hostPath, "*", SearchOption.AllDirectories))
            {
                totalSize += new FileInfo(file).Length;
            }

            return totalSize;
        }

        /// <summary>Calculates the total size of a folder inside the disk image.</summary>
        private long CalculateFolderSize(string folderPath)
        {
            if (_imageWorker == null)
                return 0;

            var prefix = string.IsNullOrEmpty(folderPath) ? string.Empty : folderPath + "\\";
            return _imageWorker.FilesAndFolders
                .Where(entry => string.IsNullOrEmpty(prefix) || entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Where(entry => !string.IsNullOrEmpty(folderPath) || entry.Path != folderPath)
                .Sum(entry => entry.Size ?? 0L);
        }

        private static string BuildNotEnoughSpaceMessage(string sizeLabel, long requiredBytes, long freeBytes)
        {
            return $"Not enough space on the disk image.\n\n" +
                   $"{sizeLabel}: {requiredBytes:N0} bytes\n" +
                   $"Free space: {freeBytes:N0} bytes";
        }

        private void RefreshDiskSpaceText()
        {
            if (_imageWorker == null || !_imageWorker.IsLoaded)
            {
                ClearDiskSpaceText();
                return;
            }

            FilesystemTypeText = _imageWorker.FilesystemType?.ToString() ?? string.Empty;
            DiskSpaceText = $"Total: {FormatBytes(_imageWorker.GetTotalBytes())} | Free: {FormatBytes(_imageWorker.GetFreeBytes())}";
        }

        private void ClearDiskSpaceText()
        {
            DiskSpaceText = string.Empty;
            FilesystemTypeText = string.Empty;
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024)
                return $"{bytes} B";

            if (bytes < 1024L * 1024)
                return $"{bytes / 1024.0:F1} KB";

            if (bytes < 1024L * 1024 * 1024)
                return $"{bytes / (1024.0 * 1024):F1} MB";

            return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
        }

        private static string GetApplicationVersion()
        {
            var assembly = typeof(MainViewModel).Assembly;
            var version = assembly.GetName().Version;
            return version == null ? "0.1" : $"{version.Major}.{version.Minor}";
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
