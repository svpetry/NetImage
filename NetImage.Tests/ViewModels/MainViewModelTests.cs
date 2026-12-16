using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NetImage.Models;
using NetImage.ViewModels;
using NetImage.Views;
using NetImage.Workers;
using NUnit.Framework;

namespace NetImage.Tests.ViewModels
{
    [TestFixture]
    public class MainViewModelTests
    {
        [Test]
        public void ApplicationVersion_UsesConfiguredAssemblyVersion()
        {
            var version = typeof(MainViewModel).Assembly.GetName().Version;
            Assert.That(version, Is.Not.Null);
            Assert.That(version, Is.Not.EqualTo(new Version(0, 0, 0, 0)));

            var viewModel = new MainViewModel();

            Assert.That(viewModel.ApplicationVersion, Is.EqualTo($"{version!.Major}.{version.Minor}"));
        }

        [Test]
        [Apartment(System.Threading.ApartmentState.STA)]
        public void NewDiskImageDialog_CanBeCreated()
        {
            Assert.That(() => new NewDiskImageDialog(), Throws.Nothing);
        }

        [Test]
        public void BuildTreeView_WhenCurrentFolderExists_RestoresThatFolder()
        {
            var worker = CreateWorkerWithNestedFolder();
            var viewModel = CreateViewModel(worker);

            InvokeBuildTreeView(viewModel);

            var currentFolder = FindTreeItem(viewModel.TreeItems, "DOCS\\TEXT");
            Assert.That(currentFolder, Is.Not.Null);

            viewModel.CurrentFolder = currentFolder;
            viewModel.SelectedItem = currentFolder;

            InvokeBuildTreeView(viewModel);

            var restoredFolder = FindTreeItem(viewModel.TreeItems, "DOCS\\TEXT");
            var rootNode = viewModel.TreeItems.Single();

            Assert.Multiple(() =>
            {
                Assert.That(restoredFolder, Is.Not.Null);
                Assert.That(viewModel.CurrentFolder, Is.SameAs(restoredFolder));
                Assert.That(viewModel.SelectedItem, Is.SameAs(restoredFolder));
                Assert.That(restoredFolder!.IsSelected, Is.True);
                Assert.That(rootNode.IsSelected, Is.False);
            });
        }

        [Test]
        public void BuildTreeView_WhenCurrentFolderWasRemoved_RestoresNearestExistingParent()
        {
            var worker = CreateWorkerWithNestedFolder();
            var viewModel = CreateViewModel(worker);

            InvokeBuildTreeView(viewModel);

            var currentFolder = FindTreeItem(viewModel.TreeItems, "DOCS\\TEXT");
            Assert.That(currentFolder, Is.Not.Null);

            viewModel.CurrentFolder = currentFolder;
            viewModel.SelectedItem = currentFolder;

            worker.DeleteEntry("DOCS\\TEXT");

            InvokeBuildTreeView(viewModel);

            var restoredFolder = FindTreeItem(viewModel.TreeItems, "DOCS");

            Assert.Multiple(() =>
            {
                Assert.That(restoredFolder, Is.Not.Null);
                Assert.That(viewModel.CurrentFolder, Is.SameAs(restoredFolder));
                Assert.That(viewModel.SelectedItem, Is.SameAs(restoredFolder));
                Assert.That(restoredFolder!.IsSelected, Is.True);
            });
        }

        [Test]
        public void PerformRename_WithUnchangedName_DoesNothing()
        {
            var worker = CreateWorkerWithNestedFolder();
            var viewModel = CreateViewModel(worker);
            var item = new TreeItem("DOCS", "DOCS");
            string? error = null;
            viewModel.RenameError += (_, message) => error = message;

            viewModel.PerformRename(item, item.Name);

            Assert.Multiple(() =>
            {
                Assert.That(error, Is.Null);
                Assert.That(viewModel.HasUnsavedChanges, Is.False);
                Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Does.Contain("DOCS"));
            });
        }

