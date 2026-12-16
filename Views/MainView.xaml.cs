using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using NetImage.Models;
using NetImage.ViewModels;
using RenameRequestEventArgs = NetImage.ViewModels.RenameRequestEventArgs;

namespace NetImage.Views
{
    /// <summary>
    /// Interaction logic for MainView.xaml
    /// </summary>
    public partial class MainView : Window
    {
        private string? _currentSortProp;
        private ListSortDirection _currentSortDirection = ListSortDirection.Ascending;
        private string _searchBuffer = string.Empty;
        private System.Windows.Threading.DispatcherTimer? _searchTimer;
        private bool _closeWorkflowStarted;

        public MainView()
        {
            InitializeComponent();
            InitSearchTimer();
            MainTreeView.SelectedItemChanged += OnTreeViewSelectedItemChanged;
            EventManager.RegisterClassHandler(typeof(TreeViewItem), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnTreeViewItemLoaded));
            EventManager.RegisterClassHandler(typeof(GridViewColumnHeader), MouseLeftButtonUpEvent, new MouseButtonEventHandler(GridViewHeader_MouseLeftButtonUp));

            // Set default sort: folders first, then by name
            ApplyDefaultSort();
        }

        private void ApplyDefaultSort()
        {
            var items = MainListView.Items;
            if (items != null)
            {
                items.SortDescriptions.Add(new SortDescription("IsFolder", ListSortDirection.Descending));
            }
        }

        private void InitSearchTimer()
        {
            _searchTimer = new System.Windows.Threading.DispatcherTimer();
            _searchTimer.Interval = TimeSpan.FromMilliseconds(1000);
            _searchTimer.Tick += (_, _) => _searchBuffer = string.Empty;
        }

