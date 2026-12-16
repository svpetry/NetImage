using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetImage.Workers;
using NUnit.Framework;

namespace NetImage.Tests.Workers
{
    /// <summary>
    /// Regression coverage for image integrity: commit safety, rejected malformed images, path containment,
    /// partition-relative offsets, and transactional boot-sector edits.
    /// </summary>
    [TestFixture]
    public class ImageIntegrityTests
    {
        private const int SectorSize = 512;
        private const long FloppySize = 1_474_560;
        private string _tempDirectory = null!;

        [SetUp]
        public void SetUp()
        {
            _tempDirectory = Path.Combine(Path.GetTempPath(), $"NetImageIntegrityTests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDirectory);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_tempDirectory))
                ForceDeleteDirectory(_tempDirectory);
        }

        [Test]
        public async Task SaveAsync_WhenDestinationCannotBeReplaced_KeepsPreviousFileAndRemovesTemporaryFile()
        {
            var imagePath = Path.Combine(_tempDirectory, "image.img");
            var worker = new DiskImageWorker(imagePath);
            worker.CreateBlankImage(FloppySize, "DISK");
            worker.AddFile("KEEP.TXT", new byte[] { 1, 2, 3 });
            await worker.SaveAsync(imagePath);

            var original = await File.ReadAllBytesAsync(imagePath);

            using (var lockStream = new FileStream(imagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.ThrowsAsync<IOException>(async () => await worker.SaveAsync(imagePath));
            }

            Assert.Multiple(() =>
            {
                Assert.That(File.ReadAllBytes(imagePath), Is.EqualTo(original));
                Assert.That(Directory.GetFiles(_tempDirectory, $".{Path.GetFileName(imagePath)}.*.tmp"), Is.Empty);
            });
        }

        [Test]
        public async Task OpenAsync_WithTruncatedFatImage_DoesNotMarkItLoaded()
        {
            var imagePath = Path.Combine(_tempDirectory, "truncated.img");
            var source = new DiskImageWorker(imagePath);
            source.CreateBlankImage(FloppySize, "DISK");
            source.AddFile("TEST.TXT", new byte[] { 7 });

            var truncated = source.GetImageData()!.Take(2 * SectorSize).ToArray();
            await File.WriteAllBytesAsync(imagePath, truncated);

            var worker = new DiskImageWorker(imagePath);
            await worker.OpenAsync();

            Assert.Multiple(() =>
            {
                Assert.That(worker.IsLoaded, Is.False);
                Assert.That(worker.FilesystemType, Is.Null);
                Assert.That(worker.FilesAndFolders, Is.Empty);
                Assert.That(worker.GetTotalBytes(), Is.Zero);
                Assert.That(worker.GetFileContent("TEST.TXT"), Is.Null);
            });
        }

        [Test]
        public async Task OpenAsync_WithBootSectorClaimingMoreSectorsThanImage_DoesNotMarkItLoaded()
        {
            var imagePath = Path.Combine(_tempDirectory, "oversized-geometry.img");
            var data = CreateBlankImageBytes(FloppySize);

            // Keep a valid boot signature and BPB shape, but claim a geometry the file cannot contain.
            WriteUInt32(data, 32, 0x0001_0000u);
            await File.WriteAllBytesAsync(imagePath, data);

            var worker = new DiskImageWorker(imagePath);
            await worker.OpenAsync();

            Assert.Multiple(() =>
            {
                Assert.That(worker.IsLoaded, Is.False);
                Assert.That(worker.FilesystemType, Is.Null);
                Assert.That(worker.FilesAndFolders, Is.Empty);
            });
        }

        [Test]
        public void ResolveSafeDestinationPath_NeutralizesTraversalButRejectsAlternateDataStreams()
        {
            var root = Path.Combine(_tempDirectory, "dest");
            Directory.CreateDirectory(root);

            Assert.Multiple(() =>
            {
                Assert.That(DiskImageWorker.ResolveSafeDestinationPath(root, @"..\..\outside.txt"),
                    Is.EqualTo(Path.Combine(root, "outside.txt")));
                Assert.That(DiskImageWorker.ResolveSafeDestinationPath(root, @"sub\..\nested\ok.txt"),
                    Is.EqualTo(Path.Combine(root, "sub", "nested", "ok.txt")));
                Assert.That(DiskImageWorker.ResolveSafeDestinationPath(root, @"C:\Windows\evil.dll"),
                    Is.EqualTo(Path.Combine(root, "Windows", "evil.dll")));
                Assert.That(DiskImageWorker.ResolveSafeDestinationPath(root, "FILE.TXT:hidden"), Is.Null);
            });

            Assert.That(DiskImageWorker.TryWriteFileWithinRoot(root, "FILE.TXT:hidden", new byte[] { 1 }), Is.False);
            Assert.That(Directory.GetFiles(root), Is.Empty);
        }

        [Test]
        public void AddFile_WithTraversalInTargetDirectory_IsRejectedWithoutCreatingAnEntry()
        {
            var worker = new DiskImageWorker(string.Empty);
            worker.CreateBlankImage(FloppySize, "DISK");
            worker.CreateFolder(string.Empty, "SUB");
            var originalImage = worker.GetImageData()!;

            Assert.Throws<InvalidOperationException>(() =>
                worker.AddFile(@"SUB\..", "EVIL.TXT", new byte[] { 1 }));

            Assert.Multiple(() =>
            {
                Assert.That(worker.GetImageData(), Is.EqualTo(originalImage));
                Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Does.Not.Contain("EVIL.TXT"));
                Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Does.Not.Contain(@"SUB\EVIL.TXT"));
            });
        }

