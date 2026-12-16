using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetImage.Workers;
using NUnit.Framework;

namespace NetImage.Tests.Workers
{
    [TestFixture]
    public class BatchTests
    {
        private string? _tempDirectory;

        [SetUp]
        public void SetUp()
        {
            _tempDirectory = Path.Combine(Path.GetTempPath(), $"NetImageBatchTests_{Guid.NewGuid()}");
            Directory.CreateDirectory(_tempDirectory);
        }

        [TearDown]
        public void TearDown()
        {
            if (_tempDirectory != null && Directory.Exists(_tempDirectory))
                Directory.Delete(_tempDirectory, recursive: true);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void AddHostDirectory_WhenImportFails_RollsBackEntireFolder(bool useAsync)
        {
            var worker = NewWorker();
            var sourceFolder = Path.Combine(_tempDirectory!, "Source");
            Directory.CreateDirectory(sourceFolder);
            File.WriteAllBytes(Path.Combine(sourceFolder, "1_OK.TXT"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(sourceFolder, "2_TOO_BIG.BIN"), new byte[(int)worker.GetFreeBytes()]);

            var before = worker.GetImageData()!;

            if (useAsync)
                Assert.ThrowsAsync<InvalidOperationException>(() => worker.AddHostDirectoryAsync(string.Empty, sourceFolder, 0));
            else
                Assert.Throws<InvalidOperationException>(() => worker.AddHostDirectory(string.Empty, sourceFolder));

            var after = worker.GetImageData()!;
            Assert.That(after, Is.EqualTo(before), "a failed folder import must restore every image byte");
            Assert.That(worker.FilesAndFolders, Is.Empty);
            Assert.That(worker.GetFreeBytes(), Is.EqualTo(worker.GetTotalBytes()));
        }

        [Test]
        public void DeleteEntries_WhenOnePathIsMissing_ThrowsAndDeletesNothing()
        {
            var worker = NewWorker();
            worker.AddFile("A.TXT", new byte[] { 1 });
            worker.AddFile("B.TXT", new byte[] { 2 });
            worker.AddFile("C.TXT", new byte[] { 3 });
            var before = worker.GetImageData()!;

            Assert.Throws<FileNotFoundException>(() => worker.DeleteEntries(new[] { "A.TXT", "MISSING.TXT", "B.TXT" }));

            Assert.That(worker.GetImageData()!, Is.EqualTo(before));
            Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Is.EquivalentTo(new[] { "A.TXT", "B.TXT", "C.TXT" }));
            Assert.That(worker.GetFileContent("A.TXT"), Is.EqualTo(new byte[] { 1 }));
            Assert.That(worker.GetFileContent("B.TXT"), Is.EqualTo(new byte[] { 2 }));
        }

        [Test]
        public async Task DeleteEntries_WithNestedPaths_DeletesEachEntryOnce()
        {
            var worker = NewWorker();
            var freeBefore = worker.GetFreeBytes();
            worker.CreateFolder(string.Empty, "DOCS");
            worker.AddFile("DOCS", "INNER.TXT", new byte[] { 7 });
            worker.AddFile("TOP.TXT", new byte[] { 8 });

            worker.DeleteEntries(new[] { "DOCS", @"docs\inner.txt", "TOP.TXT" });

            Assert.That(worker.GetFreeBytes(), Is.EqualTo(freeBefore));
            Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Is.Empty);

            var imagePath = Path.Combine(_tempDirectory!, "after-delete.img");
            await worker.SaveAsync(imagePath);
            var reopened = new DiskImageWorker(imagePath);
            await reopened.OpenAsync();
            Assert.That(reopened.FilesAndFolders, Is.Empty);
        }

        [Test]
        public void MoveEntries_WhenSecondMoveHasNoDestinationSlot_ThrowsAndRestoresAllMoves()
        {
            var worker = NewWorker();
            worker.CreateFolder(string.Empty, "SRC");
            worker.AddFile("SRC", "A.TXT", new byte[] { 1 });
            worker.AddFile("SRC", "B.TXT", new byte[] { 2 });

            // Root has 224 slots: SRC plus 222 files leaves exactly one slot for the first move.
            for (var i = 0; i < 222; i++)
                worker.AddFile($"F{i:D3}.TXT", Array.Empty<byte>());

            var before = worker.GetImageData()!;

            Assert.Throws<InvalidOperationException>(() => worker.MoveEntries(new[] { @"SRC\A.TXT", @"SRC\B.TXT" }, string.Empty));

            Assert.That(worker.GetImageData()!, Is.EqualTo(before));
            Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Does.Contain(@"SRC\A.TXT"));
            Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Does.Contain(@"SRC\B.TXT"));
            Assert.That(worker.FilesAndFolders.Count(entry => entry.Path.StartsWith("F", StringComparison.OrdinalIgnoreCase)), Is.EqualTo(222));
            Assert.That(worker.GetFileContent(@"SRC\A.TXT"), Is.EqualTo(new byte[] { 1 }));
            Assert.That(worker.GetFileContent(@"SRC\B.TXT"), Is.EqualTo(new byte[] { 2 }));
        }

        [Test]
        public async Task MoveEntries_WhenAllMovesSucceed_MovesEveryFileAndKeepsContent()
        {
            var worker = NewWorker();
            worker.CreateFolder(string.Empty, "DOCS");
            worker.AddFile("A.TXT", new byte[] { 1, 2 });
            worker.AddFile("B.TXT", new byte[] { 3, 4 });
            var freeBefore = worker.GetFreeBytes();

            worker.MoveEntries(new[] { "A.TXT", "B.TXT" }, "DOCS");

            Assert.That(worker.GetFreeBytes(), Is.EqualTo(freeBefore), "a move must reuse the existing cluster chain");
            Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Is.EquivalentTo(new[]
            {
                "DOCS",
                @"DOCS\A.TXT",
                @"DOCS\B.TXT"
            }));
            Assert.That(worker.GetFileContent(@"DOCS\A.TXT"), Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(worker.GetFileContent(@"DOCS\B.TXT"), Is.EqualTo(new byte[] { 3, 4 }));

            var imagePath = Path.Combine(_tempDirectory!, "after-move.img");
            await worker.SaveAsync(imagePath);
            var reopened = new DiskImageWorker(imagePath);
            await reopened.OpenAsync();
            Assert.That(reopened.GetFileContent(@"DOCS\A.TXT"), Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(reopened.GetFileContent(@"DOCS\B.TXT"), Is.EqualTo(new byte[] { 3, 4 }));
        }

        private DiskImageWorker NewWorker()
        {
            var worker = new DiskImageWorker(string.Empty);
            worker.CreateBlankImage(1_474_560);
            return worker;
        }
    }
}