        private void OnTreeViewPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var treeViewItem = FindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource);
            if (treeViewItem?.DataContext is TreeItem item)
            {
                item.IsSelected = true;
                if (DataContext is MainViewModel vm)
                {
                    vm.SelectedItem = item;
                }
            }
        }

        private void OnListViewPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            var listViewItem = FindAncestor<ListViewItem>((DependencyObject)e.OriginalSource);
            if (listViewItem?.DataContext is TreeItem item)
            {
                if (!MainListView.SelectedItems.Contains(item))
                {
                    MainListView.SelectedItem = item;
                }
                if (DataContext is MainViewModel vm)
                {
                    vm.SelectedItem = item;
                    vm.SelectedItems.Clear();
                    vm.SelectedItems.Add(item);
                }
            }
        }

        #region Drag and Drop

        private const double DragPopupCursorOffsetX = 16;
        private const double DragPopupCursorOffsetY = 20;

        private Point _dragStartPoint;
        private bool _isDragging;
        private List<TreeItem>? _currentDragItems;
        private TreeItem? _currentDropTarget;
        private bool _restoreSelection;
        private List<TreeItem>? _previousSelection;

        private void OnListViewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _isDragging)
                return;

            var diff = e.GetPosition(this) - _dragStartPoint;
            if (System.Math.Abs(diff.X) > SystemParameters.MinimumHorizontalDragDistance ||
                System.Math.Abs(diff.Y) > SystemParameters.MinimumVerticalDragDistance)
            {
                // Restore selection if clicking on an already-selected item
                if (_restoreSelection && _previousSelection != null)
                {
                    MainListView.SelectedItems.Clear();
                    foreach (var selectedItem in _previousSelection)
                    {
                        if (selectedItem != null)
                            MainListView.SelectedItems.Add(selectedItem);
                    }
                }

                _isDragging = true;

                if (DataContext is MainViewModel vm && MainListView.SelectedItems.Count > 0)
                {
                    var itemsToMove = MainListView.SelectedItems.Cast<TreeItem>().Where(i => !i.IsFolder).ToList();
                    if (itemsToMove.Count > 0)
                    {
                        try
                        {
                            _currentDragItems = itemsToMove;
                            DragPopupText.Text = itemsToMove.Count == 1
                                ? itemsToMove[0].Name
                                : $"{itemsToMove.Count} files";
                            UpdateDragPopupPosition();
                            DragPopup.IsOpen = true;
                            DragDrop.DoDragDrop(MainListView, itemsToMove, DragDropEffects.Move);
                        }
                        finally
                        {
                            DragPopup.IsOpen = false;
                            SetDropTarget(null);
                            _currentDragItems = null;
                            _restoreSelection = false;
                            _previousSelection = null;
                        }
                    }
                }

                _isDragging = false;
            }
        }

        private void OnListViewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            _dragStartPoint = e.GetPosition(this);

            // If the click was on an already-selected item, preserve the selection
            // WPF's default behavior clears multi-selection when clicking on a selected item
            var clickedItem = MainListView.ContainerFromElement(e.OriginalSource as DependencyObject) as ListViewItem;
            if (clickedItem?.DataContext is TreeItem item && MainListView.SelectedItems.Contains(item))
            {
                _restoreSelection = true;
                _previousSelection = MainListView.SelectedItems.Cast<TreeItem>().ToList();
            }
        }

        private void OnListViewGiveFeedback(object sender, GiveFeedbackEventArgs e)
        {
            if (_currentDragItems == null)
            {
                e.UseDefaultCursors = true;
                e.Handled = true;
                return;
            }

            UpdateDragPopupPosition();

            if (e.Effects == DragDropEffects.Move)
            {
                e.UseDefaultCursors = false;
                Mouse.SetCursor(Cursors.Arrow);
            }
            else
            {
                e.UseDefaultCursors = true;
            }
            e.Handled = true;
        }

        private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
        {
            if (_currentDragItems == null)
            {
                SetDropTarget(null);
                return;
            }

            UpdateDragPopupPosition();
            SetDropTarget(GetHoveredFolder(e.OriginalSource as DependencyObject));
        }

        private void OnListViewDragOver(object sender, DragEventArgs e)
        {
            if (DataContext is not MainViewModel vm)
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            // Determine target folder
            var targetFolder = GetDropTargetFolder(e, vm);
            if (targetFolder == null)
            {
                e.Effects = DragDropEffects.None;
            }
            else
            {
                e.Effects = DragDropEffects.Move;
            }
            e.Handled = true;
        }

        private void OnListViewDrop(object sender, DragEventArgs e)
        {
            DragPopup.IsOpen = false;
            if (DataContext is not MainViewModel vm)
                return;

            var targetFolder = GetDropTargetFolder(e, vm);
            if (targetFolder == null)
                return;

            var itemsToMove = e.Data.GetData(typeof(List<TreeItem>)) as List<TreeItem>;
            if (itemsToMove == null || itemsToMove.Count == 0)
                return;

            _ = vm.MoveItemsAsync(itemsToMove, targetFolder.Path);
            e.Handled = true;
        }

        private void OnTreeViewDragOver(object sender, DragEventArgs e)
        {
            if (DataContext is not MainViewModel vm)
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            // Get the TreeViewItem under the mouse
            var treeViewItem = FindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource);
            if (treeViewItem?.DataContext is not TreeItem targetFolder || !targetFolder.IsFolder)
            {
                e.Effects = DragDropEffects.None;
            }
            else
            {
                e.Effects = DragDropEffects.Move;
            }
            e.Handled = true;
        }

        private void OnTreeViewDrop(object sender, DragEventArgs e)
        {
            DragPopup.IsOpen = false;
            if (DataContext is not MainViewModel vm)
                return;

            // Get the TreeViewItem under the mouse
            var treeViewItem = FindAncestor<TreeViewItem>((DependencyObject)e.OriginalSource);
            if (treeViewItem?.DataContext is not TreeItem targetFolder || !targetFolder.IsFolder)
                return;

            var itemsToMove = e.Data.GetData(typeof(List<TreeItem>)) as List<TreeItem>;
            if (itemsToMove == null || itemsToMove.Count == 0)
                return;

            _ = vm.MoveItemsAsync(itemsToMove, targetFolder.Path);
            e.Handled = true;
        }

        private TreeItem? GetDropTargetFolder(DragEventArgs e, MainViewModel vm)
        {
            // Check if dropped on a ListViewItem that is a folder
            var listViewItem = FindAncestor<ListViewItem>((DependencyObject)e.OriginalSource);
            if (listViewItem?.DataContext is TreeItem item && item.IsFolder)
            {
                return item;
            }

            // Otherwise, use the current folder
            return vm.CurrentFolder;
        }

        private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
        {
            while (current != null)
            {
                if (current is T ancestor)
                    return ancestor;
                current = System.Windows.Media.VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        private TreeItem? GetHoveredFolder(DependencyObject? originalSource)
        {
            if (FindAncestor<ListViewItem>(originalSource) is { DataContext: TreeItem { IsFolder: true } listItem })
            {
                return listItem;
            }

            if (FindAncestor<TreeViewItem>(originalSource) is { DataContext: TreeItem { IsFolder: true } treeItem })
            {
                return treeItem;
            }

            return null;
        }

        private void SetDropTarget(TreeItem? target)
        {
            if (ReferenceEquals(_currentDropTarget, target))
            {
                return;
            }

            if (_currentDropTarget != null)
            {
                _currentDropTarget.IsDropTarget = false;
            }

            _currentDropTarget = target;

            if (_currentDropTarget != null)
            {
                _currentDropTarget.IsDropTarget = true;
            }
        }

        private void UpdateDragPopupPosition()
        {
            if (!TryGetCursorPosition(out var cursorPosition))
            {
                return;
            }

            var relativePosition = MainListView.PointFromScreen(cursorPosition);
            DragPopup.HorizontalOffset = relativePosition.X + DragPopupCursorOffsetX;
            DragPopup.VerticalOffset = relativePosition.Y + DragPopupCursorOffsetY;
        }

        private static bool TryGetCursorPosition(out Point position)
        {
            if (!GetCursorPos(out var nativePoint))
            {
                position = default;
                return false;
            }

            position = new Point(nativePoint.X, nativePoint.Y);
            return true;
        }

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetCursorPos(out NativePoint lpPoint);

        private struct NativePoint
        {
            public int X;
            public int Y;
        }

        #endregion

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            // Ignore if focus is in an editable text box
            if (e.OriginalSource is TextBox)
                return;

            // Handle F2 for rename and Delete for delete
            if (e.Key == Key.F2)
            {
                if (DataContext is MainViewModel vm && vm.RenameCommand.CanExecute(null))
                {
                    vm.RenameCommand.Execute(null);
                }
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Delete)
            {
                if (DataContext is MainViewModel vm && vm.DeleteCommand.CanExecute(null))
                {
                    vm.DeleteCommand.Execute(null);
                }
                e.Handled = true;
                return;
            }

            var key = e.Key;
            char? ch = null;

            // Handle letter keys directly (A-Z, a-z)
            if (key >= Key.A && key <= Key.Z)
            {
                ch = (char)('a' + (key - Key.A));
            }
            // Handle digit keys
            else if (key >= Key.D0 && key <= Key.D9)
            {
                ch = (char)('0' + (key - Key.D0));
            }
            else if (key >= Key.NumPad0 && key <= Key.NumPad9)
            {
                ch = (char)('0' + (key - Key.NumPad0));
            }
            // Handle space, period, dash in filenames
            else if (key == Key.Space)
            {
                ch = ' ';
            }
            else if (key == Key.OemPeriod)
            {
                ch = '.';
            }
            else if (key == Key.OemMinus)
            {
                ch = '-';
            }
            else if (key == Key.OemQuotes)
            {
                ch = '\'';
            }

            if (ch.HasValue)
            {
                _searchBuffer += ch.Value;
                _searchTimer?.Stop();
                _searchTimer?.Start();
                SearchToItem(_searchBuffer);
                e.Handled = true;
            }
        }

        private void SearchToItem(string search)
        {
            if (MainListView.Items.Count == 0)
                return;

            var items = MainListView.Items;
            var lowerSearch = search.ToLower();

            // Check if current selection already matches
            if (MainListView.SelectedItem is TreeItem selected && selected.Name.ToLower().StartsWith(lowerSearch))
            {
                return;
            }

            // Start search from top
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i] is TreeItem item && item.Name.ToLower().StartsWith(lowerSearch))
                {
                    MainListView.SelectedIndex = i;
                    MainListView.ScrollIntoView(item);
                    return;
                }
            }
        }

        protected override void OnInitialized(EventArgs e)
        {
            base.OnInitialized(e);
            if (DataContext is MainViewModel vm)
            {
                SubscribeToViewModel(vm);

                // Handle command-line file path (for file associations)
                var filePath = App.CommandLineFilePath;
                if (!string.IsNullOrEmpty(filePath) && System.IO.File.Exists(filePath))
                {
                    _ = vm.OpenImageFileAsync(filePath);
                }
            }

            DataContextChanged += (_, e) =>
            {
                if (e.OldValue is MainViewModel oldVm)
                    UnsubscribeFromViewModel(oldVm);

                if (e.NewValue is MainViewModel newVm)
                    SubscribeToViewModel(newVm);
            };
        }

        private void SubscribeToViewModel(MainViewModel vm)
        {
            vm.CreateFolderRequested += OnCreateFolderRequested;
            vm.AboutRequested += OnAboutRequested;
            vm.CreateFolderError += OnCreateFolderError;
            vm.AddError += OnAddError;
            vm.NewImageError += OnNewImageError;
            vm.DeleteError += OnDeleteError;
            vm.ExtractError += OnExtractError;
            vm.SaveError += OnSaveError;
            vm.CloseImageRequested += OnCloseImageRequested;
            vm.RenameRequested += OnRenameRequested;
            vm.RenameError += OnRenameError;
            vm.MoveError += OnMoveError;
            vm.FormatRequested += OnFormatRequested;
            vm.TreeViewBuilt += OnTreeViewBuilt;
            vm.FolderSizeRequested += OnFolderSizeRequested;
            vm.NewImageRequested += OnNewImageRequested;
            vm.OpenFileRequested += OnOpenFileRequested;
            vm.SaveFileRequested += OnSaveFileRequested;
            vm.FolderBrowseRequested += OnFolderBrowseRequested;
            vm.FileEditRequested += OnFileEditRequested;
            vm.BootSectorEditRequested += OnBootSectorEditRequested;
            vm.ImageMapRequested += OnImageMapRequested;
            vm.PartitionsRequested += OnPartitionsRequested;
        }

        private void UnsubscribeFromViewModel(MainViewModel vm)
        {
            vm.CreateFolderRequested -= OnCreateFolderRequested;
            vm.AboutRequested -= OnAboutRequested;
            vm.CreateFolderError -= OnCreateFolderError;
            vm.AddError -= OnAddError;
            vm.NewImageError -= OnNewImageError;
            vm.DeleteError -= OnDeleteError;
            vm.ExtractError -= OnExtractError;
            vm.SaveError -= OnSaveError;
            vm.CloseImageRequested -= OnCloseImageRequested;
            vm.RenameRequested -= OnRenameRequested;
            vm.RenameError -= OnRenameError;
            vm.MoveError -= OnMoveError;
            vm.FormatRequested -= OnFormatRequested;
            vm.TreeViewBuilt -= OnTreeViewBuilt;
            vm.FolderSizeRequested -= OnFolderSizeRequested;
            vm.NewImageRequested -= OnNewImageRequested;
            vm.OpenFileRequested -= OnOpenFileRequested;
            vm.SaveFileRequested -= OnSaveFileRequested;
            vm.FolderBrowseRequested -= OnFolderBrowseRequested;
            vm.FileEditRequested -= OnFileEditRequested;
            vm.BootSectorEditRequested -= OnBootSectorEditRequested;
            vm.ImageMapRequested -= OnImageMapRequested;
            vm.PartitionsRequested -= OnPartitionsRequested;
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);

            // While the prompt/save workflow is running, every further Closing
            // must stay cancelled so the window cannot be torn down underneath it.
            if (_closeWorkflowStarted)
            {
                e.Cancel = true;
                return;
            }

            if (e.Cancel || DataContext is not MainViewModel vm)
                return;

            if (vm.HasUnsavedChanges)
            {
                _closeWorkflowStarted = true;
                e.Cancel = true;

                // Defer until this Closing event has returned. Calling Close()
                // from inside the synchronous handler re-enters Closing and throws.
                Dispatcher.BeginInvoke(new Action(() => _ = CloseWindowAsync(vm)));
                return;
            }

            // Save As or the first mutation can still be in progress before the
            // dirty flag is set; never close underneath an active operation.
            if (vm.IsBusy)
                e.Cancel = true;
        }

        private async Task CloseWindowAsync(MainViewModel vm)
        {
            try
            {
                if (await vm.CloseImageAsync())
                {
                    // Clear the guard before Close() so the resulting Closing
                    // event (now with a clean view model) can proceed.
                    _closeWorkflowStarted = false;
                    Close();
                }
            }
            finally
            {
                _closeWorkflowStarted = false;
            }
        }

        private void OnTreeViewSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (DataContext is MainViewModel vm)
            {
                var folder = e.NewValue as TreeItem;
                vm.CurrentFolder = folder;
                vm.SelectedItem = folder;
                MainListView.SelectedItem = null;
            }
        }

        private void MainListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DataContext is MainViewModel vm)
            {
                // Update SelectedItems collection for multiselect support
                var selectedItemsList = MainListView.SelectedItems.OfType<TreeItem>().ToList();

                // Clear and repopulate the collection
                while (vm.SelectedItems.Count > 0)
                {
                    vm.SelectedItems.RemoveAt(0);
                }

                foreach (var item in selectedItemsList)
                {
                    vm.SelectedItems.Add(item);
                }

                // Also update SelectedItem for backwards compatibility (first selected item)
                if (selectedItemsList.Count > 0)
                {
                    vm.SelectedItem = selectedItemsList[0];
                }
                else
                {
                    vm.SelectedItem = MainTreeView.SelectedItem as TreeItem;
                }
            }
        }

        private void MainListViewItem_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            if (sender is not ListViewItem { Content: TreeItem item } || DataContext is not MainViewModel vm)
            {
                return;
            }

            vm.SelectedItem = item;

            if (!item.IsFolder)
            {
                if (vm.ExtractCommand.CanExecute(null))
                {
                    vm.ExtractCommand.Execute(null);
                }

                e.Handled = true;
                return;
            }

            if (vm.CurrentFolder != null)
            {
                vm.CurrentFolder.IsExpanded = true;
                MainTreeView.UpdateLayout();
            }

            item.IsSelected = true;
            item.IsExpanded = true;
        }

        private void OnCreateFolderRequested(object? sender, CreateFolderRequestEventArgs e)
        {
            var dialog = new FolderNameDialog { Owner = this };
            if (dialog.ShowDialog() == true)
            {
                e.FolderName = dialog.FolderName;
            }
        }

        private void OnAboutRequested(object? sender, AboutRequestEventArgs e)
        {
            var dialog = new AboutDialog(e.ApplicationName, e.Version, e.RepositoryUrl)
            {
                Owner = this
            };

            dialog.ShowDialog();
        }

        private void OnFolderSizeRequested(object? sender, FolderSizeEventArgs e)
        {
            var sizeText = e.TotalSize < 1024
                ? $"{e.TotalSize} bytes"
                : $"{e.TotalSize:N0} bytes ({FormatSizeDisplay(e.TotalSize)})";

            var message = $"Folder: {e.FolderName}\n\n" +
                          $"Size: {sizeText}\n" +
                          $"Files: {e.FileCount}\n" +
                          $"Folders: {e.FolderCount}";

            var dialog = new InfoDialog(message, "Folder Size") { Owner = this };
            dialog.ShowDialog();
        }

        private static string FormatSizeDisplay(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024L * 1024) return $"{bytes / 1024.0:F1} KB";
            if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
            return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
        }

        private void OnCreateFolderError(object? sender, string message)
        {
            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnAddError(object? sender, string message)
        {
            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnNewImageError(object? sender, string message)
        {
            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnDeleteError(object? sender, string message)
        {
            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnExtractError(object? sender, string message)
        {
            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnSaveError(object? sender, string message)
        {
            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnRenameRequested(object? sender, RenameRequestEventArgs e)
        {
            var dialog = new RenameDialog { Owner = this };
            dialog.SetItemInfo(e.Item.Name, e.Item.IsFolder, e.Item.Path == "");
            if (dialog.ShowDialog() == true && !string.IsNullOrEmpty(dialog.NewName))
            {
                if (DataContext is MainViewModel vm)
                {
                    vm.PerformRename(e.Item, dialog.NewName);
                }
            }
        }

        private void OnRenameError(object? sender, string message)
        {
            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnMoveError(object? sender, string message)
        {
            MessageBox.Show(message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnFormatRequested(object? sender, FormatRequestEventArgs e)
        {
            var result = MessageBox.Show(
                "Formatting will erase all data on the disk image. Are you sure you want to continue?",
                "Format Disk Image",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            e.ConfirmFormat = result == MessageBoxResult.Yes;
        }

        private void OnTreeViewBuilt(object? sender, EventArgs e)
        {
            // Force expand the current folder in the tree view after it's been rebuilt
            // Use multiple Dispatcher invokes to allow visual tree to materialize between expansions
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (DataContext is MainViewModel vm && vm.CurrentFolder != null)
                {
                    ExpandFolderPathInTreeView(MainTreeView, vm.CurrentFolder);
                }
            }));
        }

        /// <summary>
        /// Expands all parent folders of the target folder by traversing the data model.
        /// Uses sequential Dispatcher invokes to allow visual tree items to materialize.
        /// </summary>
        private void ExpandFolderPathInTreeView(TreeView treeView, TreeItem targetFolder)
        {
            // Build the path from root to target by walking parent references
            var path = new List<TreeItem>();
            var current = targetFolder;
            while (current != null)
            {
                path.Add(current);
                // Find parent by searching TreeItems collection
                current = FindParent(treeView.Items, current);
            }
            path.Reverse();

            // Expand each folder in the path sequentially
            ExpandPathSequentially(treeView, path, 0);
        }

        private TreeItem? FindParent(IEnumerable items, TreeItem child)
        {
            foreach (var item in items)
            {
                if (item is TreeItem parent)
                {
                    if (parent.Children.Contains(child))
                        return parent;
                    // Recursively search children
                    var found = FindParent(parent.Children, child);
                    if (found != null)
                        return found;
                }
            }
            return null;
        }

        private void ExpandPathSequentially(TreeView treeView, List<TreeItem> path, int index)
        {
            if (index >= path.Count)
                return;

            var targetItem = path[index];

            Dispatcher.BeginInvoke(new Action(() =>
            {
                // Find the TreeViewItem for this data item
                var treeViewItem = FindTreeViewItemForItem(treeView, targetItem);
                if (treeViewItem != null)
                {
                    treeViewItem.IsExpanded = true;
                }

                // Schedule the next expansion after this one completes
                if (index < path.Count - 1)
                {
                    Dispatcher.BeginInvoke(new Action(() =>
                        ExpandPathSequentially(treeView, path, index + 1)));
                }
            }));
        }

        private TreeViewItem? FindTreeViewItemForItem(DependencyObject parent, TreeItem targetDataItem)
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);

                if (child is TreeViewItem treeViewItem)
                {
                    if (treeViewItem.DataContext == targetDataItem)
                        return treeViewItem;

                    // Search in children
                    var found = FindTreeViewItemForItem(treeViewItem, targetDataItem);
                    if (found != null)
                        return found;
                }
                else if (child is Panel panel)
                {
                    for (int j = 0; j < System.Windows.Media.VisualTreeHelper.GetChildrenCount(panel); j++)
                    {
                        var grandChild = System.Windows.Media.VisualTreeHelper.GetChild(panel, j);
                        if (grandChild is TreeViewItem gv)
                        {
                            if (gv.DataContext == targetDataItem)
                                return gv;
                            var found = FindTreeViewItemForItem(gv, targetDataItem);
                            if (found != null)
                                return found;
                        }
                    }
                }
            }
            return null;
        }

        private void OnCloseImageRequested(object? sender, CloseImageRequestEventArgs e)
        {
            var result = MessageBox.Show(
                "You have unsaved changes. Do you want to save them before closing?",
                "Unsaved Changes",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Question);

            switch (result)
            {
                case MessageBoxResult.Yes:
                    e.AllowClose = true;
                    e.SaveChanges = true;
                    break;
                case MessageBoxResult.No:
                    e.AllowClose = true;
                    e.SaveChanges = false;
                    break;
                case MessageBoxResult.Cancel:
                    e.AllowClose = false;
                    e.SaveChanges = false;
                    break;
            }
        }

        #region Dialog requests from the view model

        private void OnNewImageRequested(object? sender, NewImageRequestEventArgs e)
        {
            var dialog = new NewDiskImageDialog { Owner = this };
            if (dialog.ShowDialog() == true && dialog.SelectedSize > 0)
            {
                e.Confirmed = true;
                e.SelectedSize = dialog.SelectedSize;
                e.IsHardDisk = dialog.IsHardDisk;
                e.Cylinders = dialog.Cylinders;
                e.Heads = dialog.Heads;
                e.SectorsPerTrack = dialog.SectorsPerTrack;
            }
        }

        private void OnOpenFileRequested(object? sender, OpenFileRequestEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = e.Title,
                Filter = e.Filter
            };

            if (dialog.ShowDialog() == true)
                e.FileName = dialog.FileName;
        }

        private void OnSaveFileRequested(object? sender, SaveFileRequestEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = e.Title,
                Filter = e.Filter,
                FileName = e.FileName
            };

            if (dialog.ShowDialog() == true)
            {
                e.FileName = dialog.FileName;
                e.Confirmed = true;
            }
        }

        private void OnFolderBrowseRequested(object? sender, FolderBrowseRequestEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = e.Title };
            if (dialog.ShowDialog() == true)
                e.FolderName = dialog.FolderName;
        }

        private void OnFileEditRequested(object? sender, FileEditRequestEventArgs e)
        {
            var dialog = new FileEditDialog { Owner = this };
            dialog.SetFileContent(e.FileName, e.Content, e.FileSize, e.Modified);

            if (dialog.ShowDialog() == true && dialog.EditedContent != null)
            {
                e.Confirmed = true;
                e.EditedContent = dialog.EditedContent;
            }
        }

        private void OnBootSectorEditRequested(object? sender, BootSectorEditRequestEventArgs e)
        {
            var dialog = new BootSectorDialog { Owner = this };
            dialog.SetBootSector(e.BootSector);

            if (dialog.ShowDialog() == true && dialog.EditedBootSector != null)
            {
                e.Confirmed = true;
                e.EditedBootSector = dialog.EditedBootSector;
            }
        }

        private void OnImageMapRequested(object? sender, ImageMapRequestEventArgs e)
        {
            var dialog = new ImageMapDialog { Owner = this };
            dialog.LoadImage(e.Worker);
            dialog.ShowDialog();
        }

        private void OnPartitionsRequested(object? sender, PartitionsRequestEventArgs e)
        {
            var dialog = new PartitionsDialog(e.Partitions, e.BytesPerSector) { Owner = this };
            dialog.ShowDialog();
        }

        #endregion

        private void GridViewHeader_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (sender is not GridViewColumnHeader header ||
                header.Column?.Header is not FrameworkElement { Tag: string sortProp })
            {
                return;
            }

            // Toggle direction if same column, otherwise default to ascending
            if (_currentSortProp == sortProp)
            {
                _currentSortDirection = _currentSortDirection == ListSortDirection.Ascending
                    ? ListSortDirection.Descending
                    : ListSortDirection.Ascending;
            }
            else
            {
                _currentSortDirection = ListSortDirection.Ascending;
                _currentSortProp = sortProp;
            }

            // Apply sort using the ListView's Items collection view
            var items = MainListView.Items;
            if (items != null)
            {
                items.SortDescriptions.Clear();
                // Always sort folders to the top first (IsFolder descending: true > false)
                items.SortDescriptions.Add(new SortDescription("IsFolder", ListSortDirection.Descending));
                // Then apply the user's chosen sort criteria
                items.SortDescriptions.Add(new SortDescription(sortProp, _currentSortDirection));
            }
        }

        private static void OnTreeViewItemLoaded(object sender, RoutedEventArgs e)
        {
            if (sender is TreeViewItem item)
            {
                var cp = FindVisualChild<ContentPresenter>(item);
                if (cp != null)
                {
                    cp.HorizontalAlignment = HorizontalAlignment.Stretch;
                    var parent = System.Windows.Media.VisualTreeHelper.GetParent(cp);
                    if (parent is Grid grid)
                    {
                        var col = Grid.GetColumn(cp);
                        if (grid.ColumnDefinitions.Count > col)
                        {
                            grid.ColumnDefinitions[col].Width = new GridLength(1, GridUnitType.Star);
                        }
                    }
                }
            }
        }

        private static T? FindVisualChild<T>(DependencyObject obj) where T : FrameworkElement
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(obj); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(obj, i);
                if (child is T t)
                    return t;
                var result = FindVisualChild<T>(child);
                if (result != null)
                    return result;
            }
            return null;
        }
    }
}