        [Test]
        public void UpdateBootSector_WithInvalidBootSector_RollsBackBytesAndParsedState()
        {
            var worker = new DiskImageWorker(string.Empty);
            worker.CreateBlankImage(FloppySize, "DISK");
            worker.AddFile("KEEP.TXT", new byte[] { 9, 8, 7 });
            var original = worker.GetImageData()!;

            var invalidBootSector = original.AsSpan(0, SectorSize).ToArray();
            invalidBootSector[510] = 0x00;
            invalidBootSector[511] = 0x00;

            Assert.Throws<ArgumentException>(() => worker.UpdateBootSector(0, invalidBootSector));

            Assert.Multiple(() =>
            {
                Assert.That(worker.IsLoaded, Is.True);
                Assert.That(worker.FilesystemType, Is.EqualTo(DiskImageWorker.FatType.Fat12));
                Assert.That(worker.GetImageData(), Is.EqualTo(original));
                Assert.That(worker.FilesAndFolders.Select(entry => entry.Path), Does.Contain("KEEP.TXT"));
                Assert.That(worker.GetFileContent("KEEP.TXT"), Is.EqualTo(new byte[] { 9, 8, 7 }));
            });
        }

        [Test]
        public async Task UpdateBootSector_WithValidBootSector_ReparsesChangedGeometry()
        {
            var worker = new DiskImageWorker(string.Empty);
            worker.CreateBlankImage(FloppySize, "DISK");
            worker.AddFile("PERSIST.TXT", new byte[] { 1, 2, 3 });
            var capacityBefore = worker.GetTotalBytes();

            var editedBootSector = worker.GetImageData()!.AsSpan(0, SectorSize).ToArray();
            var originalSectors = ReadUInt32(editedBootSector, 32);
            var editedSectors = originalSectors - 500;
            WriteUInt32(editedBootSector, 32, editedSectors);

            worker.UpdateBootSector(0, editedBootSector);

            var image = worker.GetImageData()!;
            Assert.Multiple(() =>
            {
                Assert.That(worker.IsLoaded, Is.True);
                Assert.That(ReadUInt32(image, 32), Is.EqualTo(editedSectors));
                Assert.That(worker.GetTotalBytes(), Is.EqualTo(capacityBefore - (500 * SectorSize)));
            });

            // A successful edit must survive the save/reopen round trip with the new geometry.
            var imagePath = Path.Combine(_tempDirectory, "boot-edit.img");
            await worker.SaveAsync(imagePath);
            var reopened = new DiskImageWorker(imagePath);
            await reopened.OpenAsync();

            Assert.Multiple(() =>
            {
                Assert.That(reopened.IsLoaded, Is.True);
                Assert.That(ReadUInt32(reopened.GetImageData()!, 32), Is.EqualTo(editedSectors));
                Assert.That(reopened.GetTotalBytes(), Is.EqualTo(capacityBefore - (500 * SectorSize)));
                Assert.That(reopened.GetFileContent("PERSIST.TXT"), Is.EqualTo(new byte[] { 1, 2, 3 }));
            });
        }

