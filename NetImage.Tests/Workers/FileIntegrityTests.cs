using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NetImage.Workers;
using NUnit.Framework;

namespace NetImage.Tests.Workers
{
    /// <summary>
    /// Regression tests for file-level integrity: a move must keep the source entry's FAT metadata, and a file whose
    /// declared size cannot be read must fail instead of being returned as a silently truncated byte array.
    /// </summary>
    [TestFixture]
    public class FileIntegrityTests
    {
        private const long FloppyImageSize = 1_474_560;
        private string? _tempDirectory;

        [SetUp]
        public void SetUp()
        {
            _tempDirectory = Path.Combine(Path.GetTempPath(), $"NetImageIntegrityTests_{Guid.NewGuid()}");
            Directory.CreateDirectory(_tempDirectory);
        }

        [TearDown]
        public void TearDown()
        {
            if (_tempDirectory != null && Directory.Exists(_tempDirectory))
                Directory.Delete(_tempDirectory, recursive: true);
        }

        [Test]
        public async Task GetFileContent_WithCompleteMultiClusterFile_ReturnsAllBytes()
        {
            var filePath = Path.Combine(_tempDirectory!, "complete.img");
            var content = Enumerable.Range(0, 700).Select(i => (byte)(i % 251)).ToArray();
            var worker = new DiskImageWorker(filePath);
            worker.CreateBlankImage(FloppyImageSize);
            worker.AddFile("COMPLETE.BIN", content);
            await worker.SaveAsync(filePath);

            var reopened = new DiskImageWorker(filePath);
            await reopened.OpenAsync();

            Assert.That(reopened.GetFileContent("COMPLETE.BIN"), Is.EqualTo(content));
        }

        [Test]
        public async Task GetFileContent_WhenClusterChainEndsBeforeDeclaredSize_ThrowsInvalidDataException()
        {
            // Arrange - a 700-byte file needs two 512-byte clusters. Mark its first cluster as end-of-chain in the
            // saved image so only half of the declared bytes can be reached.
            var filePath = Path.Combine(_tempDirectory!, "short-chain.img");
            var content = Enumerable.Range(0, 700).Select(i => (byte)(i % 251)).ToArray();
            var worker = new DiskImageWorker(filePath);
            worker.CreateBlankImage(FloppyImageSize);
            worker.AddFile("TRUNC.BIN", content);
            await worker.SaveAsync(filePath);

            var image = File.ReadAllBytes(filePath);
            var firstCluster = GetEntryFirstCluster(image, FindRootEntryOffset(image, "TRUNC.BIN"));
            Assert.That(ReadFat12Chain(image, firstCluster).Count, Is.GreaterThan(1), "the test needs a multi-cluster file");
            TruncateFat12Chain(image, firstCluster);
            File.WriteAllBytes(filePath, image);

            var reopened = new DiskImageWorker(filePath);
            await reopened.OpenAsync();

            // Act / Assert
            var exception = Assert.Throws<InvalidDataException>(() => reopened.GetFileContent("TRUNC.BIN"));
            Assert.That(exception!.Message, Does.Contain("incomplete"));
        }

        [Test]
        public async Task GetFileContent_WhenDeclaredSizeExceedsReadableImageBytes_ThrowsInvalidDataException()
        {
            // Arrange - a size larger than the entire image can never be satisfied by any cluster chain.
            var filePath = Path.Combine(_tempDirectory!, "huge-size.img");
            var worker = new DiskImageWorker(filePath);
            worker.CreateBlankImage(FloppyImageSize);
            worker.AddFile("SMALL.BIN", new byte[] { 1, 2, 3 });
            await worker.SaveAsync(filePath);

            var image = File.ReadAllBytes(filePath);
            var entryOffset = FindRootEntryOffset(image, "SMALL.BIN");
            BitConverter.GetBytes((uint)image.Length).CopyTo(image, entryOffset + 28);
            File.WriteAllBytes(filePath, image);

            var reopened = new DiskImageWorker(filePath);
            await reopened.OpenAsync();

            // Act / Assert
            var exception = Assert.Throws<InvalidDataException>(() => reopened.GetFileContent("SMALL.BIN"));
            Assert.That(exception!.Message, Does.Contain("incomplete"));
        }