        [Test]
        public async Task SaveCurrentImageBeforeDiscarding_WithNewImageAndChosenPath_SavesToDiskInsteadOfDiscarding()
        {
            var tempDir = CreateTempDir();
            try
            {
                var targetPath = Path.Combine(tempDir, "newdisk.img");
                var worker = CreateWorkerWithNestedFolder();
                var viewModel = CreateViewModel(worker);
                SetHasUnsavedChanges(viewModel, true);
                SetPromptForSavePath(viewModel, () => targetPath);

                var saved = await InvokeSaveCurrentImageBeforeDiscardingAsync(viewModel);

                Assert.Multiple(() =>
                {
                    Assert.That(saved, Is.True);
                    Assert.That(File.Exists(targetPath), Is.True);
                    Assert.That(worker.FilePath, Is.EqualTo(targetPath));
                    Assert.That(viewModel.HasUnsavedChanges, Is.False);
                });

                var reopened = new DiskImageWorker(targetPath);
                await reopened.OpenAsync();
                Assert.That(reopened.IsLoaded, Is.True);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Test]
        public async Task SaveCurrentImageBeforeDiscarding_WithNewImageAndCancel_ReturnsFalseAndKeepsDirtyFlag()
        {
            var tempDir = CreateTempDir();
            try
            {
                var worker = CreateWorkerWithNestedFolder();
                var viewModel = CreateViewModel(worker);
                SetHasUnsavedChanges(viewModel, true);
                var prompted = false;
                SetPromptForSavePath(viewModel, () =>
                {
                    prompted = true;
                    return null;
                });

                var saved = await InvokeSaveCurrentImageBeforeDiscardingAsync(viewModel);

                Assert.Multiple(() =>
                {
                    Assert.That(prompted, Is.True);
                    Assert.That(saved, Is.False);
                    Assert.That(viewModel.HasUnsavedChanges, Is.True);
                    Assert.That(Directory.GetFiles(tempDir), Is.Empty);
                });
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Test]
        public async Task ExecuteClose_WhenSavePromptCancelled_AbortsWithoutDiscardingImage()
        {
            var tempDir = CreateTempDir();
            try
            {
                var worker = CreateWorkerWithNestedFolder();
                var viewModel = CreateViewModel(worker);
                SetHasUnsavedChanges(viewModel, true);
                SetPromptForSavePath(viewModel, () => null);
                viewModel.CloseImageRequested += (_, e) =>
                {
                    e.AllowClose = true;
                    e.SaveChanges = true;
                };

                InvokeExecuteClose(viewModel);
                await WaitUntilAsync(() => Directory.GetFiles(tempDir).Length == 0, TimeSpan.FromMilliseconds(250));

                var imageWorker = GetImageWorker(viewModel);
                Assert.Multiple(() =>
                {
                    Assert.That(imageWorker, Is.Not.Null);
                    Assert.That(viewModel.HasUnsavedChanges, Is.True);
                });
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Test]
        public async Task ExecuteClose_WhenSavePromptAccepted_SavesNewImageBeforeClosing()
        {
            var tempDir = CreateTempDir();
            try
            {
                var targetPath = Path.Combine(tempDir, "saved.img");
                var worker = CreateWorkerWithNestedFolder();
                var viewModel = CreateViewModel(worker);
                SetHasUnsavedChanges(viewModel, true);
                var prompted = false;
                SetPromptForSavePath(viewModel, () =>
                {
                    prompted = true;
                    return targetPath;
                });
                viewModel.CloseImageRequested += (_, e) =>
                {
                    e.AllowClose = true;
                    e.SaveChanges = true;
                };

                InvokeExecuteClose(viewModel);
                await WaitUntilAsync(() => File.Exists(targetPath), TimeSpan.FromSeconds(2));

                Assert.Multiple(() =>
                {
                    Assert.That(prompted, Is.True);
                    Assert.That(File.Exists(targetPath), Is.True);
                });
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Test]
        public async Task SaveImageAsync_WithNewImage_UsesSaveAsDialog()
        {
            var tempDir = CreateTempDir();
            try
            {
                var targetPath = Path.Combine(tempDir, "saved.img");
                var worker = CreateWorkerWithNestedFolder();
                var viewModel = CreateViewModel(worker);
                SetHasUnsavedChanges(viewModel, true);
                var prompted = false;

                viewModel.SaveFileRequested += (_, e) =>
                {
                    prompted = true;
                    e.Confirmed = true;
                    e.FileName = targetPath;
                };

                var saved = await viewModel.SaveImageAsync();

                Assert.Multiple(() =>
                {
                    Assert.That(prompted, Is.True);
                    Assert.That(saved, Is.True);
                    Assert.That(File.Exists(targetPath), Is.True);
                    Assert.That(worker.FilePath, Is.EqualTo(targetPath));
                    Assert.That(viewModel.HasUnsavedChanges, Is.False);
                });
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Test]
        public async Task SaveImageAsync_WithKnownPath_SavesInPlaceWithoutPrompt()
        {
            var tempDir = CreateTempDir();
            try
            {
                var imagePath = Path.Combine(tempDir, "existing.img");
                var worker = CreateWorkerWithNestedFolder();
                await worker.SaveAsync(imagePath);
                worker.FilePath = imagePath;
                worker.AddFile("NEW.TXT", Encoding.ASCII.GetBytes("new"));

                var viewModel = CreateViewModel(worker);
                SetHasUnsavedChanges(viewModel, true);
                var prompted = false;
                viewModel.SaveFileRequested += (_, _) => prompted = true;

                var saved = await viewModel.SaveImageAsync();

                Assert.Multiple(() =>
                {
                    Assert.That(prompted, Is.False);
                    Assert.That(saved, Is.True);
                    Assert.That(viewModel.HasUnsavedChanges, Is.False);
                });

                var reopened = new DiskImageWorker(imagePath);
                await reopened.OpenAsync();
                Assert.That(reopened.FilesAndFolders.Select(e => e.Path), Does.Contain("NEW.TXT"));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Test]
        public async Task CloseImageAsync_WhenCancelled_ReturnsFalseAndKeepsImage()
        {
            var worker = CreateWorkerWithNestedFolder();
            var viewModel = CreateViewModel(worker);
            SetHasUnsavedChanges(viewModel, true);
            viewModel.CloseImageRequested += (_, e) => e.AllowClose = false;

            var closed = await viewModel.CloseImageAsync();

            Assert.Multiple(() =>
            {
                Assert.That(closed, Is.False);
                Assert.That(GetImageWorker(viewModel), Is.SameAs(worker));
                Assert.That(viewModel.HasUnsavedChanges, Is.True);
            });
        }

        [Test]
        public async Task CloseImageAsync_WhenSaveAccepted_SavesNewImageThenClearsState()
        {
            var tempDir = CreateTempDir();
            try
            {
                var targetPath = Path.Combine(tempDir, "closed.img");
                var worker = CreateWorkerWithNestedFolder();
                var viewModel = CreateViewModel(worker);
                SetHasUnsavedChanges(viewModel, true);
                viewModel.CloseImageRequested += (_, e) =>
                {
                    e.AllowClose = true;
                    e.SaveChanges = true;
                };
                viewModel.SaveFileRequested += (_, e) =>
                {
                    e.Confirmed = true;
                    e.FileName = targetPath;
                };

                var closed = await viewModel.CloseImageAsync();

                Assert.Multiple(() =>
                {
                    Assert.That(closed, Is.True);
                    Assert.That(File.Exists(targetPath), Is.True);
                    Assert.That(GetImageWorker(viewModel), Is.Null);
                    Assert.That(viewModel.HasUnsavedChanges, Is.False);
                    Assert.That(viewModel.TreeItems, Is.Empty);
                });
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Test]
        public async Task OpenImageFileAsync_OnSuccess_ResetsDirtyStateAndProgress()
        {
            var tempDir = CreateTempDir();
            try
            {
                var imagePath = Path.Combine(tempDir, "source.img");
                var sourceWorker = CreateWorkerWithNestedFolder();
                await sourceWorker.SaveAsync(imagePath);

                var viewModel = CreateViewModel(CreateWorkerWithNestedFolder());
                SetHasUnsavedChanges(viewModel, true);
                viewModel.SelectedItems.Add(new TreeItem("DOCS", "DOCS"));
                InvokeBuildTreeView(viewModel);

                await viewModel.OpenImageFileAsync(imagePath);

                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.HasUnsavedChanges, Is.False);
                    Assert.That(viewModel.HasImageError, Is.False);
                    Assert.That(viewModel.ImageErrorMessage, Is.Empty);
                    Assert.That(viewModel.IsProgressVisible, Is.False);
                    Assert.That(viewModel.SelectedItems, Is.Empty);
                    Assert.That(viewModel.StatusText, Does.StartWith("Opened:"));
                });
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Test]
        public async Task ExecuteNewAsync_WhenDialogConfirmed_CreatesCleanImage()
        {
            var viewModel = new MainViewModel();
            NewImageRequestEventArgs? captured = null;
            viewModel.NewImageRequested += (_, e) =>
            {
                captured = e;
                e.Confirmed = true;
                e.SelectedSize = 1_474_560;
            };

            await InvokePrivateTaskAsync(viewModel, "ExecuteNewAsync");

            var worker = GetImageWorker(viewModel);
            Assert.Multiple(() =>
            {
                Assert.That(captured, Is.Not.Null);
                Assert.That(worker, Is.Not.Null);
                Assert.That(worker!.IsLoaded, Is.True);
                Assert.That(viewModel.HasUnsavedChanges, Is.False);
                Assert.That(viewModel.StatusText, Does.Contain("New"));
            });
        }

        [Test]
        public async Task ExecuteOpenAsync_RequestsFilePathFromView()
        {
            var viewModel = new MainViewModel();
            OpenFileRequestEventArgs? captured = null;
            viewModel.OpenFileRequested += (_, e) => captured = e;

            await InvokePrivateTaskAsync(viewModel, "ExecuteOpenAsync");

            Assert.Multiple(() =>
            {
                Assert.That(captured, Is.Not.Null);
                Assert.That(captured!.Title, Does.Contain("Open"));
                Assert.That(captured.Filter, Does.Contain("*.ima"));
            });
        }

        [Test]
        public async Task ExecuteDeleteAsync_DeletesEverySelectedItem()
        {
            var worker = CreateWorkerWithNestedFolder();
            worker.AddFile("A.TXT", Encoding.ASCII.GetBytes("a"));
            worker.AddFile("B.TXT", Encoding.ASCII.GetBytes("b"));
            var viewModel = CreateViewModel(worker);
            viewModel.SelectedItems.Add(new TreeItem("A.TXT", "A.TXT", 1));
            viewModel.SelectedItems.Add(new TreeItem("B.TXT", "B.TXT", 1));
            string? error = null;
            viewModel.DeleteError += (_, message) => error = message;

            await InvokePrivateTaskAsync(viewModel, "ExecuteDeleteAsync");

            var paths = worker.FilesAndFolders.Select(entry => entry.Path).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(error, Is.Null);
                Assert.That(paths, Does.Not.Contain("A.TXT"));
                Assert.That(paths, Does.Not.Contain("B.TXT"));
                Assert.That(paths, Does.Contain("DOCS\\TEXT\\FILE.TXT"));
                Assert.That(viewModel.HasUnsavedChanges, Is.True);
            });
        }

        [Test]
        public async Task MoveItemsAsync_MovesEveryFileToTargetDirectory()
        {
            var worker = CreateWorkerWithNestedFolder();
            worker.AddFile("A.TXT", Encoding.ASCII.GetBytes("a"));
            worker.AddFile("B.TXT", Encoding.ASCII.GetBytes("b"));
            var viewModel = CreateViewModel(worker);
            string? error = null;
            viewModel.MoveError += (_, message) => error = message;
            var items = new[]
            {
                new TreeItem("A.TXT", "A.TXT", 1),
                new TreeItem("B.TXT", "B.TXT", 1)
            };

            await viewModel.MoveItemsAsync(items, "DOCS");

            var paths = worker.FilesAndFolders.Select(entry => entry.Path).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(error, Is.Null);
                Assert.That(paths, Does.Not.Contain("A.TXT"));
                Assert.That(paths, Does.Not.Contain("B.TXT"));
                Assert.That(paths, Does.Contain("DOCS\\A.TXT"));
                Assert.That(paths, Does.Contain("DOCS\\B.TXT"));
                Assert.That(viewModel.HasUnsavedChanges, Is.True);
            });
        }

        [Test]
        public async Task ExecuteBootSectorAsync_AfterEdit_RefreshesTreeView()
        {
            var worker = CreateWorkerWithNestedFolder();
            var viewModel = CreateViewModel(worker);
            InvokeBuildTreeView(viewModel);
            var treeBuilds = 0;
            viewModel.TreeViewBuilt += (_, _) => treeBuilds++;

            viewModel.BootSectorEditRequested += (_, e) =>
            {
                e.Confirmed = true;
                e.EditedBootSector = (byte[])e.BootSector.Clone();
            };

            await InvokePrivateTaskAsync(viewModel, "ExecuteBootSectorAsync");

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.HasUnsavedChanges, Is.True);
                Assert.That(viewModel.StatusText, Is.EqualTo("Boot sector saved."));
                Assert.That(treeBuilds, Is.EqualTo(1), "The tree must be rebuilt after a boot-sector edit.");
            });
        }

        private static MainViewModel CreateViewModel(DiskImageWorker worker)
        {
            var viewModel = new MainViewModel();
            var imageWorkerField = typeof(MainViewModel).GetField("_imageWorker", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(imageWorkerField, Is.Not.Null);
            imageWorkerField!.SetValue(viewModel, worker);
            return viewModel;
        }

        private static DiskImageWorker CreateWorkerWithNestedFolder()
        {
            var worker = new DiskImageWorker(string.Empty);
            worker.CreateBlankImage(1_474_560, "DISK");
            worker.CreateFolder(string.Empty, "DOCS");
            worker.CreateFolder("DOCS", "TEXT");
            worker.AddFile("DOCS\\TEXT", "FILE.TXT", Encoding.ASCII.GetBytes("hello"));
            return worker;
        }

        private static void InvokeBuildTreeView(MainViewModel viewModel)
        {
            var buildTreeViewMethod = typeof(MainViewModel).GetMethod("BuildTreeView", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(buildTreeViewMethod, Is.Not.Null);
            buildTreeViewMethod!.Invoke(viewModel, null);
        }

        private static async Task InvokePrivateTaskAsync(MainViewModel viewModel, string methodName)
        {
            var method = typeof(MainViewModel).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            var task = (Task)method!.Invoke(viewModel, null)!;
            await task;
        }

        private static TreeItem? FindTreeItem(IEnumerable<TreeItem> items, string path)
        {
            foreach (var item in items)
            {
                if (item.Path == path)
                    return item;

                var childMatch = FindTreeItem(item.Children, path);
                if (childMatch != null)
                    return childMatch;
            }

            return null;
        }

        private static void SetPromptForSavePath(MainViewModel viewModel, Func<string?> prompt)
        {
            var field = typeof(MainViewModel).GetField("_promptForSavePath", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null);
            field!.SetValue(viewModel, prompt);
        }

        private static void SetHasUnsavedChanges(MainViewModel viewModel, bool value)
        {
            var property = typeof(MainViewModel).GetProperty("HasUnsavedChanges", BindingFlags.Instance | BindingFlags.Public);
            Assert.That(property, Is.Not.Null);
            Assert.That(property!.CanWrite, Is.True);
            property!.SetValue(viewModel, value);
        }

        private static DiskImageWorker? GetImageWorker(MainViewModel viewModel)
        {
            var field = typeof(MainViewModel).GetField("_imageWorker", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(field, Is.Not.Null);
            return (DiskImageWorker?)field!.GetValue(viewModel);
        }

        private static async Task<bool> InvokeSaveCurrentImageBeforeDiscardingAsync(MainViewModel viewModel)
        {
            var method = typeof(MainViewModel).GetMethod("SaveCurrentImageBeforeDiscardingAsync", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            var task = (Task<bool>)method!.Invoke(viewModel, null)!;
            return await task;
        }

        private static void InvokeExecuteClose(MainViewModel viewModel)
        {
            var method = typeof(MainViewModel).GetMethod("ExecuteClose", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            method!.Invoke(viewModel, new object?[] { null });
        }

        private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (!condition() && DateTime.UtcNow < deadline)
                await Task.Delay(10);
        }

        private static string CreateTempDir()
        {
            var path = Path.Combine(Path.GetTempPath(), "NetImageTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void DeleteTempDir(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