        [Test]
        public async Task GetSectorMap_AndFormatImage_UseThePartitionBootSectorOffset()
        {
            var worker = new DiskImageWorker(string.Empty);
            worker.CreateHardDiskImage(64, 4, 63, "DISK");
            worker.AddFile("KEEP.TXT", new byte[] { 4, 5, 6 });

            var partitionSector = (int)worker.GetPartitionStartSector();
            var partitionOffset = partitionSector * SectorSize;
            var map = worker.GetSectorMap();

            Assert.Multiple(() =>
            {
                Assert.That(map.HasPartition, Is.True);
                Assert.That(map.PartitionStartSector, Is.EqualTo((uint)partitionSector));
                Assert.That(map.BytesPerSector, Is.EqualTo(SectorSize));
                Assert.That(map.SectorTypes[0], Is.EqualTo(DiskImageWorker.SectorType.PartitionTable));
                Assert.That(map.SectorTypes[partitionSector], Is.EqualTo(DiskImageWorker.SectorType.BootSector));
                Assert.That(map.TotalAllocatedSectors,
                    Is.EqualTo((worker.GetTotalBytes() - worker.GetFreeBytes()) / map.BytesPerSector));
            });

            var beforeFormat = worker.GetImageData()!;
            var bootSector = beforeFormat.AsSpan(partitionOffset, SectorSize).ToArray();
            var reservedSectors = BitConverter.ToUInt16(bootSector, 14);
            Assert.That(map.SectorTypes[partitionSector + reservedSectors], Is.EqualTo(DiskImageWorker.SectorType.FatTable));

            worker.FormatImage();
            var afterFormat = worker.GetImageData()!;

            Assert.Multiple(() =>
            {
                Assert.That(worker.IsLoaded, Is.True);
                Assert.That(afterFormat.AsSpan(partitionOffset, SectorSize).SequenceEqual(bootSector), Is.True);
                Assert.That(worker.FilesAndFolders, Is.Empty);
                Assert.That(worker.GetFreeBytes(), Is.EqualTo(worker.GetTotalBytes()));
            });

            // Verify the formatted image after a save/reopen round trip as well.
            var imagePath = Path.Combine(_tempDirectory, "formatted.img");
            await worker.SaveAsync(imagePath);
            var reopened = new DiskImageWorker(imagePath);
            await reopened.OpenAsync();

            Assert.Multiple(() =>
            {
                Assert.That(reopened.IsLoaded, Is.True);
                Assert.That(reopened.GetPartitionStartSector(), Is.EqualTo((uint)partitionSector));
                Assert.That(reopened.GetImageData()!.AsSpan(partitionOffset, SectorSize).SequenceEqual(bootSector), Is.True);
                Assert.That(reopened.FilesAndFolders, Is.Empty);
                Assert.That(reopened.GetFreeBytes(), Is.EqualTo(reopened.GetTotalBytes()));
            });
        }

        [Test]
        public async Task OpenAsync_WithCyclicDirectoryTree_RejectsImageSafely()
        {
            var imagePath = Path.Combine(_tempDirectory, "cycle.img");
            var source = new DiskImageWorker(imagePath);
            source.CreateBlankImage(FloppySize, "DISK");
            source.CreateFolder(string.Empty, "A");
            source.CreateFolder("A", "B");
            await source.SaveAsync(imagePath);

            var image = File.ReadAllBytes(imagePath);
            var rootEntryCount = BitConverter.ToUInt16(image, 17);
            var folderAEntry = FindEntryInDirectory(image, GetRootDirectoryOffset(image), "A", rootEntryCount);
            var folderACluster = ReadUInt16(image, folderAEntry + 26);
            var folderBEntry = FindEntryInDirectory(image, GetClusterDataOffset(image, folderACluster), "B");

            // Point A's child B back at A's own cluster, creating a real A -> A directory cycle.
            WriteUInt16(image, folderBEntry + 26, folderACluster);
            await File.WriteAllBytesAsync(imagePath, image);

            var worker = new DiskImageWorker(imagePath);
            await worker.OpenAsync();

            Assert.Multiple(() =>
            {
                Assert.That(worker.IsLoaded, Is.False);
                Assert.That(worker.FilesystemType, Is.Null);
                Assert.That(worker.FilesAndFolders, Is.Empty);
                Assert.That(worker.GetTotalBytes(), Is.Zero);
            });
        }

        [Test]
        public async Task OpenAsync_WithUnalignedNon512Partition_RejectsInsteadOfRoundingDown()
        {
            var imagePath = Path.Combine(_tempDirectory, "unaligned-1024.img");
            await File.WriteAllBytesAsync(imagePath, CreatePartitionImage(
                bytesPerSector: 1024, partitionLba: 63, filesystemSectors: 1024,
                sectorsPerCluster: 2, rootEntries: 224, sectorsPerFat: 1));

            var worker = new DiskImageWorker(imagePath);
            await worker.OpenAsync();

            Assert.Multiple(() =>
            {
                Assert.That(worker.IsLoaded, Is.False);
                Assert.That(worker.FilesystemType, Is.Null);
                Assert.That(worker.FilesAndFolders, Is.Empty);
                Assert.That(worker.GetPartitionStartSector(), Is.EqualTo(0u));
            });
        }