        [Test]
        public async Task MoveEntry_PreservesFatAttributesAndTimestamps()
        {
            // Arrange - plant distinctive metadata in the source entry. The public API writes current timestamps and
            // default attributes, so the only way to test preservation is to patch the saved image before reopening.
            var filePath = Path.Combine(_tempDirectory!, "metadata-move.img");
            var content = Encoding.ASCII.GetBytes("metadata must survive a move");
            var worker = new DiskImageWorker(filePath);
            worker.CreateBlankImage(FloppyImageSize, "DISK");
            worker.AddFile("ATTR.TXT", content);
            worker.CreateFolder(string.Empty, "DOCS");
            await worker.SaveAsync(filePath);

            const byte attributes = 0x27; // READ_ONLY | HIDDEN | SYSTEM | ARCHIVE
            const byte creationTenths = 0x5A;
            const ushort creationTime = 0x528F;
            const ushort creationDate = 0x52C7;
            const ushort accessDate = 0x4D77;
            const ushort writeTime = 0xBF7D;
            const ushort writeDate = 0x3D99;

            var image = File.ReadAllBytes(filePath);
            WriteEntryMetadata(image, FindRootEntryOffset(image, "ATTR.TXT"), attributes, creationTenths,
                creationTime, creationDate, accessDate, writeTime, writeDate);
            File.WriteAllBytes(filePath, image);

            var reopened = new DiskImageWorker(filePath);
            await reopened.OpenAsync();

            // Act
            reopened.MoveEntry("ATTR.TXT", "DOCS");
            await reopened.SaveAsync(filePath);

            // Assert - the destination entry carries the exact metadata bytes the source had before the move.
            var saved = File.ReadAllBytes(filePath);
            var docsCluster = GetEntryFirstCluster(saved, FindRootEntryOffset(saved, "DOCS"));
            var movedOffset = FindEntryInDirectory(saved, GetClusterDataOffset(saved, docsCluster), "ATTR.TXT");

            Assert.Multiple(() =>
            {
                Assert.That(saved[movedOffset + 11], Is.EqualTo(attributes), "FAT attributes must survive a move");
                Assert.That(saved[movedOffset + 13], Is.EqualTo(creationTenths), "creation tenths must survive a move");
                Assert.That(BitConverter.ToUInt16(saved, movedOffset + 14), Is.EqualTo(creationTime));
                Assert.That(BitConverter.ToUInt16(saved, movedOffset + 16), Is.EqualTo(creationDate));
                Assert.That(BitConverter.ToUInt16(saved, movedOffset + 18), Is.EqualTo(accessDate));
                Assert.That(BitConverter.ToUInt16(saved, movedOffset + 22), Is.EqualTo(writeTime));
                Assert.That(BitConverter.ToUInt16(saved, movedOffset + 24), Is.EqualTo(writeDate));
                Assert.That(reopened.GetFileContent(@"DOCS\ATTR.TXT"), Is.EqualTo(content));
            });

            var finalReopen = new DiskImageWorker(filePath);
            await finalReopen.OpenAsync();
            Assert.That(finalReopen.GetFileContent(@"DOCS\ATTR.TXT"), Is.EqualTo(content));
        }

        private static void WriteEntryMetadata(byte[] image, int offset, byte attributes, byte creationTenths,
            ushort creationTime, ushort creationDate, ushort accessDate, ushort writeTime, ushort writeDate)
        {
            image[offset + 11] = attributes;
            image[offset + 13] = creationTenths;
            BitConverter.GetBytes(creationTime).CopyTo(image, offset + 14);
            BitConverter.GetBytes(creationDate).CopyTo(image, offset + 16);
            BitConverter.GetBytes(accessDate).CopyTo(image, offset + 18);
            BitConverter.GetBytes(writeTime).CopyTo(image, offset + 22);
            BitConverter.GetBytes(writeDate).CopyTo(image, offset + 24);
        }