        [Test]
        public async Task Non512ByteSectorPartition_OpenWriteReopenAndFormat()
        {
            const int bytesPerSector = 1024;
            const uint partitionLba = 64;
            const uint filesystemSectors = 1024;
            const int expectedBootOffset = (int)(partitionLba * 512);

            var imagePath = Path.Combine(_tempDirectory, "sector1024.img");
            await File.WriteAllBytesAsync(imagePath, CreatePartitionImage(
                bytesPerSector, partitionLba, filesystemSectors,
                sectorsPerCluster: 2, rootEntries: 224, sectorsPerFat: 1));

            var worker = new DiskImageWorker(imagePath);
            await worker.OpenAsync();

            Assert.Multiple(() =>
            {
                Assert.That(worker.IsLoaded, Is.True);
                Assert.That(worker.FilesystemType, Is.EqualTo(DiskImageWorker.FatType.Fat12));
                Assert.That(worker.BytesPerSector, Is.EqualTo((uint)bytesPerSector));
                Assert.That(worker.GetPartitionStartSector(), Is.EqualTo(32u));
                Assert.That(worker.GetBootSectorOffset(), Is.EqualTo(expectedBootOffset));
            });

            var content = Enumerable.Range(0, 3000).Select(i => (byte)(i % 251)).ToArray();
            worker.AddFile("DATA.TXT", content);
            Assert.That(worker.GetFileContent("DATA.TXT"), Is.EqualTo(content));
            await worker.SaveAsync(imagePath);

            var reopened = new DiskImageWorker(imagePath);
            await reopened.OpenAsync();
            var map = reopened.GetSectorMap();

            Assert.Multiple(() =>
            {
                Assert.That(reopened.IsLoaded, Is.True);
                Assert.That(reopened.GetBootSectorOffset(), Is.EqualTo(expectedBootOffset));
                Assert.That(reopened.GetFileContent("DATA.TXT"), Is.EqualTo(content));
                Assert.That(map.BytesPerSector, Is.EqualTo((uint)bytesPerSector));
                Assert.That(map.SectorTypes[32], Is.EqualTo(DiskImageWorker.SectorType.BootSector));
            });

            var bootSector = reopened.GetImageData()!.AsSpan(expectedBootOffset, SectorSize).ToArray();
            reopened.FormatImage();

            Assert.Multiple(() =>
            {
                Assert.That(reopened.IsLoaded, Is.True);
                Assert.That(reopened.GetBootSectorOffset(), Is.EqualTo(expectedBootOffset));
                Assert.That(reopened.FilesAndFolders, Is.Empty);
                Assert.That(reopened.GetFreeBytes(), Is.EqualTo(reopened.GetTotalBytes()));
                Assert.That(reopened.GetImageData()!.AsSpan(expectedBootOffset, SectorSize).SequenceEqual(bootSector), Is.True);
            });

            var formattedPath = Path.Combine(_tempDirectory, "sector1024-formatted.img");
            await reopened.SaveAsync(formattedPath);
            var final = new DiskImageWorker(formattedPath);
            await final.OpenAsync();

            Assert.Multiple(() =>
            {
                Assert.That(final.IsLoaded, Is.True);
                Assert.That(final.BytesPerSector, Is.EqualTo((uint)bytesPerSector));
                Assert.That(final.GetBootSectorOffset(), Is.EqualTo(expectedBootOffset));
                Assert.That(final.FilesAndFolders, Is.Empty);
                Assert.That(final.GetFreeBytes(), Is.EqualTo(final.GetTotalBytes()));
                Assert.That(final.GetImageData()!.AsSpan(expectedBootOffset, SectorSize).SequenceEqual(bootSector), Is.True);
            });
        }