        private static int FindRootEntryOffset(byte[] image, string name)
        {
            var bytesPerSector = BitConverter.ToUInt16(image, 11);
            var reservedSectors = BitConverter.ToUInt16(image, 14);
            var numFats = image[16];
            var sectorsPerFat = BitConverter.ToUInt16(image, 22);
            var rootEntries = BitConverter.ToUInt16(image, 17);
            var rootOffset = (reservedSectors + (numFats * sectorsPerFat)) * bytesPerSector;
            return FindEntryInDirectory(image, rootOffset, name, rootEntries);
        }

        private static int FindEntryInDirectory(byte[] image, int directoryOffset, string name, int maxEntries = int.MaxValue)
        {
            // FAT short names are stored as an 8-byte base plus a 3-byte extension, with no literal dot.
            var dot = name.IndexOf('.');
            var baseName = dot >= 0 ? name.Substring(0, dot) : name;
            var extension = dot >= 0 ? name.Substring(dot + 1) : string.Empty;
            var expected = baseName.PadRight(8, ' ').Substring(0, 8) + extension.PadRight(3, ' ').Substring(0, 3);

            for (var i = 0; i < maxEntries; i++)
            {
                var offset = directoryOffset + (i * 32);
                if (offset + 32 > image.Length || image[offset] == 0x00)
                    break;

                if (Encoding.ASCII.GetString(image, offset, 11) == expected)
                    return offset;
            }

            throw new InvalidOperationException($"Directory entry '{name}' was not found.");
        }

        private static uint GetEntryFirstCluster(byte[] image, int entryOffset)
        {
            var low = BitConverter.ToUInt16(image, entryOffset + 26);
            var high = BitConverter.ToUInt16(image, entryOffset + 20);
            return (uint)(low | (high << 16));
        }

        private static int GetClusterDataOffset(byte[] image, uint cluster)
        {
            var bytesPerSector = BitConverter.ToUInt16(image, 11);
            var sectorsPerCluster = image[13];
            var reservedSectors = BitConverter.ToUInt16(image, 14);
            var numFats = image[16];
            var sectorsPerFat = BitConverter.ToUInt16(image, 22);
            var rootEntries = BitConverter.ToUInt16(image, 17);
            var rootDirSectors = ((rootEntries * 32) + bytesPerSector - 1) / bytesPerSector;
            var dataStartSector = reservedSectors + (numFats * sectorsPerFat) + rootDirSectors;
            return (int)((dataStartSector + ((cluster - 2) * sectorsPerCluster)) * bytesPerSector);
        }

        private static List<uint> ReadFat12Chain(byte[] image, uint firstCluster)
        {
            var fatStart = BitConverter.ToUInt16(image, 14) * BitConverter.ToUInt16(image, 11);
            var clusters = new List<uint>();
            var cluster = firstCluster;

            while (cluster >= 2 && cluster < 0xFF8)
            {
                clusters.Add(cluster);
                cluster = ReadFat12Entry(image, fatStart, cluster);
            }

            return clusters;
        }

        private static uint ReadFat12Entry(byte[] image, int fatStart, uint cluster)
        {
            var entryOffset = fatStart + (int)(cluster * 3 / 2);
            var raw = (ushort)(image[entryOffset] | (image[entryOffset + 1] << 8));
            return cluster % 2 == 0 ? (uint)(raw & 0x0FFF) : (uint)(raw >> 4);
        }

        private static void TruncateFat12Chain(byte[] image, uint cluster)
        {
            var bytesPerSector = BitConverter.ToUInt16(image, 11);
            var reservedSectors = BitConverter.ToUInt16(image, 14);
            var numFats = image[16];
            var sectorsPerFat = BitConverter.ToUInt16(image, 22);

            for (var fat = 0; fat < numFats; fat++)
            {
                var fatStart = (reservedSectors + (fat * sectorsPerFat)) * bytesPerSector;
                var entryOffset = fatStart + (int)(cluster * 3 / 2);
                if (cluster % 2 == 0)
                {
                    image[entryOffset] = 0xFF;
                    image[entryOffset + 1] = (byte)((image[entryOffset + 1] & 0xF0) | 0x0F);
                }
                else
                {
                    image[entryOffset] = (byte)((image[entryOffset] & 0x0F) | 0xF0);
                    image[entryOffset + 1] = 0xFF;
                }
            }
        }
    }
}