        private static byte[] CreatePartitionImage(
            ushort bytesPerSector,
            uint partitionLba,
            uint filesystemSectors,
            byte sectorsPerCluster,
            ushort rootEntries,
            ushort sectorsPerFat)
        {
            var partitionByteOffset = checked((int)((long)partitionLba * 512));
            var imageSize = checked((int)(partitionByteOffset + ((long)filesystemSectors * bytesPerSector)));
            var image = new byte[imageSize];

            // Minimal MBR with one active FAT12 partition at the requested 512-byte LBA.
            image[0] = 0xEB;
            image[510] = 0x55;
            image[511] = 0xAA;
            image[446] = 0x80;
            image[450] = 0x01;
            WriteUInt32(image, 446 + 8, partitionLba);
            WriteUInt32(image, 446 + 12, filesystemSectors * (bytesPerSector / 512u));

            var boot = partitionByteOffset;
            image[boot] = 0xEB;
            image[boot + 1] = 0x76;
            image[boot + 2] = 0x90;
            const string oem = "MSDOS5.0";
            for (var i = 0; i < oem.Length; i++)
                image[boot + 3 + i] = (byte)oem[i];

            WriteUInt16(image, boot + 11, bytesPerSector);
            image[boot + 13] = sectorsPerCluster;
            WriteUInt16(image, boot + 14, 1); // reserved sectors
            image[boot + 16] = 2;             // FAT copies
            WriteUInt16(image, boot + 17, rootEntries);
            WriteUInt16(image, boot + 19, (ushort)filesystemSectors);
            image[boot + 21] = 0xF8;
            WriteUInt16(image, boot + 22, sectorsPerFat);
            WriteUInt16(image, boot + 24, 63);
            WriteUInt16(image, boot + 26, 4);
            WriteUInt32(image, boot + 28, partitionLba);
            image[boot + 510] = 0x55;
            image[boot + 511] = 0xAA;

            // One reserved sector, then both FAT copies. The FAT12 reserved entries are enough for an empty volume.
            var fatStart = boot + bytesPerSector;
            for (var fat = 0; fat < 2; fat++)
            {
                var offset = fatStart + (fat * bytesPerSector);
                image[offset] = 0xF8;
                image[offset + 1] = 0xFF;
                image[offset + 2] = 0xFF;
            }

            return image;
        }

        private static int GetRootDirectoryOffset(byte[] image)
        {
            var bytesPerSector = BitConverter.ToUInt16(image, 11);
            var reserved = BitConverter.ToUInt16(image, 14);
            var numFats = image[16];
            var sectorsPerFat = BitConverter.ToUInt16(image, 22);
            return (int)((reserved + (numFats * sectorsPerFat)) * bytesPerSector);
        }

        private static int GetClusterDataOffset(byte[] image, uint cluster)
        {
            var bytesPerSector = BitConverter.ToUInt16(image, 11);
            var sectorsPerCluster = image[13];
            var reserved = BitConverter.ToUInt16(image, 14);
            var numFats = image[16];
            var sectorsPerFat = BitConverter.ToUInt16(image, 22);
            var rootEntries = BitConverter.ToUInt16(image, 17);
            var rootDirSectors = ((rootEntries * 32) + bytesPerSector - 1) / bytesPerSector;
            var dataStartSector = reserved + (numFats * sectorsPerFat) + rootDirSectors;
            return (int)((dataStartSector + ((cluster - 2) * sectorsPerCluster)) * bytesPerSector);
        }

        private static int FindEntryInDirectory(byte[] image, int directoryOffset, string name, int maxEntries = int.MaxValue)
        {
            var expected = name.PadRight(11, ' ');
            for (var i = 0; i < maxEntries; i++)
            {
                var offset = directoryOffset + (i * 32);
                if (offset + 32 > image.Length || image[offset] == 0x00)
                    break;

                var matches = true;
                for (var j = 0; j < 11; j++)
                {
                    if (image[offset + j] != (byte)expected[j])
                    {
                        matches = false;
                        break;
                    }
                }

                if (matches)
                    return offset;
            }

            throw new InvalidOperationException($"Directory entry '{name}' was not found.");
        }

        private static byte[] CreateBlankImageBytes(long size)
        {
            var worker = new DiskImageWorker(string.Empty);
            worker.CreateBlankImage(size, "DISK");
            return worker.GetImageData()!;
        }

        private static ushort ReadUInt16(byte[] data, int offset)
            => BitConverter.ToUInt16(data, offset);

        private static void WriteUInt16(byte[] data, int offset, ushort value)
        {
            var bytes = BitConverter.GetBytes(value);
            Array.Copy(bytes, 0, data, offset, bytes.Length);
        }

        private static uint ReadUInt32(byte[] data, int offset)
            => BitConverter.ToUInt32(data, offset);

        private static void WriteUInt32(byte[] data, int offset, uint value)
        {
            var bytes = BitConverter.GetBytes(value);
            Array.Copy(bytes, 0, data, offset, bytes.Length);
        }

        private static void ForceDeleteDirectory(string path)
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                Directory.Delete(path);
                return;
            }

            foreach (var directory in Directory.GetDirectories(path))
                ForceDeleteDirectory(directory);

            foreach (var file in Directory.GetFiles(path))
                File.Delete(file);

            Directory.Delete(path);
        }
    }
}
