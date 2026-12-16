using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NetImage.Models;
using NetImage.Utils;

namespace NetImage.Workers
{
    public record FileEntry(string Path, long? Size, DateTime? Modified);
    public readonly record struct OperationProgress(long ProcessedBytes, long TotalBytes, string CurrentItem);

    public class DiskImageWorker
    {
        private byte[]? _imageData;
        private bool _isLoaded;
        private uint _partitionStartSector;
        private FatType? _fatType;
        private uint _nextFreeCluster = 2;

        public event EventHandler? LoadingStarted;
        public event EventHandler? LoadingCompleted;

        private enum ParseResult
        {
            Loaded,
            UnsupportedFat32,
            NotFormatted
        }

        public DiskImageWorker(string filePath)
        {
            FilePath = filePath;
            FilesAndFolders = new List<FileEntry>();
        }

        public string FilePath { get; set; }

        public string VolumeLabel { get; private set; } = string.Empty;

        public List<FileEntry> FilesAndFolders { get; private set; }
        public IReadOnlyList<MbrPartition> Partitions => _partitions;
        private readonly List<MbrPartition> _partitions = new();
        public uint BytesPerSector { get; private set; } = 512;

        public bool IsLoaded
        {
            get => _isLoaded;
        }

        public async Task OpenAsync()
        {
            if (_isLoaded)
            {
                return;
            }

            LoadingStarted?.Invoke(this, EventArgs.Empty);

            _imageData = await File.ReadAllBytesAsync(FilePath);
            var parseResult = ParseFatFilesystem();
            _isLoaded = parseResult == ParseResult.Loaded;

            LoadingCompleted?.Invoke(this, EventArgs.Empty);
        }

        public async Task SaveAsync(string imageName)
        {
            if (_imageData == null)
                throw new InvalidOperationException("No image data to save.");

            // Snapshot the in-memory image before yielding so a concurrent edit cannot produce a torn save.
            var snapshot = (byte[])_imageData.Clone();
            await AtomicImageWriter.WriteAsync(snapshot, imageName);
        }

        /// <summary>
        /// Runs a mutation as a single unit: all image bytes, derived metadata and the allocation hint are restored
        /// when any step fails. The parsed view is rebuilt exactly once, and <paramref name="validate"/> verifies the
        /// reparse result before the transaction commits.
        /// </summary>
        private void RunImageTransaction(Action operation, Func<ParseResult, bool> validate, Action<Exception>? onFailure = null)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before modifying.");

            var originalData = (byte[])_imageData.Clone();
            var originalPartitionStart = _partitionStartSector;
            var originalBytesPerSector = BytesPerSector;
            var originalFatType = _fatType;
            var originalVolumeLabel = VolumeLabel;
            var originalFiles = new List<FileEntry>(FilesAndFolders);
            var originalPartitions = new List<MbrPartition>(_partitions);
            var originalNextFreeCluster = _nextFreeCluster;
            var originalLoaded = _isLoaded;

            try
            {
                operation();
                var parseResult = ParseFatFilesystem();
                if (!validate(parseResult))
                    throw new InvalidOperationException("The operation produced an invalid FAT filesystem.");
            }
            catch (Exception ex) when (onFailure != null)
            {
                if (ex is OutOfMemoryException)
                    throw;

                RestoreImageState(originalData, originalPartitionStart, originalBytesPerSector, originalFatType,
                    originalVolumeLabel, originalFiles, originalPartitions, originalNextFreeCluster, originalLoaded);
                onFailure(ex);
                throw;
            }
            catch
            {
                RestoreImageState(originalData, originalPartitionStart, originalBytesPerSector, originalFatType,
                    originalVolumeLabel, originalFiles, originalPartitions, originalNextFreeCluster, originalLoaded);
                throw;
            }
        }

        /// <summary>
        /// Restores every image byte and all fields derived from them after a failed transactional mutation. The
        /// image reference itself is replaced (rather than copied in place) so any spans captured by the failed
        /// operation cannot observe the restored bytes.
        /// </summary>
        private void RestoreImageState(
            byte[] originalData,
            uint originalPartitionStart,
            uint originalBytesPerSector,
            FatType? originalFatType,
            string originalVolumeLabel,
            List<FileEntry> originalFiles,
            List<MbrPartition> originalPartitions,
            uint originalNextFreeCluster,
            bool originalLoaded)
        {
            _imageData = originalData;
            _partitionStartSector = originalPartitionStart;
            BytesPerSector = originalBytesPerSector;
            _fatType = originalFatType;
            VolumeLabel = originalVolumeLabel;
            FilesAndFolders.Clear();
            FilesAndFolders.AddRange(originalFiles);
            _partitions.Clear();
            _partitions.AddRange(originalPartitions);
            _nextFreeCluster = originalNextFreeCluster;
            _isLoaded = originalLoaded;
        }

        /// <summary>
        /// Runs a group of filesystem mutations as a single unit: all image bytes and the allocation hint are
        /// restored when any step fails, and the parsed view is rebuilt exactly once after a successful batch.
        /// </summary>
        private void RunImageBatch(Action operation, string operationName = "modifying")
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException($"Image must be opened before {operationName}.");

            RunImageTransaction(
                operation,
                result => result == ParseResult.Loaded
                    ? true
                    : throw new InvalidOperationException("The batch produced an invalid FAT filesystem."));
        }

        /// <summary>
        /// Normalizes a backslash-separated image path and removes entries already covered by an ancestor in the
        /// same batch (deleting/moving a parent also handles everything below it).
        /// </summary>
        private static List<string> PrepareBatchPaths(IEnumerable<string> paths)
        {
            ArgumentNullException.ThrowIfNull(paths);

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<string>();

            foreach (var path in paths)
            {
                if (path == null)
                    throw new ArgumentException("Paths cannot be null.", nameof(paths));

                var normalized = NormalizeImagePath(path);
                if (normalized.Length == 0)
                    throw new ArgumentException("Paths cannot be empty.", nameof(paths));

                if (seen.Add(normalized))
                    candidates.Add(normalized);
            }

            return candidates
                .Where(candidate => !candidates.Any(other => IsDescendantImagePath(candidate, other)))
                .ToList();
        }

        private static string NormalizeImagePath(string path)
            => path.Replace('/', '\\').Trim('\\');

        private static bool IsDescendantImagePath(string path, string ancestor)
            => path.StartsWith(ancestor + "\\", StringComparison.OrdinalIgnoreCase);

        private ParseResult ParseFatFilesystem()
        {
            FilesAndFolders.Clear();
            VolumeLabel = string.Empty;
            _fatType = null;
            _partitionStartSector = 0;
            BytesPerSector = 512;
            _partitions.Clear();

            // A boot sector is always at least 512 bytes. Anything shorter cannot be a FAT image and must never be
            // reported as loaded with empty metadata: callers would otherwise happily write into a truncated buffer.
            if (_imageData == null || _imageData.Length < 512)
                return ParseResult.NotFormatted;

            var bootSector = new ReadOnlySpan<byte>(_imageData, 0, 512);

            // MBR partition starts are LBA values in 512-byte host sectors. Keep the raw byte offset here and only
            // normalize _partitionStartSector to BPB sectors after the filesystem sector size is known, so every
            // later offset calculation uses one consistent unit.
            var partitionStartSectorRaw = CheckForPartitionTable(bootSector);
            var partitionByteOffset = (long)partitionStartSectorRaw * 512;

            if (partitionByteOffset + 512 > _imageData.Length)
            {
                System.Diagnostics.Debug.WriteLine($"Partition offset out of bounds: {partitionByteOffset} + 512 > {_imageData.Length}");
                return ParseResult.NotFormatted;
            }

            if (partitionStartSectorRaw > 0)
                bootSector = new ReadOnlySpan<byte>(_imageData, (int)partitionByteOffset, 512);

            if (!IsFatBootSector(bootSector))
            {
                System.Diagnostics.Debug.WriteLine($"FAT boot sector check failed at byte offset {partitionByteOffset}");
                return ParseResult.NotFormatted;
            }

            var bpb = ParseBpb(bootSector);
            BytesPerSector = bpb.BytesPerSector;
            _fatType = GetFatType(bpb);

            // FAT32 is unsupported but still recognizable from the boot sector alone; preserve the reported type for
            // callers without treating the image as loaded or reading a directory from it.
            if (_fatType == FatType.Fat32)
            {
                System.Diagnostics.Debug.WriteLine("FAT32 is not supported.");
                return ParseResult.UnsupportedFat32;
            }

            if (!TryValidateFatGeometry(bpb, partitionByteOffset))
            {
                System.Diagnostics.Debug.WriteLine("FAT geometry is invalid or the image is truncated.");
                _fatType = null;
                BytesPerSector = 512;
                _partitionStartSector = 0;
                return ParseResult.NotFormatted;
            }

            _partitionStartSector = (uint)(partitionByteOffset / bpb.BytesPerSector);

            System.Diagnostics.Debug.WriteLine($"FAT boot sector found at byte offset {partitionByteOffset} (partition sector {_partitionStartSector})");
            System.Diagnostics.Debug.WriteLine($"BPB: BytesPerSector={bpb.BytesPerSector}, SectorsPerCluster={bpb.SectorsPerCluster}, ReservedSectors={bpb.ReservedSectors}, NumFats={bpb.NumFats}, RootDirEntries={bpb.RootDirEntries}, TotalSectors16={bpb.TotalSectors16}, TotalSectors32={bpb.TotalSectors32}, SectorsPerFat16={bpb.SectorsPerFat16}, SectorsPerFat={bpb.SectorsPerFat}");

            var rootDirectory = GetRootDirectory(bpb);

            System.Diagnostics.Debug.WriteLine($"Root directory: startSector={rootDirectory.StartSector}, sizeSectors={rootDirectory.NumSectors}, entries={bpb.RootDirEntries}");

            ExtractVolumeLabel(rootDirectory.StartSector, rootDirectory.NumSectors, bpb);

            if (string.IsNullOrWhiteSpace(VolumeLabel))
                VolumeLabel = System.IO.Path.GetFileNameWithoutExtension(FilePath);

            if (!ReadDirectoryEntries(rootDirectory, string.Empty, bpb))
            {
                // A cyclic or excessively deep directory tree is not a usable filesystem. Reset every parsed field so
                // callers never see a half-loaded worker with entries from the partially traversed tree.
                FilesAndFolders.Clear();
                VolumeLabel = string.Empty;
                _fatType = null;
                BytesPerSector = 512;
                _partitionStartSector = 0;
                _partitions.Clear();
                return ParseResult.NotFormatted;
            }

            return ParseResult.Loaded;
        }

        /// <summary>
        /// Rejects boot sectors whose declared geometry cannot fit in the image or does not describe a usable
        /// FAT12/FAT16 volume. This keeps truncated images from being parsed into empty, apparently valid filesystems.
        /// </summary>
        private bool TryValidateFatGeometry(Bpb bpb, long partitionByteOffset)
        {
            if (!IsValidBytesPerSector(bpb.BytesPerSector) || !IsValidSectorsPerCluster(bpb.SectorsPerCluster))
                return false;

            if (bpb.ReservedSectors == 0 || bpb.NumFats == 0 || bpb.NumFats > 4 || bpb.SectorsPerFat == 0 ||
                bpb.RootDirEntries == 0)
                return false;

            // MBR starts are always 512-byte LBAs. Do not truncate the division into BPB sectors: if the LBA is not
            // aligned to the filesystem's sector size, the geometry is unsupported and must be rejected outright.
            if (partitionByteOffset < 0 || partitionByteOffset % bpb.BytesPerSector != 0 ||
                partitionByteOffset >= _imageData!.Length)
                return false;

            var totalSectors = (ulong)GetTotalSectors(bpb);
            if (totalSectors == 0)
                return false;

            var availableSectors = (ulong)(_imageData.Length - partitionByteOffset) / bpb.BytesPerSector;
            if (totalSectors > availableSectors)
                return false;

            var rootDirSectors = GetRootDirSizeSectors(bpb);
            if (rootDirSectors == 0)
                return false;

            var overhead = (ulong)bpb.ReservedSectors + ((ulong)bpb.NumFats * bpb.SectorsPerFat) + rootDirSectors;
            if (overhead >= totalSectors)
                return false;

            var clusterCount = (totalSectors - overhead) / bpb.SectorsPerCluster;
            if (clusterCount == 0 || clusterCount != bpb.ClusterCount)
                return false;

            var entries = clusterCount + 2; // clusters 0 and 1 are reserved
            var requiredFatBytes = IsFat12(bpb) ? ((entries * 3) + 1) / 2 : entries * 2;
            var fatBytes = (ulong)bpb.SectorsPerFat * bpb.BytesPerSector;

            return requiredFatBytes <= fatBytes;
        }

        /// <summary>
        /// Checks if the boot sector is an MBR partition table and returns the offset of the first FAT partition.
        /// Returns 0 if no partition table is found (image is a raw filesystem).
        /// </summary>
        private uint CheckForPartitionTable(ReadOnlySpan<byte> sector)
        {
            if (sector.Length < 512)
                return 0;

            // MBR signature at end
            if (sector[510] != 0x55 || sector[511] != 0xAA)
            {
                System.Diagnostics.Debug.WriteLine($"MBR signature check failed: {sector[510]:X2} {sector[511]:X2}");
                return 0;
            }

            System.Diagnostics.Debug.WriteLine("MBR signature found, checking partition table...");

            // Check if this looks like a FAT BPB (boot sector) rather than MBR
            // FAT boot sectors have a jump instruction at offset 0 (0xEB) followed by BPB fields
            // MBR has boot code at the start, and partition table at offset 446
            //
            // Key difference: FAT BPB has bytes/sector at offset 11 that is a power of 2 (512, 1024, etc.)
            // and sectors/cluster at offset 13 (1, 2, 4, 8, 16, 32, 64)
            // MBR doesn't have these meaningful values
            var bytesPerSector = BitConverter.ToUInt16(sector.Slice(11, 2));
            var sectorsPerCluster = sector[13];
            var reservedSectors = BitConverter.ToUInt16(sector.Slice(14, 2));

            System.Diagnostics.Debug.WriteLine($"BPB check: jump={sector[0]:X2}, bytesPerSector={bytesPerSector}, sectorsPerCluster={sectorsPerCluster}, reservedSectors={reservedSectors}");

            // Check if this looks like a valid FAT BPB
            // Must start with 0xEB (jump instruction) AND have valid BPB values AND have OEM ID
            bool hasFatJump = sector[0] == 0xEB;
            bool hasValidBytesPerSector = (bytesPerSector == 512 || bytesPerSector == 1024 || bytesPerSector == 2048 || bytesPerSector == 4096);
            bool hasValidSectorsPerCluster = (sectorsPerCluster == 1 || sectorsPerCluster == 2 || sectorsPerCluster == 4 ||
                                              sectorsPerCluster == 8 || sectorsPerCluster == 16 || sectorsPerCluster == 32 || sectorsPerCluster == 64);

            // FAT boot sectors have OEM ID at offset 3-10 (e.g., "MSDOS5.0", "FAT16   ", "MSWIN4.1")
            // MBR boot code doesn't have printable ASCII there - it's random machine code
            bool hasFatOemId = true;
            for (int i = 3; i < Math.Min(11, sector.Length); i++)
            {
                byte b = sector[i];
                // OEM ID should be printable ASCII or space (0x20-0x7E)
                if (b != 0x20 && (b < 0x20 || b > 0x7E))
                {
                    hasFatOemId = false;
                    break;
                }
            }

            bool looksLikeFatBpb = hasFatJump && hasValidBytesPerSector && hasValidSectorsPerCluster && hasFatOemId;

            if (looksLikeFatBpb)
            {
                System.Diagnostics.Debug.WriteLine("Looks like raw FAT BPB, not MBR");
                // This looks like a raw FAT filesystem, not an MBR
                return 0;
            }

            System.Diagnostics.Debug.WriteLine("Not a FAT BPB, checking partition table...");

            uint firstFatPartitionStart = 0;

            // Check partition table at offset 446
            // Look for any partition with a FAT type
            for (int i = 0; i < 4; i++)
            {
                var offset = 446 + (i * 16);
                var bootIndicator = sector[offset];
                var partitionType = sector[offset + 4];
                var startSector = BitConverter.ToUInt32(sector.Slice(offset + 8, 4));
                var sectorCount = BitConverter.ToUInt32(sector.Slice(offset + 12, 4));

                // Debug: print raw bytes of partition entry
                var entryBytes = string.Join(" ", sector.Slice(offset, 16).ToArray().Select(b => b.ToString("X2")));
                System.Diagnostics.Debug.WriteLine($"Partition {i}: boot={bootIndicator:X2}, type={partitionType:X2}, start={startSector}, count={sectorCount}, raw=[{entryBytes}]");

                if (partitionType != 0x00)
                {
                    _partitions.Add(new MbrPartition(i, bootIndicator == 0x80, partitionType, startSector, sectorCount));
                }

                // FAT partition types: 0x01, 0x04, 0x06 (FAT12/16), 0x0B, 0x0C (FAT32), 0x0E, 0x0F (large FAT12/16), 0x14, 0x16
                if (firstFatPartitionStart == 0 && (partitionType == 0x01 || partitionType == 0x04 || partitionType == 0x06 ||
                    partitionType == 0x0B || partitionType == 0x0C || partitionType == 0x0E ||
                    partitionType == 0x0F || partitionType == 0x14 || partitionType == 0x16))
                {
                    System.Diagnostics.Debug.WriteLine($"Found FAT partition type {partitionType:X2} at sector {startSector}");
                    // Found a FAT partition, remember its start sector
                    firstFatPartitionStart = startSector;
                }
            }

            if (firstFatPartitionStart == 0)
                System.Diagnostics.Debug.WriteLine("No FAT partition found");
                
            return firstFatPartitionStart;
        }

        private void ExtractVolumeLabel(uint startSector, int numSectors, Bpb bpb)
        {
            var imageData = _imageData!;
            var entryCount = numSectors * (int)bpb.BytesPerSector / 32;

            for (int i = 0; i < entryCount; i++)
            {
                var offset = (int)(startSector * bpb.BytesPerSector) + (i * 32);

                if (offset + 32 > imageData.Length)
                    break;

                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];

                if (firstByte == 0x00 || firstByte == 0xE5)
                    continue;

                // Skip LFN entries - they are not volume labels despite having bit 3 set
                if (IsLfNEntry(entry))
                    continue;

                const byte ATTR_VOLUME_LABEL = 0x08;
                if ((entry[11] & ATTR_VOLUME_LABEL) != 0)
                {
                    var labelBytes = entry.Slice(0, 11).ToArray();
                    var namePart = System.Text.Encoding.ASCII.GetString(labelBytes).TrimEnd();
                    if (!string.IsNullOrWhiteSpace(namePart))
                    {
                        VolumeLabel = namePart;
                        return;
                    }
                }
            }
        }

        private static bool IsValidBytesPerSector(uint bytesPerSector)
            => bytesPerSector is 512 or 1024 or 2048 or 4096;

        private static bool IsValidSectorsPerCluster(byte sectorsPerCluster)
            => sectorsPerCluster is 1 or 2 or 4 or 8 or 16 or 32 or 64;

        private bool IsFatBootSector(ReadOnlySpan<byte> sector)
        {
            if (sector.Length < 512)
                return false;

            // Check MBR signature
            if (sector[510] != 0x55 || sector[511] != 0xAA)
                return false;

            // Validate BPB fields to ensure this is actually a FAT boot sector
            // and not just random data with 0x55AA at the end
            var bytesPerSector = BitConverter.ToUInt16(sector.Slice(11, 2));
            var sectorsPerCluster = sector[13];
            var reservedSectors = BitConverter.ToUInt16(sector.Slice(14, 2));

            if (!IsValidBytesPerSector(bytesPerSector) || !IsValidSectorsPerCluster(sectorsPerCluster))
                return false;

            // reservedSectors should be reasonable (typically 1-32 for FAT12/16, up to 128 for FAT32)
            if (reservedSectors == 0 || reservedSectors > 256)
                return false;

            return true;
        }

        private FatType GetFatType(Bpb bpb)
        {
            if (bpb.ClusterCount < 4085)
                return FatType.Fat12;

            if (bpb.ClusterCount < 65525)
                return FatType.Fat16;

            return FatType.Fat32;
        }

        private bool IsFat12(Bpb bpb) => GetFatType(bpb) == FatType.Fat12;

        private bool IsEndOfChain(uint clusterValue, Bpb bpb)
        {
            return GetFatType(bpb) switch
            {
                FatType.Fat12 => clusterValue >= 0x0FF8,
                FatType.Fat16 => clusterValue >= 0xFFF8,
                _ => clusterValue >= 0x0FFFFFF8
            };
        }

        private uint GetEndOfChainMarker(Bpb bpb)
        {
            return GetFatType(bpb) switch
            {
                FatType.Fat12 => 0x0FFF,
                FatType.Fat16 => 0xFFFF,
                _ => 0x0FFFFFFF
            };
        }

        private bool IsDataCluster(uint cluster, Bpb bpb)
            => cluster >= 2 && cluster < bpb.ClusterCount + 2;

        private uint GetTotalSectors(Bpb bpb)
            => bpb.TotalSectors16 != 0 ? bpb.TotalSectors16 : bpb.TotalSectors32;

        private uint GetRootDirSizeSectors(Bpb bpb)
            => bpb.BytesPerSector == 0 ? 0 : ((bpb.RootDirEntries * 32) + (bpb.BytesPerSector - 1)) / bpb.BytesPerSector;

        private uint GetRootDirStartSector(Bpb bpb)
            => _partitionStartSector + bpb.ReservedSectors + (bpb.NumFats * bpb.SectorsPerFat);

        private uint GetDataStartSector(Bpb bpb)
            => GetRootDirStartSector(bpb) + GetRootDirSizeSectors(bpb);

        private DirectoryLocation GetRootDirectory(Bpb bpb)
            => new(GetRootDirStartSector(bpb), (int)GetRootDirSizeSectors(bpb), 0);

        private DirectoryLocation GetSubdirectoryLocation(uint firstCluster, Bpb bpb)
            => new(ClusterToSector(firstCluster, bpb), bpb.SectorsPerCluster, firstCluster);

        private Bpb ParseBpb(ReadOnlySpan<byte> bootSector)
        {
            var bpb = new Bpb
            {
                BytesPerSector = BitConverter.ToUInt16(bootSector.Slice(11, 2)),
                SectorsPerCluster = bootSector[13],
                ReservedSectors = BitConverter.ToUInt16(bootSector.Slice(14, 2)),
                NumFats = bootSector[16],
                RootDirEntries = BitConverter.ToUInt16(bootSector.Slice(17, 2)),
                TotalSectors16 = BitConverter.ToUInt16(bootSector.Slice(19, 2)),
                MediaDescriptor = bootSector[21],
                SectorsPerFat16 = BitConverter.ToUInt16(bootSector.Slice(22, 2)),
                SectorsPerTrack = BitConverter.ToUInt16(bootSector.Slice(24, 2)),
                HeadsPerCylinder = BitConverter.ToUInt16(bootSector.Slice(26, 2)),
                HiddenSectors = BitConverter.ToUInt32(bootSector.Slice(28, 4)),
                TotalSectors32 = BitConverter.ToUInt32(bootSector.Slice(32, 4))
            };

            bpb.SectorsPerFat = bpb.SectorsPerFat16 != 0
                ? bpb.SectorsPerFat16
                : BitConverter.ToUInt32(bootSector.Slice(36, 4));

            var totalSectors = GetTotalSectors(bpb);
            var rootDirSizeSectors = GetRootDirSizeSectors(bpb);
            var dataAreaStart = bpb.ReservedSectors + (bpb.NumFats * bpb.SectorsPerFat) + rootDirSizeSectors;
            var dataSectors = totalSectors > dataAreaStart ? totalSectors - dataAreaStart : 0;
            bpb.ClusterCount = bpb.SectorsPerCluster == 0 ? 0 : dataSectors / bpb.SectorsPerCluster;

            return bpb;
        }

        private uint GetRequiredClusterCount(int fileSize, Bpb bpb)
        {
            if (fileSize <= 0)
                return 0;

            var clusterSize = (long)bpb.BytesPerSector * bpb.SectorsPerCluster;
            return (uint)(((long)fileSize + clusterSize - 1) / clusterSize);
        }

        private List<uint> FindFreeClusters(uint clustersNeeded, Bpb bpb)
        {
            var freeClusters = new List<uint>((int)clustersNeeded);
            if (clustersNeeded == 0)
                return freeClusters;

            var clusterLimit = bpb.ClusterCount + 2;
            var startCluster = _nextFreeCluster >= 2 && _nextFreeCluster < clusterLimit
                ? _nextFreeCluster
                : 2;

            for (uint checkedCount = 0, cluster = startCluster; checkedCount < bpb.ClusterCount; checkedCount++, cluster++)
            {
                if (cluster >= clusterLimit)
                    cluster = 2;

                if (GetFatEntry(cluster, bpb) != 0)
                    continue;

                freeClusters.Add(cluster);
                if (freeClusters.Count == clustersNeeded)
                {
                    _nextFreeCluster = cluster + 1 < clusterLimit ? cluster + 1 : 2;
                    break;
                }
            }

            return freeClusters;
        }

        private void LinkClusterChain(IReadOnlyList<uint> clusters, Bpb bpb)
        {
            if (clusters.Count == 0)
                return;

            for (int i = 0; i < clusters.Count - 1; i++)
            {
                SetFatEntry(clusters[i], clusters[i + 1], bpb);
            }

            SetFatEntry(clusters[^1], GetEndOfChainMarker(bpb), bpb);
        }

        private void FreeClusters(IEnumerable<uint> clusters, Bpb bpb)
        {
            foreach (var cluster in clusters)
            {
                SetFatEntry(cluster, 0, bpb);
                _nextFreeCluster = Math.Min(_nextFreeCluster, cluster);
            }
        }

        private void UpdateDirectoryEntry(int offset, uint fileSize, uint firstCluster)
        {
            var imageData = _imageData!;
            var sizeBytes = BitConverter.GetBytes(fileSize);
            for (int i = 0; i < 4; i++)
                imageData[offset + 28 + i] = sizeBytes[i];

            var clusterBytes = BitConverter.GetBytes((ushort)firstCluster);
            imageData[offset + 26] = clusterBytes[0];
            imageData[offset + 27] = clusterBytes[1];

            var now = DateTime.Now;
            ushort fatTime = (ushort)((now.Hour << 11) | (now.Minute << 5) | (now.Second / 2));
            ushort fatDate = (ushort)(((Math.Max(1980, now.Year) - 1980) << 9) | (now.Month << 5) | now.Day);

            var timeBytes = BitConverter.GetBytes(fatTime);
            imageData[offset + 22] = timeBytes[0];
            imageData[offset + 23] = timeBytes[1];

            var dateBytes = BitConverter.GetBytes(fatDate);
            imageData[offset + 24] = dateBytes[0];
            imageData[offset + 25] = dateBytes[1];
        }

        private void ClearCluster(uint cluster, Bpb bpb)
        {
            var startSector = ClusterToSector(cluster, bpb);
            var clusterOffset = (int)(startSector * bpb.BytesPerSector);
            var clusterSize = (int)(bpb.BytesPerSector * bpb.SectorsPerCluster);
            if (clusterOffset + clusterSize > _imageData!.Length)
                throw new InvalidOperationException("Cluster points outside the image bounds.");

            Array.Clear(_imageData, clusterOffset, clusterSize);
        }

        private uint ExpandDirectory(DirectoryLocation directory, Bpb bpb)
        {
            if (!IsDataCluster(directory.FirstCluster, bpb))
                throw new InvalidOperationException("No free directory entries available.");

            uint lastCluster = 0;
            foreach (var cluster in EnumerateClusterChain(directory.FirstCluster, bpb))
            {
                lastCluster = cluster;
            }

            if (lastCluster == 0)
                throw new InvalidOperationException("No free directory entries available.");

            var freeClusters = FindFreeClusters(1, bpb);
            if (freeClusters.Count == 0)
                throw new InvalidOperationException("No free directory entries available.");

            var newCluster = freeClusters[0];
            ClearCluster(newCluster, bpb);
            SetFatEntry(newCluster, GetEndOfChainMarker(bpb), bpb);

            try
            {
                SetFatEntry(lastCluster, newCluster, bpb);
            }
            catch
            {
                SetFatEntry(newCluster, 0, bpb);
                throw;
            }

            return newCluster;
        }

        private IEnumerable<uint> EnumerateClusterChain(uint firstCluster, Bpb bpb)
        {
            if (!IsDataCluster(firstCluster, bpb))
                yield break;

            var currentCluster = firstCluster;
            var visited = new HashSet<uint>();

            while (IsDataCluster(currentCluster, bpb))
            {
                if (!visited.Add(currentCluster))
                {
                    System.Diagnostics.Debug.WriteLine($"Cycle detected at cluster {currentCluster}");
                    yield break;
                }

                yield return currentCluster;

                var nextCluster = GetNextCluster(currentCluster, bpb);
                if (nextCluster == 0 || IsEndOfChain(nextCluster, bpb))
                    yield break;

                currentCluster = nextCluster;
            }
        }

        private IEnumerable<int> EnumerateDirectoryEntryOffsets(DirectoryLocation directory, Bpb bpb)
        {
            if (directory.FirstCluster == 0)
            {
                foreach (var offset in EnumerateDirectoryEntryOffsets(directory.StartSector, directory.NumSectors, bpb))
                    yield return offset;

                yield break;
            }

            foreach (var cluster in EnumerateClusterChain(directory.FirstCluster, bpb))
            {
                var startSector = ClusterToSector(cluster, bpb);
                foreach (var offset in EnumerateDirectoryEntryOffsets(startSector, bpb.SectorsPerCluster, bpb))
                    yield return offset;
            }
        }

        private IEnumerable<int> EnumerateDirectoryEntryOffsets(uint startSector, int numSectors, Bpb bpb)
        {
            var imageData = _imageData!;
            var entryCount = numSectors * (int)bpb.BytesPerSector / 32;

            for (int i = 0; i < entryCount; i++)
            {
                var offset = (int)(startSector * bpb.BytesPerSector) + (i * 32);

                if (offset + 32 > imageData.Length)
                    yield break;

                yield return offset;
            }
        }

        /// <summary>
        /// Number of 32-byte entries in one addressable block of a directory: the whole fixed root directory area,
        /// or a single cluster for a directory that lives in a cluster chain.
        /// </summary>
        private static int GetDirectoryEntriesPerBlock(DirectoryLocation directory, Bpb bpb)
            => directory.FirstCluster == 0
                ? directory.NumSectors * (int)bpb.BytesPerSector / 32
                : (int)(bpb.BytesPerSector * bpb.SectorsPerCluster) / 32;

        /// <summary>
        /// Resolves an entry index inside a directory to its real byte offset. Clustered directories are walked
        /// through their actual cluster chain, so entries that continue in the next chain cluster are addressed by
        /// that cluster's own start instead of by extending the previous cluster's byte range.
        /// Returns -1 when the index falls outside the directory.
        /// </summary>
        private int GetDirectoryEntryOffset(DirectoryLocation directory, int entryIndex, Bpb bpb)
        {
            var entriesPerBlock = GetDirectoryEntriesPerBlock(directory, bpb);
            if (entryIndex < 0 || entriesPerBlock <= 0)
                return -1;

            if (directory.FirstCluster == 0)
            {
                if (entryIndex >= entriesPerBlock)
                    return -1;

                var rootOffset = (int)(directory.StartSector * bpb.BytesPerSector) + (entryIndex * 32);
                return rootOffset + 32 <= _imageData!.Length ? rootOffset : -1;
            }

            var clusterIndex = entryIndex / entriesPerBlock;
            var entryWithinCluster = entryIndex % entriesPerBlock;
            var currentClusterIndex = 0;

            foreach (var cluster in EnumerateClusterChain(directory.FirstCluster, bpb))
            {
                if (currentClusterIndex++ != clusterIndex)
                    continue;

                var offset = (int)(ClusterToSector(cluster, bpb) * bpb.BytesPerSector) + (entryWithinCluster * 32);
                return offset + 32 <= _imageData!.Length ? offset : -1;
            }

            return -1;
        }

        /// <summary>
        /// Maps a physical directory-entry offset back to its index inside the directory, so neighbouring entries
        /// can be resolved through the cluster chain instead of by simple byte arithmetic.
        /// Returns -1 when the offset does not belong to the directory.
        /// </summary>
        private int GetDirectoryEntryIndex(DirectoryLocation directory, int offset, Bpb bpb)
        {
            var imageData = _imageData!;
            var entriesPerBlock = GetDirectoryEntriesPerBlock(directory, bpb);
            if (entriesPerBlock <= 0)
                return -1;

            if (directory.FirstCluster == 0)
            {
                var rootStart = (int)(directory.StartSector * bpb.BytesPerSector);
                if (offset < rootStart || offset >= rootStart + (entriesPerBlock * 32))
                    return -1;

                return (offset - rootStart) / 32;
            }

            var clusterSize = entriesPerBlock * 32;
            var clusterIndex = 0;

            foreach (var cluster in EnumerateClusterChain(directory.FirstCluster, bpb))
            {
                var clusterStart = (int)(ClusterToSector(cluster, bpb) * bpb.BytesPerSector);

                if (offset >= clusterStart && offset < clusterStart + clusterSize && offset + 32 <= imageData.Length)
                    return (clusterIndex * entriesPerBlock) + ((offset - clusterStart) / 32);

                clusterIndex++;
            }

            return -1;
        }

        /// <summary>
        /// Creates a one-shot directory index for a clustered directory scan. Fixed root directories stay on the
        /// arithmetic path and do not need an index. Nothing is cached between scans, so later writes cannot go stale.
        /// </summary>
        private DirectoryEntryIndex? CreateDirectoryEntryIndex(DirectoryLocation directory, Bpb bpb)
            => directory.FirstCluster == 0
                ? null
                : new DirectoryEntryIndex(EnumerateDirectoryEntryOffsets(directory, bpb));

        private bool TryResolveDirectory(string path, Bpb bpb, out DirectoryLocation directory)
        {
            directory = GetRootDirectory(bpb);

            if (string.IsNullOrEmpty(path))
                return true;

            foreach (var part in path.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                // Paths supplied by callers (and paths synthesized from crafted LFN entries) are image-relative.
                // Refuse traversal/rooted components instead of letting them select a different directory chain.
                if (part is "." or ".." || part.IndexOfAny(new[] { '/', ':' }) >= 0 ||
                    !string.IsNullOrEmpty(System.IO.Path.GetPathRoot(part)))
                    return false;

                var dirCluster = FindDirectoryCluster(directory, part, bpb);
                if (dirCluster == 0)
                    return false;

                directory = GetSubdirectoryLocation(dirCluster, bpb);
            }

            return true;
        }

        /// <summary>Maximum nested directory depth accepted from an image, including the root.</summary>
        private const int MaxDirectoryDepth = 64;

        /// <summary>
        /// Reads one directory and its descendants. <paramref name="visitedClusters"/> is shared across the whole walk
        /// so a cluster reachable twice (the usual symptom of a crafted cycle) is rejected instead of recursed into.
        /// </summary>
        private bool ReadDirectoryEntries(DirectoryLocation directory, string parentPath, Bpb bpb,
            HashSet<uint>? visitedClusters = null, int depth = 0)
        {
            if (depth >= MaxDirectoryDepth)
                return false;

            visitedClusters ??= new HashSet<uint>();
            if (directory.FirstCluster != 0 && !visitedClusters.Add(directory.FirstCluster))
                return false;

            var imageData = _imageData!;
            var directoryIndex = CreateDirectoryEntryIndex(directory, bpb);

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];

                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte))
                    continue;

                // Skip LFN entries - they're processed when we hit the short name entry
                if (IsLfNEntry(entry))
                {
                    continue;
                }

                const byte ATTR_VOLUME_LABEL = 0x08;
                if ((entry[11] & ATTR_VOLUME_LABEL) != 0)
                    continue;

                // Try to read LFN first, fall back to short name if no LFN
                var shortName = DecodeEntryName(entry);
                var longName = ReadLongFileName(directory, offset, bpb, directoryIndex);
                var name = longName ?? shortName;

                if (name == "." || name == "..")
                    continue;

                var fullPath = string.IsNullOrEmpty(parentPath) ? name : $"{parentPath}\\{name}";
                var isDir = IsDirectoryEntry(entry);
                var fileSize = isDir ? (long?)null : (long)BitConverter.ToUInt32(entry.Slice(28, 4));
                var modified = ParseFatDateTime(BitConverter.ToUInt16(entry.Slice(24, 2)), BitConverter.ToUInt16(entry.Slice(22, 2)));
                FilesAndFolders.Add(new FileEntry(fullPath, fileSize, modified));

                if (isDir)
                {
                    var firstCluster = GetFirstCluster(entry);
                    if (IsDataCluster(firstCluster, bpb) &&
                        !ReadDirectoryEntries(GetSubdirectoryLocation(firstCluster, bpb), fullPath, bpb,
                            visitedClusters, depth + 1))
                        return false;
                }
            }

            return true;
        }

        private string DecodeEntryName(ReadOnlySpan<byte> entry)
            => FatNameCodec.DecodeEntryName(entry);

        private DateTime? ParseFatDateTime(ushort date, ushort time)
        {
            if (date == 0 && time == 0) return null;
            try
            {
                int year = 1980 + (date >> 9);
                int month = (date >> 5) & 0x0F;
                int day = date & 0x1F;
                int hour = time >> 11;
                int minute = (time >> 5) & 0x3F;
                int second = (time & 0x1F) * 2;

                if (month == 0 || day == 0) return null;

                return new DateTime(year, month, day, hour, minute, second);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsDeletedEntry(byte firstByte)
            => firstByte == 0xE5;

        /// <summary>Checks whether an entry has the VFAT long-name attribute combination.</summary>
        private static bool IsLfNEntry(ReadOnlySpan<byte> entry)
            => FatNameCodec.IsLongNameEntry(entry);

        /// <summary>
        /// Reads the LFN entries preceding a short name entry and combines them into a full name.
        /// Valid VFAT entries appear as N|LAST, N-1, ..., 1, then the short name entry. The preceding entries are
        /// located through the directory's cluster chain, so a chain that continues in a non-adjacent cluster works too.
        /// </summary>
        private string? ReadLongFileName(DirectoryLocation directory, int shortNameOffset, Bpb bpb, DirectoryEntryIndex? directoryIndex)
        {
            var imageData = _imageData!;
            var shortNameEntry = new ReadOnlySpan<byte>(imageData, shortNameOffset, 32);

            // Get expected checksum from the short name entry
            var expectedChecksum = FatNameCodec.CalculateChecksum(shortNameEntry);

            // Check if there are any LFN entries in front of the short name entry
            var lfnOffsets = GetLfNEntryOffsets(directory, shortNameOffset, bpb, directoryIndex);
            if (lfnOffsets.Count == 0)
            {
                return null; // No LFN
            }

            // Entries are laid out in directory order as N|LAST, N-1, ..., 1 right before the short name entry, while
            // sequence numbers count outwards from the short name entry, so the parts are joined from the closest one.
            var lfnParts = new List<string>(lfnOffsets.Count);

            for (int i = lfnOffsets.Count - 1; i >= 0; i--)
            {
                var entry = new ReadOnlySpan<byte>(imageData, lfnOffsets[i], 32);
                var firstByte = entry[0];

                if (FatNameCodec.GetLongNameSequenceNumber(firstByte) != lfnOffsets.Count - i)
                    return null;

                if (FatNameCodec.IsLastLongNameEntry(firstByte) != (i == 0))
                    return null;

                if (entry[13] != expectedChecksum)
                    return null;

                lfnParts.Add(FatNameCodec.DecodeLongNameEntry(entry));
            }

            // Combine all parts
            var fullLfN = string.Join("", lfnParts);

            return string.IsNullOrEmpty(fullLfN) ? null : fullLfN;
        }

        /// <summary>
        /// Collects the offsets of the LFN entries that belong to a short name entry. Fixed root directories use
        /// contiguous 32-byte arithmetic; clustered directories reuse the index built for the caller's directory
        /// scan instead of rebuilding it for every entry. Offsets are returned in directory order (first LFN first).
        /// </summary>
        private List<int> GetLfNEntryOffsets(DirectoryLocation directory, int shortNameOffset, Bpb bpb, DirectoryEntryIndex? directoryIndex)
        {
            var imageData = _imageData!;
            var offsets = new List<int>();

            DirectoryEntryIndex? index = null;
            int shortNameIndex = -1;
            var rootStart = 0;
            var rootLimit = 0;
            int offset;

            if (directory.FirstCluster == 0)
            {
                rootStart = (int)(directory.StartSector * bpb.BytesPerSector);
                rootLimit = Math.Min(rootStart + (GetDirectoryEntriesPerBlock(directory, bpb) * 32), imageData.Length);
                if (shortNameOffset < rootStart || shortNameOffset + 32 > rootLimit)
                    offset = -1;
                else
                    offset = shortNameOffset - 32;
            }
            else
            {
                // Fallback keeps direct callers correct; normal directory scans pass their own one-shot index.
                index = directoryIndex ?? new DirectoryEntryIndex(EnumerateDirectoryEntryOffsets(directory, bpb));
                shortNameIndex = index.GetIndex(shortNameOffset);
                offset = index.GetOffset(shortNameIndex - 1);
            }

            while (offset >= 0)
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];

                if (firstByte == 0x00 || firstByte == 0xE5 || !IsLfNEntry(entry))
                    break;

                offsets.Insert(0, offset);

                if (index == null)
                {
                    offset -= 32;
                    if (offset < rootStart || offset + 32 > rootLimit)
                        offset = -1;
                }
                else
                {
                    shortNameIndex--;
                    offset = index.GetOffset(shortNameIndex - 1);
                }
            }

            return offsets;
        }

        /// <summary>Computes the long-name entries required after comparing the name with its final short alias.</summary>
        private static int GetRequiredLfnEntryCount(string fileName, string shortName)
            => FatNameCodec.GetRequiredLongNameEntryCount(fileName, shortName);

        /// <summary>Returns the exact 11 short-entry bytes for a padded 8.3 alias.</summary>
        private static byte[] EncodeShortNameBytes(string shortName)
            => FatNameCodec.EncodeShortNameBytes(shortName);

        /// <summary>
        /// Produces a unique 8.3 short name for <paramref name="fileName"/> that does not collide with any name in
        /// <paramref name="takenShortNames"/> (the dotted display form). The full truncation is used when it is still
        /// free; otherwise a deterministic, bounded "~1", "~2", ... tail is appended until the alias is unique.
        /// </summary>
        private static string GenerateUniqueShortName(string fileName, ISet<string> takenShortNames)
            => FatNameCodec.GenerateUniqueShortName(fileName, takenShortNames);

        /// <summary>
        /// Collects the dotted short (8.3) names of every live, non-special entry in a directory. Deleted entries,
        /// LFN fragments, volume labels and the "."/".." entries are ignored, mirroring the readers.
        /// </summary>
        private HashSet<string> CollectShortNames(DirectoryLocation directory, Bpb bpb)
        {
            var imageData = _imageData!;
            var shortNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];
                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte) || IsLfNEntry(entry))
                    continue;

                const byte ATTR_VOLUME_LABEL = 0x08;
                if ((entry[11] & ATTR_VOLUME_LABEL) != 0)
                    continue;

                var shortName = DecodeEntryName(entry);
                if (shortName == "." || shortName == "..")
                    continue;

                shortNames.Add(shortName);
            }

            return shortNames;
        }

        /// <summary>
        /// Rejects a new or renamed entry whose name would collide with an existing entry in the directory, compared
        /// case-insensitively against both the readable name (long name when present, otherwise the short 8.3 name)
        /// and the short 8.3 alias itself, so two entries never become indistinguishable to this reader or external
        /// FAT tools. <paramref name="ignoreName"/> lets a rename skip the entry it is currently renaming.
        /// </summary>
        private void ThrowIfNameCollision(DirectoryLocation directory, string name, Bpb bpb, string? ignoreName = null)
        {
            var imageData = _imageData!;
            var directoryIndex = CreateDirectoryEntryIndex(directory, bpb);

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];
                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte) || IsLfNEntry(entry))
                    continue;

                const byte ATTR_VOLUME_LABEL = 0x08;
                if ((entry[11] & ATTR_VOLUME_LABEL) != 0)
                    continue;

                var shortName = DecodeEntryName(entry);
                if (shortName == "." || shortName == "..")
                    continue;

                var longName = ReadLongFileName(directory, offset, bpb, directoryIndex);
                var existingName = longName ?? shortName;

                // The entry being renamed is never a collision with itself.
                if (ignoreName != null &&
                    (existingName.Equals(ignoreName, StringComparison.OrdinalIgnoreCase) ||
                     shortName.Equals(ignoreName, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (existingName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    shortName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"An entry with the name '{name}' already exists in this directory.");
            }
        }

        private bool IsDirectoryEntry(ReadOnlySpan<byte> entry)
        {
            // Attribute byte is at offset 11
            const byte ATTR_DIRECTORY = 0x10;
            return (entry[11] & ATTR_DIRECTORY) != 0;
        }

        private uint GetFirstCluster(ReadOnlySpan<byte> entry)
        {
            // For FAT12/16, first cluster is stored at offset 26-27 (2 bytes)
            return BitConverter.ToUInt16(entry.Slice(26, 2));
        }

        private uint ClusterToSector(uint cluster, Bpb bpb)
        {
            // FAT starts at cluster 2, so subtract 2
            if (cluster < 2)
                return 0;

            // Calculate the sector where the cluster starts
            // Data area starts after root directory
            var dataStartSector = GetDataStartSector(bpb);

            var sectorsPerCluster = bpb.SectorsPerCluster;
            var clusterOffset = (cluster - 2) * sectorsPerCluster;

            return dataStartSector + clusterOffset;
        }

        /// <summary>
        /// Combines a host destination root with a path taken from the disk image, stripping root
        /// indicators and neutralizing '.'/'..' segments so the result always stays inside the root.
        /// Returns null when nothing is left of the image path after sanitization.
        /// </summary>
        public static string? ResolveSafeDestinationPath(string destinationRoot, string imageRelativePath)
        {
            var root = System.IO.Path.GetFullPath(destinationRoot);
            var rootPrefix = root.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? root
                : root + System.IO.Path.DirectorySeparatorChar;

            var current = root;
            var segments = imageRelativePath.Split(
                new[] { System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (var segment in segments)
            {
                if (segment == "." || segment == "..")
                    continue;

                // Preserve the established behavior of neutralizing a drive/root prefix, but reject alternate data
                // stream syntax and other colon-bearing names that would bypass a plain file target check.
                if (!string.IsNullOrEmpty(System.IO.Path.GetPathRoot(segment)))
                    continue;
                if (segment.IndexOf(':') >= 0)
                    return null;

                current = System.IO.Path.Combine(current, segment);
            }

            var fullDestination = System.IO.Path.GetFullPath(current);

            // Belt and braces: reject anything that still escapes the root or collapses onto it.
            if (!fullDestination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fullDestination, root, StringComparison.OrdinalIgnoreCase))
                return null;

            return fullDestination;
        }

        /// <summary>
        /// Safely creates an extraction directory for an image path under <paramref name="destinationRoot"/>, refusing
        /// to write into any location that resolves through a junction, symlink or other reparse point. Returns false
        /// (without writing outside the safe prefix) when the destination is unsafe.
        /// </summary>
        public static bool TryCreateDirectoryWithinRoot(string destinationRoot, string imageRelativePath)
        {
            var fullDestination = ResolveSafeDestinationPath(destinationRoot, imageRelativePath);
            if (fullDestination == null)
                return false;

            return SafeExtraction.TryCreateDirectoryWithinRoot(System.IO.Path.GetFullPath(destinationRoot), fullDestination);
        }

        /// <summary>
        /// Safely writes extracted file bytes for an image path under <paramref name="destinationRoot"/>, creating any
        /// missing parent directories and refusing to follow reparse points in ancestors or the final target. Returns
        /// false (leaving existing outside files untouched) when the destination is unsafe.
        /// </summary>
        public static bool TryWriteFileWithinRoot(string destinationRoot, string imageRelativePath, byte[] content, DateTime? lastWriteTime = null)
        {
            var fullDestination = ResolveSafeDestinationPath(destinationRoot, imageRelativePath);
            if (fullDestination == null)
                return false;

            return SafeExtraction.TryWriteAllBytesWithinRoot(System.IO.Path.GetFullPath(destinationRoot), fullDestination, content, lastWriteTime);
        }

        public void ExtractFolder(string sourcePath, string destinationRoot, string hostDestinationPath)
            => ExtractFolderInternal(sourcePath, destinationRoot, hostDestinationPath, null);

        public Task ExtractFolderAsync(string sourcePath, string destinationRoot, string hostDestinationPath, IProgress<OperationProgress>? progress = null)
            => Task.Run(() => ExtractFolderInternal(sourcePath, destinationRoot, hostDestinationPath, progress));

        private void ExtractFolderInternal(string sourcePath, string destinationRoot, string hostDestinationPath, IProgress<OperationProgress>? progress)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before extracting.");

            // The destination the user chose is the containment boundary for the whole extraction. The folder we
            // actually extract into (hostDestinationPath) is derived from an image folder name, so it must be
            // validated against that boundary - it can never become a new trusted root on its own, which is what let a
            // junction under the destination redirect extraction outside of it.
            var boundaryRoot = Path.GetFullPath(destinationRoot);
            var resolvedRoot = Path.GetFullPath(hostDestinationPath);

            if (!SafeExtraction.EnsureExtractionRootWithinBoundary(boundaryRoot, resolvedRoot))
                throw new IOException("The extraction folder is not a safe location inside the selected destination.");

            // Build the image-path prefix from the boundary root to the actual extraction root; this is passed to
            // the safe helpers so they validate every component (including the root itself) against the boundary.
            var rootRelativePath = string.Equals(resolvedRoot, boundaryRoot, StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : Path.GetRelativePath(boundaryRoot, resolvedRoot);

            var prefix = string.IsNullOrEmpty(sourcePath) ? string.Empty : sourcePath + "\\";
            var entriesToExtract = FilesAndFolders
                .Where(entry => string.IsNullOrEmpty(sourcePath) || !entry.Path.Equals(sourcePath, StringComparison.OrdinalIgnoreCase))
                .Where(entry => string.IsNullOrEmpty(prefix) || entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Select(entry => (
                    Entry: entry,
                    RelativePath: string.IsNullOrEmpty(prefix) ? entry.Path : entry.Path.Substring(prefix.Length)))
                .Where(item => !string.IsNullOrEmpty(item.RelativePath))
                .ToList();
            var totalBytes = entriesToExtract.Sum(item => item.Entry.Size ?? 0L);
            var extractedBytes = 0L;

            progress?.Report(new OperationProgress(0, totalBytes, string.Empty));

            foreach (var item in entriesToExtract)
            {
                var entry = item.Entry;

                // The relative path from the boundary root to this entry, combining the root prefix and the
                // image-relative path within the root. This is what the safe helpers expect (not an absolute path).
                var relativePath = string.IsNullOrEmpty(rootRelativePath)
                    ? item.RelativePath
                    : Path.Combine(rootRelativePath, item.RelativePath);

                if (entry.Size == null)
                {
                    TryCreateDirectoryWithinRoot(boundaryRoot, relativePath);
                    continue;
                }

                progress?.Report(new OperationProgress(extractedBytes, totalBytes, item.RelativePath));

                var content = GetFileContent(entry.Path);
                if (content != null)
                {
                    TryWriteFileWithinRoot(boundaryRoot, relativePath, content, entry.Modified);
                    extractedBytes += entry.Size ?? 0L;
                }

                progress?.Report(new OperationProgress(extractedBytes, totalBytes, item.RelativePath));
            }
        }

        public byte[]? GetFileContent(string path)
        {
            if (_imageData == null || !_isLoaded)
                return null;

            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bootSector = new ReadOnlySpan<byte>(_imageData, (int)partitionByteOffset, 512);
            if (!IsFatBootSector(bootSector))
                return null;

            var bpb = ParseBpb(bootSector);

            var lastSlash = path.LastIndexOf('\\');
            var targetDirectory = lastSlash >= 0 ? path.Substring(0, lastSlash) : string.Empty;
            var name = lastSlash >= 0 ? path.Substring(lastSlash + 1) : path;

            if (!TryResolveDirectory(targetDirectory, bpb, out var directory))
                return null;

            return ReadFileContent(directory, name, bpb);
        }

        private byte[]? ReadFileContent(DirectoryLocation directory, string fileName, Bpb bpb)
        {
            var imageData = _imageData!;
            var directoryIndex = CreateDirectoryEntryIndex(directory, bpb);

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];
                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte))
                    continue;

                if (IsLfNEntry(entry))
                    continue;

                // Skip volume label entries
                const byte ATTR_VOLUME_LABEL = 0x08;
                if ((entry[11] & ATTR_VOLUME_LABEL) != 0)
                    continue;

                var shortName = DecodeEntryName(entry);

                // Skip special entries
                if (shortName == "." || shortName == "..")
                    continue;

                var longName = ReadLongFileName(directory, offset, bpb, directoryIndex);
                var name = longName ?? shortName;

                // Check if this is the file we're looking for
                if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    // Skip directories
                    if (IsDirectoryEntry(entry))
                        return null;

                    var fileSize = BitConverter.ToUInt32(entry.Slice(28, 4));
                    var firstCluster = GetFirstCluster(entry);

                    return ReadFileFromCluster(firstCluster, fileSize, bpb);
                }
            }

            return null;
        }

        private byte[] ReadFileFromCluster(uint firstCluster, uint fileSize, Bpb bpb)
        {
            var result = new List<byte>();

            foreach (var cluster in EnumerateClusterChain(firstCluster, bpb))
            {
                var sector = ClusterToSector(cluster, bpb);
                var sectorStart = (int)(sector * bpb.BytesPerSector);

                if (sectorStart + bpb.BytesPerSector > _imageData!.Length)
                    break;

                var sectorsPerCluster = bpb.SectorsPerCluster;
                for (uint s = 0; s < sectorsPerCluster; s++)
                {
                    if (result.Count >= fileSize)
                        break;

                    var byteOffset = sectorStart + (int)(s * bpb.BytesPerSector);
                    for (int b = 0; b < bpb.BytesPerSector && result.Count < fileSize; b++)
                    {
                        result.Add(_imageData![byteOffset + b]);
                    }
                }

                if (result.Count >= fileSize)
                    break;
            }

            // A declared file size that the cluster chain (or the image bytes) cannot satisfy is corruption,
            // not a shorter file. Returning a truncated array here would silently extract/save damaged data.
            if ((uint)result.Count < fileSize)
                throw new InvalidDataException(
                    $"File data is incomplete: expected {fileSize} bytes but only {result.Count} bytes are readable from the cluster chain.");

            return result.ToArray();
        }

        /// <summary>Returns the total usable byte capacity available for file data on the disk image.</summary>
        public long GetTotalBytes()
        {
            if (_imageData == null || !_isLoaded)
                return 0;

            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData, (int)partitionByteOffset, 512));
            if (bpb.BytesPerSector == 0 || bpb.SectorsPerCluster == 0)
                return 0;
            return (long)bpb.ClusterCount * bpb.BytesPerSector * bpb.SectorsPerCluster;
        }

        /// <summary>Returns an estimate of free bytes remaining on the disk image.</summary>
        public long GetFreeBytes()
        {
            if (_imageData == null || !_isLoaded)
                return 0;

            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData, (int)partitionByteOffset, 512));
            if (bpb.BytesPerSector == 0 || bpb.SectorsPerCluster == 0)
                return 0;

            long clusterSize = bpb.BytesPerSector * bpb.SectorsPerCluster;
            long freeBytes = 0;

            // Count free FAT entries (cluster 2 onwards)
            // FAT starts at: partition byte offset + (reserved sectors * bytes per sector)
            var fatOffset = (int)(partitionByteOffset + bpb.ReservedSectors * bpb.BytesPerSector);

            for (uint cluster = 2; cluster < bpb.ClusterCount + 2; cluster++)
            {
                if (GetFatEntry(cluster, bpb) == 0)
                    freeBytes += clusterSize;

                // Safety: stop before we'd overflow the FAT area
                if (IsFat12(bpb) && (int)(fatOffset + cluster * 3 / 2 + 2) > _imageData.Length)
                    break;
                if (!IsFat12(bpb) && (int)(fatOffset + cluster * 2 + 2) > _imageData.Length)
                    break;
            }

            return freeBytes;
        }

        public void CreateFolder(string targetDirectory, string folderName)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before creating folders.");

            CreateFolderInternal(targetDirectory, folderName);
            ParseFatFilesystem();
        }

        private void CreateFolderInternal(string targetDirectory, string folderName)
        {
            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData!, (int)partitionByteOffset, 512));
            if (!TryResolveDirectory(targetDirectory, bpb, out var currentDirectory))
                throw new InvalidOperationException($"Directory '{targetDirectory}' not found on the disk image.");

            CreateFolderInternal(currentDirectory, folderName, bpb);
        }

        private DirectoryLocation CreateFolderInternal(DirectoryLocation currentDirectory, string folderName, Bpb bpb)
        {
            // Allocate 1 cluster for the directory
            var firstCluster = AllocateClusterChain(1, bpb);
            try
            {
                // Clear the cluster (fill with zeroes to avoid garbage entries)
                var clusterBytes = new byte[bpb.BytesPerSector * bpb.SectorsPerCluster];
                WriteFileToCluster(firstCluster, clusterBytes, bpb);

                var parentCluster = currentDirectory.FirstCluster;

                // Write 'this' and 'parent' directory entries into the new folder
                var newFolderDirectory = GetSubdirectoryLocation(firstCluster, bpb);
                WriteDotEntries(newFolderDirectory, firstCluster, parentCluster, bpb);

                // Create the directory entry in the parent directory
                CreateDirectoryEntry(currentDirectory, folderName, 0, firstCluster, true, bpb);
                return newFolderDirectory;
            }
            catch
            {
                FreeClusterChain(firstCluster, bpb);
                throw;
            }
        }

        /// <summary>Adds a file to the root directory of the disk image.</summary>
        public void AddFile(string fileName, byte[] content)
            => AddFile(string.Empty, fileName, content);

        /// <summary>
        /// Adds a file to the specified directory inside the disk image.
        /// </summary>
        /// <param name="targetDirectory">Backslash-separated path inside the image (empty = root).</param>
        /// <param name="fileName">The host filename (8.3 encoding is applied automatically).</param>
        /// <param name="content">Raw file bytes to write.</param>
        public void AddFile(string targetDirectory, string fileName, byte[] content)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before adding files.");

            AddFileInternal(targetDirectory, fileName, content);
            ParseFatFilesystem();
        }

        /// <summary>
        /// Updates the content of an existing file in the disk image.
        /// </summary>
        /// <param name="path">Full path to the file inside the image.</param>
        /// <param name="content">New raw file bytes to write.</param>
        public void UpdateFile(string path, byte[] content)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before updating files.");

            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData!, (int)partitionByteOffset, 512));

            var lastSlash = path.LastIndexOf('\\');
            var targetDirectory = lastSlash >= 0 ? path.Substring(0, lastSlash) : string.Empty;
            var fileName = lastSlash >= 0 ? path.Substring(lastSlash + 1) : path;

            if (!TryResolveDirectory(targetDirectory, bpb, out var currentDirectory))
                throw new InvalidOperationException($"Directory '{targetDirectory}' not found on the disk image.");

            // Find the existing file entry and capture its current chain.
            var entryOffset = -1;
            uint oldFirstCluster = 0;
            var directoryIndex = CreateDirectoryEntryIndex(currentDirectory, bpb);
            foreach (var offset in EnumerateDirectoryEntryOffsets(currentDirectory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(_imageData!, offset, 32);
                var firstByte = entry[0];
                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte))
                    continue;

                if (IsLfNEntry(entry))
                    continue;

                var shortName = DecodeEntryName(entry);
                if (shortName == "." || shortName == "..") continue;
                if ((entry[11] & 0x08) != 0) continue; // volume label
                if (IsDirectoryEntry(entry)) continue;

                var longName = ReadLongFileName(currentDirectory, offset, bpb, directoryIndex);
                var entryName = longName ?? shortName;

                if (entryName.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    entryOffset = offset;
                    oldFirstCluster = GetFirstCluster(entry);
                    break;
                }
            }

            if (entryOffset < 0)
                throw new InvalidOperationException($"File '{fileName}' not found.");

            var oldClusters = oldFirstCluster == 0
                ? new List<uint>()
                : EnumerateClusterChain(oldFirstCluster, bpb).ToList();
            var requiredClusters = GetRequiredClusterCount(content.Length, bpb);
            var additionalClusters = new List<uint>();
            var newFirstCluster = requiredClusters == 0 ? 0u : oldFirstCluster;

            if (requiredClusters > oldClusters.Count)
            {
                additionalClusters = FindFreeClusters(requiredClusters - (uint)oldClusters.Count, bpb);
                if (additionalClusters.Count != requiredClusters - oldClusters.Count)
                    throw new InvalidOperationException("Not enough free clusters available.");

                if (oldClusters.Count == 0)
                {
                    LinkClusterChain(additionalClusters, bpb);
                    newFirstCluster = additionalClusters[0];
                }
                else
                {
                    SetFatEntry(oldClusters[^1], additionalClusters[0], bpb);
                    LinkClusterChain(additionalClusters, bpb);
                }
            }

            try
            {
                WriteFileToCluster(newFirstCluster, content, bpb);
                UpdateDirectoryEntry(entryOffset, (uint)content.Length, newFirstCluster);

                if (requiredClusters == 0)
                {
                    FreeClusters(oldClusters, bpb);
                }
                else if (requiredClusters < oldClusters.Count)
                {
                    SetFatEntry(oldClusters[(int)requiredClusters - 1], GetEndOfChainMarker(bpb), bpb);
                    FreeClusters(oldClusters.Skip((int)requiredClusters), bpb);
                }
            }
            catch
            {
                if (oldClusters.Count == 0 && additionalClusters.Count > 0)
                {
                    FreeClusters(additionalClusters, bpb);
                }
                else if (oldClusters.Count > 0 && additionalClusters.Count > 0)
                {
                    SetFatEntry(oldClusters[^1], GetEndOfChainMarker(bpb), bpb);
                    FreeClusters(additionalClusters, bpb);
                }

                throw;
            }

            ParseFatFilesystem();
        }

        private void AddFileInternal(string targetDirectory, string fileName, byte[] content)
        {
            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData!, (int)partitionByteOffset, 512));
            if (!TryResolveDirectory(targetDirectory, bpb, out var currentDirectory))
                throw new InvalidOperationException($"Directory '{targetDirectory}' not found on the disk image.");

            AddFileInternal(currentDirectory, fileName, content, bpb);
        }

        private void AddFileInternal(DirectoryLocation currentDirectory, string fileName, byte[] content, Bpb bpb)
        {
            uint firstCluster = 0;
            try
            {
                // Allocate cluster chain for the file content
                firstCluster = AllocateClusterChain(content.Length, bpb);

                // Write file content to allocated clusters
                WriteFileToCluster(firstCluster, content, bpb);

                // CreateDirectoryEntry will determine if LFN is needed and handle encoding
                CreateDirectoryEntry(currentDirectory, fileName, (uint)content.Length, firstCluster, false, bpb);
            }
            catch
            {
                if (firstCluster != 0)
                    FreeClusterChain(firstCluster, bpb);

                throw;
            }
        }

        public void AddHostDirectory(string targetDirectory, string hostFolderPath)
            => RunImageBatch(() => AddHostDirectoryInternal(targetDirectory, hostFolderPath, null), "adding folders");

        public Task AddHostDirectoryAsync(string targetDirectory, string hostFolderPath, long totalBytes, IProgress<OperationProgress>? progress = null)
            => Task.Run(() =>
            {
                var progressTracker = new OperationProgressTracker(hostFolderPath, totalBytes, progress);
                RunImageBatch(() => AddHostDirectoryInternal(targetDirectory, hostFolderPath, progressTracker), "adding folders");
                progressTracker.ReportCompleted();
            });

        private void AddHostDirectoryInternal(string targetDirectory, string hostFolderPath, OperationProgressTracker? progressTracker)
        {
            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData!, (int)partitionByteOffset, 512));
            if (!TryResolveDirectory(targetDirectory, bpb, out var targetLocation))
                throw new InvalidOperationException($"Directory '{targetDirectory}' not found on the disk image.");

            AddHostDirectoryRecursive(targetLocation, hostFolderPath, progressTracker, bpb);
        }

        private void AddHostDirectoryRecursive(DirectoryLocation targetDirectory, string hostFolderPath, OperationProgressTracker? progressTracker, Bpb bpb)
        {
            var dirInfo = new DirectoryInfo(hostFolderPath);
            var newTargetDirectory = CreateFolderInternal(targetDirectory, dirInfo.Name, bpb);

            foreach (var file in dirInfo.GetFiles())
            {
                progressTracker?.ReportCurrent(file.FullName);
                var content = File.ReadAllBytes(file.FullName);
                AddFileInternal(newTargetDirectory, file.Name, content, bpb);
                progressTracker?.Advance(file.Length, file.FullName);
            }

            foreach (var subDir in dirInfo.GetDirectories())
            {
                AddHostDirectoryRecursive(newTargetDirectory, subDir.FullName, progressTracker, bpb);
            }
        }

        /// <summary>
        /// Searches a directory region for a subdirectory with the given name and returns its first cluster.
        /// Returns 0 if not found.
        /// </summary>
        private uint FindDirectoryCluster(DirectoryLocation directory, string name, Bpb bpb)
        {
            var imageData = _imageData!;
            var directoryIndex = CreateDirectoryEntryIndex(directory, bpb);

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];
                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte))
                    continue;

                if (IsLfNEntry(entry))
                    continue;

                var shortName = DecodeEntryName(entry);
                if (shortName == "." || shortName == "..") continue;
                if ((entry[11] & 0x08) != 0) continue; // volume label

                // Try to get LFN name for comparison
                var longName = ReadLongFileName(directory, offset, bpb, directoryIndex);
                var entryName = longName ?? shortName;

                if (IsDirectoryEntry(entry) && entryName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    return GetFirstCluster(entry);
            }

            return 0;
        }

        private uint AllocateClusterChain(int fileSize, Bpb bpb)
        {
            var clustersNeeded = GetRequiredClusterCount(fileSize, bpb);
            if (clustersNeeded == 0)
                return 0;

            var freeClusters = FindFreeClusters(clustersNeeded, bpb);
            if (freeClusters.Count != clustersNeeded)
                throw new InvalidOperationException("Not enough free clusters available.");

            LinkClusterChain(freeClusters, bpb);
            return freeClusters[0];
        }

        private uint GetFatEntry(uint cluster, Bpb bpb)
        {
            var fatStartSector = _partitionStartSector + bpb.ReservedSectors;
            var fatOffset = (int)(fatStartSector * bpb.BytesPerSector);
            var sectorsPerFat = bpb.SectorsPerFat == 0 ? bpb.SectorsPerFat16 : bpb.SectorsPerFat;
            var fatSizeBytes = (int)(sectorsPerFat * bpb.BytesPerSector);

            if (IsFat12(bpb))
            {
                // FAT12
                var entryOffset = (int)(cluster * 3 / 2);
                var fatEntryStart = fatOffset + entryOffset;

                if (fatEntryStart + 2 > _imageData!.Length || entryOffset + 2 > fatSizeBytes)
                    return GetEndOfChainMarker(bpb);

                var fatValue = (ushort)(_imageData[fatEntryStart] | (_imageData[fatEntryStart + 1] << 8));

                if (cluster % 2 == 0)
                    fatValue &= 0x0FFF;
                else
                    fatValue >>= 4;

                return (uint)fatValue;
            }
            else
            {
                // FAT16
                var entryOffset = (int)(cluster * 2);
                var fatEntryStart = fatOffset + entryOffset;

                if (fatEntryStart + 2 > _imageData!.Length || entryOffset + 2 > fatSizeBytes)
                    return GetEndOfChainMarker(bpb);

                return BitConverter.ToUInt16(_imageData.AsSpan(fatEntryStart, 2));
            }
        }

        private void SetFatEntry(uint cluster, uint value, Bpb bpb)
        {
            var fatStartSector = _partitionStartSector + bpb.ReservedSectors;
            var sectorsPerFat = bpb.SectorsPerFat == 0 ? bpb.SectorsPerFat16 : bpb.SectorsPerFat;
            var fatSizeBytes = (int)(sectorsPerFat * bpb.BytesPerSector);

            // Update all FAT copies to keep them identical
            for (uint fatIndex = 0; fatIndex < bpb.NumFats; fatIndex++)
            {
                var fatOffset = (int)(fatStartSector * bpb.BytesPerSector) + (int)(fatIndex * fatSizeBytes);

                if (IsFat12(bpb))
                {
                    // FAT12
                    var entryOffset = (int)(cluster * 3 / 2);
                    var fatEntryStart = fatOffset + entryOffset;

                    if (fatEntryStart + 2 > _imageData!.Length || entryOffset + 2 > fatSizeBytes)
                        return;

                    var existingValue = (ushort)(_imageData[fatEntryStart] | (_imageData[fatEntryStart + 1] << 8));

                    if (cluster % 2 == 0)
                    {
                        // Clear lower 12 bits and set new value
                        existingValue &= 0xF000;
                        existingValue |= (ushort)(value & 0x0FFF);
                    }
                    else
                    {
                        // Preserve the neighboring even cluster's low nibble and replace the odd entry.
                        existingValue &= 0x000F;
                        existingValue |= (ushort)((value & 0x0FFF) << 4);
                    }

                    _imageData![fatEntryStart] = (byte)(existingValue & 0xFF);
                    _imageData![fatEntryStart + 1] = (byte)((existingValue >> 8) & 0xFF);
                }
                else
                {
                    // FAT16
                    var entryOffset = (int)(cluster * 2);
                    var fatEntryStart = fatOffset + entryOffset;

                    if (fatEntryStart + 2 > _imageData!.Length || entryOffset + 2 > fatSizeBytes)
                        return;

                    var value16 = (ushort)value;
                    _imageData![fatEntryStart] = (byte)(value16 & 0xFF);
                    _imageData![fatEntryStart + 1] = (byte)((value16 >> 8) & 0xFF);
                }
            }
        }

        private void WriteFileToCluster(uint firstCluster, byte[] content, Bpb bpb)
        {
            if (content.Length == 0)
                return;

            if (!IsDataCluster(firstCluster, bpb))
                throw new InvalidOperationException("File content requires at least one allocated data cluster.");

            var offset = 0;

            foreach (var cluster in EnumerateClusterChain(firstCluster, bpb))
            {
                var sector = ClusterToSector(cluster, bpb);
                var sectorStart = (int)(sector * bpb.BytesPerSector);
                var clusterSize = (int)(bpb.BytesPerSector * bpb.SectorsPerCluster);
                if (sectorStart + clusterSize > _imageData!.Length)
                    throw new InvalidOperationException("Cluster chain points outside the image bounds.");

                var bytesToCopy = Math.Min(clusterSize, content.Length - offset);
                Buffer.BlockCopy(content, offset, _imageData, sectorStart, bytesToCopy);
                offset += bytesToCopy;

                if (offset >= content.Length)
                    break;
            }

            if (offset < content.Length)
                throw new InvalidOperationException("Cluster chain is shorter than the file content being written.");
        }

        /// <summary>
        /// Finds consecutive deleted slots or unused slots at/after the terminal 0x00, following the directory's
        /// actual cluster chain. Live entries before that terminal marker end the free run; bytes after it are stale.
        /// </summary>
        private bool TryFindContiguousFreeEntryRun(DirectoryLocation directory, int count, Bpb bpb, out List<int> runOffsets)
        {
            var imageData = _imageData!;
            var run = new List<int>(count);
            var pastEnd = false;

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var firstByte = imageData[offset];
                pastEnd |= firstByte == 0x00;

                // All slots after the terminal marker are unused, regardless of their stale bytes.
                if (pastEnd || firstByte == 0xE5)
                {
                    run.Add(offset);
                    if (run.Count == count)
                    {
                        runOffsets = run;
                        return true;
                    }
                }
                else
                {
                    run.Clear();
                }
            }

            runOffsets = new List<int>();
            return false;
        }

        /// <summary>
        /// Returns the last cluster of a directory/file chain, or 0 when the chain is empty/invalid.
        /// </summary>
        private uint GetLastClusterInChain(uint firstCluster, Bpb bpb)
        {
            var last = 0u;
            foreach (var cluster in EnumerateClusterChain(firstCluster, bpb))
                last = cluster;

            return last;
        }

        /// <summary>
        /// Finds the new terminal slot only when an insertion consumes the old end marker. Insertions into deleted
        /// holes leave the existing terminator alone so live entries after those holes remain visible.
        /// </summary>
        private int GetNewEndMarkerOffset(DirectoryLocation directory, IReadOnlyList<int> runOffsets, Bpb bpb)
        {
            if (!runOffsets.Any(offset => _imageData![offset] == 0x00))
                return -1;

            var index = GetDirectoryEntryIndex(directory, runOffsets[^1], bpb);
            return index < 0 ? -1 : GetDirectoryEntryOffset(directory, index + 1, bpb);
        }

        /// <summary>
        /// Locates a file entry by short or long name and returns its directory offset, first cluster and size.
        /// Directories and special entries are ignored, mirroring the matching rules of <see cref="ReadFileContent"/>.
        /// </summary>
        private bool TryFindFileEntry(DirectoryLocation directory, string fileName, Bpb bpb, out int entryOffset, out uint firstCluster, out uint fileSize)
        {
            var imageData = _imageData!;
            var directoryIndex = CreateDirectoryEntryIndex(directory, bpb);

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];
                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte))
                    continue;

                if (IsLfNEntry(entry))
                    continue;

                // Skip volume label entries
                const byte ATTR_VOLUME_LABEL = 0x08;
                if ((entry[11] & ATTR_VOLUME_LABEL) != 0)
                    continue;

                var shortName = DecodeEntryName(entry);
                if (shortName == "." || shortName == "..")
                    continue;

                var longName = ReadLongFileName(directory, offset, bpb, directoryIndex);
                var name = longName ?? shortName;

                if (name.Equals(fileName, StringComparison.OrdinalIgnoreCase))
                {
                    entryOffset = -1;
                    firstCluster = 0;
                    fileSize = 0;
                    if (IsDirectoryEntry(entry))
                        return false;

                    entryOffset = offset;
                    firstCluster = GetFirstCluster(entry);
                    fileSize = BitConverter.ToUInt32(entry.Slice(28, 4));
                    return true;
                }
            }

            entryOffset = -1;
            firstCluster = 0;
            fileSize = 0;
            return false;
        }

        private void CreateDirectoryEntry(
            DirectoryLocation directory,
            string fileName,
            uint fileSize,
            uint firstCluster,
            bool isDirectory,
            Bpb bpb,
            byte[]? sourceEntryMetadata = null)
        {
            if (sourceEntryMetadata is { Length: < 26 })
                throw new ArgumentException("Source entry metadata must contain a full FAT directory entry.", nameof(sourceEntryMetadata));

            // Reject a duplicate name before any directory slot is claimed so a rejected add never mutates the image.
            ThrowIfNameCollision(directory, fileName, bpb);

            // Generate a short (8.3) name that is unique within the directory: long names that truncate to the same
            // base share it only while it is free, otherwise a canonical "~n" alias (ABCDEF~1.TXT, ...) is chosen and
            // written into the short entry so every distinct long name round-trips with its own bytes.
            var shortName = GenerateUniqueShortName(fileName, CollectShortNames(directory, bpb));

            // An LFN is required when the name is not a plain 8.3 name, OR when the generated short alias differs from
            // the original (a collision forced a "~n" tail on an otherwise-valid 8.3 name, or a character had to be
            // mapped away) - in that case the LFN is the only place the original name can be preserved, so it must be
            // written even when the name itself is 8.3-legal.
            int lfnEntriesNeeded = GetRequiredLfnEntryCount(fileName, shortName);
            int totalEntriesNeeded = lfnEntriesNeeded + 1;

            // Allocate the entry chain transactionally. The free run may straddle the directory's existing cluster
            // boundary and, when the trailing free slots are not enough, grow into freshly appended clusters - the
            // old terminal 0x00 slot is overwritten in place so nothing ever hides the newly written entries behind a
            // premature end-of-directory marker. Any failure rolls back both the directory bytes and any appended
            // clusters/FAT links so the caller's source entry (for a move) and free space are preserved.
            var appendedClusters = new List<uint>();
            uint originalLastCluster = 0;
            bool haveOriginalLast = false;
            List<int>? runOffsets = null;
            Dictionary<int, byte[]>? originalBytes = null;

            try
            {
                while (true)
                {
                    if (TryFindContiguousFreeEntryRun(directory, totalEntriesNeeded, bpb, out runOffsets))
                        break;

                    if (directory.FirstCluster == 0)
                        throw new InvalidOperationException("No free directory entries available.");

                    if (!haveOriginalLast)
                    {
                        originalLastCluster = GetLastClusterInChain(directory.FirstCluster, bpb);
                        haveOriginalLast = true;
                    }

                    appendedClusters.Add(ExpandDirectory(directory, bpb));
                }

                // Snapshot both the entry chain and the new terminator before changing any directory bytes.
                var endMarkerOffset = GetNewEndMarkerOffset(directory, runOffsets, bpb);
                originalBytes = new Dictionary<int, byte[]>(runOffsets.Count + 1);
                var changedOffsets = endMarkerOffset < 0 ? runOffsets : runOffsets.Append(endMarkerOffset);
                foreach (var offset in changedOffsets)
                {
                    var saved = new byte[32];
                    Array.Copy(_imageData!, offset, saved, 0, 32);
                    originalBytes[offset] = saved;
                }

                WriteEntryChain(runOffsets, fileName, shortName, fileSize, firstCluster, isDirectory, lfnEntriesNeeded);

                if (sourceEntryMetadata != null)
                {
                    // WriteEntryChain emits fresh attribute/timestamp defaults. A move reuses the source cluster chain,
                    // so copy the source entry's metadata onto its short entry. Bytes 20-21 are skipped deliberately:
                    // they hold the high cluster word and are owned by the cluster fields written above.
                    var destinationEntry = _imageData!.AsSpan(runOffsets[lfnEntriesNeeded], 32);
                    destinationEntry[11] = sourceEntryMetadata[11];
                    destinationEntry[13] = sourceEntryMetadata[13];
                    sourceEntryMetadata.AsSpan(14, 6).CopyTo(destinationEntry.Slice(14, 6));
                    sourceEntryMetadata.AsSpan(22, 4).CopyTo(destinationEntry.Slice(22, 4));
                }

                if (endMarkerOffset >= 0)
                    _imageData![endMarkerOffset] = 0x00;
            }
            catch
            {
                if (originalBytes != null)
                {
                    foreach (var pair in originalBytes)
                        Array.Copy(pair.Value, 0, _imageData!, pair.Key, 32);
                }

                if (appendedClusters.Count > 0)
                {
                    SetFatEntry(originalLastCluster, GetEndOfChainMarker(bpb), bpb);

                    foreach (var cluster in appendedClusters)
                    {
                        SetFatEntry(cluster, 0, bpb);
                        _nextFreeCluster = Math.Min(_nextFreeCluster, cluster);
                    }
                }

                throw;
            }
        }

        /// <summary>
        /// Writes the "." and ".." entries for a newly created directory.
        /// </summary>
        private void WriteDotEntries(DirectoryLocation directory, uint thisCluster, uint parentCluster, Bpb bpb)
        {
            var imageData = _imageData!;
            var entrySize = 32;

            var now = DateTime.Now;
            ushort fatTime = (ushort)((now.Hour << 11) | (now.Minute << 5) | (now.Second / 2));
            ushort fatDate = (ushort)(((Math.Max(1980, now.Year) - 1980) << 9) | (now.Month << 5) | now.Day);
            var timeBytes = BitConverter.GetBytes(fatTime);
            var dateBytes = BitConverter.GetBytes(fatDate);

            // "." entry - points to this directory
            var dotOffset = (int)(directory.StartSector * bpb.BytesPerSector);
            Array.Clear(imageData, dotOffset, entrySize);
            imageData[dotOffset] = (byte)'.';
            for (int i = 1; i < 11; i++) imageData[dotOffset + i] = (byte)' ';
            imageData[dotOffset + 11] = 0x10; // Directory attribute
            
            imageData[dotOffset + 22] = timeBytes[0];
            imageData[dotOffset + 23] = timeBytes[1];
            imageData[dotOffset + 24] = dateBytes[0];
            imageData[dotOffset + 25] = dateBytes[1];

            imageData[dotOffset + 26] = (byte)(thisCluster & 0xFF);
            imageData[dotOffset + 27] = (byte)((thisCluster >> 8) & 0xFF);

            // ".." entry - points to parent directory
            var dotDotOffset = dotOffset + entrySize;
            Array.Clear(imageData, dotDotOffset, entrySize);
            imageData[dotDotOffset] = (byte)'.';
            imageData[dotDotOffset + 1] = (byte)'.';
            for (int i = 2; i < 11; i++) imageData[dotDotOffset + i] = (byte)' ';
            imageData[dotDotOffset + 11] = 0x10; // Directory attribute

            imageData[dotDotOffset + 22] = timeBytes[0];
            imageData[dotDotOffset + 23] = timeBytes[1];
            imageData[dotDotOffset + 24] = dateBytes[0];
            imageData[dotDotOffset + 25] = dateBytes[1];

            imageData[dotDotOffset + 26] = (byte)(parentCluster & 0xFF);
            imageData[dotDotOffset + 27] = (byte)((parentCluster >> 8) & 0xFF);
        }

        /// <summary>
        /// Writes LFN entries (if needed) followed by the short name entry. The offsets are the already resolved
        /// directory entry positions, so a chain may cross a directory cluster boundary anywhere.
        /// </summary>
        private void WriteEntryChain(IReadOnlyList<int> entryOffsets, string fileName, string shortName, uint fileSize, uint firstCluster, bool isDirectory, int lfnEntriesNeeded)
        {
            if (lfnEntriesNeeded > 0)
            {
                // Write LFN entries first
                var shortNameBytes = EncodeShortNameBytes(shortName);
                WriteLfNEntries(entryOffsets, fileName, shortNameBytes, lfnEntriesNeeded);

                // Write short name entry after LFN entries
                WriteDirectoryEntry(entryOffsets[lfnEntriesNeeded], shortName, fileSize, firstCluster, isDirectory);
            }
            else
            {
                // Just write the short name entry directly
                WriteDirectoryEntry(entryOffsets[0], shortName, fileSize, firstCluster, isDirectory);
            }
        }

        /// <summary>
        /// Writes LFN entries for a long filename.
        /// On disk, valid VFAT entries appear as N|LAST, N-1, ..., 1, then the short name entry.
        /// </summary>
        private void WriteLfNEntries(IReadOnlyList<int> entryOffsets, string longName, byte[] shortNameBytes, int lfnEntriesNeeded)
        {
            var imageData = _imageData!;
            var checksum = FatNameCodec.CalculateChecksum(shortNameBytes);

            for (int entryNum = 1; entryNum <= lfnEntriesNeeded; entryNum++)
            {
                // Entries are supplied in directory order, so the farthest one is written first.
                var entryOffset = entryOffsets[lfnEntriesNeeded - entryNum];
                FatNameCodec.WriteLongNameEntry(
                    imageData.AsSpan(entryOffset, 32),
                    longName,
                    entryNum,
                    lfnEntriesNeeded,
                    checksum);
            }
        }

        private void WriteDirectoryEntry(int offset, string fileName, uint fileSize, uint firstCluster, bool isDirectory)
        {
            var imageData = _imageData!;

            Array.Clear(imageData, offset, 32);

            var nameBytes = EncodeShortNameBytes(fileName);
            for (int j = 0; j < 11; j++)
            {
                imageData[offset + j] = nameBytes[j];
            }

            imageData[offset + 11] = isDirectory ? (byte)0x10 : (byte)0x00;

            var now = DateTime.Now;
            ushort fatTime = (ushort)((now.Hour << 11) | (now.Minute << 5) | (now.Second / 2));
            ushort fatDate = (ushort)(((Math.Max(1980, now.Year) - 1980) << 9) | (now.Month << 5) | now.Day);

            var timeBytes = BitConverter.GetBytes(fatTime);
            imageData[offset + 22] = timeBytes[0];
            imageData[offset + 23] = timeBytes[1];

            var dateBytes = BitConverter.GetBytes(fatDate);
            imageData[offset + 24] = dateBytes[0];
            imageData[offset + 25] = dateBytes[1];

            var clusterBytes = BitConverter.GetBytes((ushort)firstCluster);
            imageData[offset + 26] = clusterBytes[0];
            imageData[offset + 27] = clusterBytes[1];

            var sizeBytes = BitConverter.GetBytes(fileSize);
            imageData[offset + 28] = sizeBytes[0];
            imageData[offset + 29] = sizeBytes[1];
            imageData[offset + 30] = sizeBytes[2];
            imageData[offset + 31] = sizeBytes[3];
        }
        public void DeleteEntry(string path)
            => DeleteEntries(new[] { path });

        /// <summary>
        /// Deletes several paths as one atomic change. A descendant of another selected path is skipped because
        /// deleting the ancestor already removes it; the parsed directory view is refreshed only once on success.
        /// </summary>
        public void DeleteEntries(IEnumerable<string> paths)
            => RunImageBatch(() =>
            {
                foreach (var path in PrepareBatchPaths(paths))
                    DeleteEntryCore(path);
            }, "deleting files");

        private void DeleteEntryCore(string path)
        {
            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData!, (int)partitionByteOffset, 512));

            var lastSlash = path.LastIndexOf('\\');
            var targetDirectory = lastSlash >= 0 ? path.Substring(0, lastSlash) : string.Empty;
            var name = lastSlash >= 0 ? path.Substring(lastSlash + 1) : path;

            if (!TryResolveDirectory(targetDirectory, bpb, out var currentDirectory))
                throw new FileNotFoundException($"Directory '{targetDirectory}' not found on the disk image.");

            DeleteEntryInternal(currentDirectory, name, bpb);
        }

        public void RenameEntry(string path, string newName)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before renaming files.");

            if (string.IsNullOrWhiteSpace(newName))
                throw new ArgumentException("New name cannot be empty.");

            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData, (int)partitionByteOffset, 512));

            var lastSlash = path.LastIndexOf('\\');
            var targetDirectory = lastSlash >= 0 ? path.Substring(0, lastSlash) : string.Empty;
            var oldName = lastSlash >= 0 ? path.Substring(lastSlash + 1) : path;

            if (!TryResolveDirectory(targetDirectory, bpb, out var currentDirectory))
                throw new FileNotFoundException($"Directory '{targetDirectory}' not found on the disk image.");

            RenameEntryInternal(currentDirectory, oldName, newName, bpb);

            ParseFatFilesystem();
        }

        /// <summary>
        /// Sets the volume label of the disk image.
        /// </summary>
        /// <param name="newLabel">The new volume label (max 11 characters, padded with spaces).</param>
        public void SetVolumeLabel(string newLabel)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before setting the volume label.");

            if (newLabel == null)
                newLabel = string.Empty;

            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData, (int)partitionByteOffset, 512));

            var rootDirOffset = partitionByteOffset +
                                (long)bpb.ReservedSectors * bpb.BytesPerSector +
                                (long)bpb.NumFats * bpb.SectorsPerFat * bpb.BytesPerSector;

            // Search for existing volume label entry in root directory
            var entryCount = (int)bpb.RootDirEntries;
            for (int i = 0; i < entryCount; i++)
            {
                var offset = (int)(rootDirOffset + i * 32);

                if (offset + 32 > _imageData.Length)
                    break;

                var entry = new ReadOnlySpan<byte>(_imageData, offset, 32);
                var firstByte = entry[0];

                if (firstByte == 0x00 || firstByte == 0xE5)
                    continue;

                // Skip LFN entries
                if (IsLfNEntry(entry))
                    continue;

                const byte ATTR_VOLUME_LABEL = 0x08;
                if ((entry[11] & ATTR_VOLUME_LABEL) != 0)
                {
                    // Found volume label entry - update it
                    UpdateVolumeLabelEntry(_imageData.AsSpan(offset, 32), newLabel);
                    VolumeLabel = newLabel.Trim();
                    ParseFatFilesystem();
                    return;
                }
            }

            // No existing volume label found - create one at the first available slot
            for (int i = 0; i < entryCount; i++)
            {
                var offset = (int)(rootDirOffset + i * 32);

                if (offset + 32 > _imageData.Length)
                    break;

                var entry = new ReadOnlySpan<byte>(_imageData, offset, 32);
                var firstByte = entry[0];

                if (firstByte == 0x00 || firstByte == 0xE5)
                {
                    // Found empty slot - create volume label entry
                    CreateVolumeLabelEntry(_imageData.AsSpan(offset, 32), newLabel);
                    VolumeLabel = newLabel.Trim();
                    ParseFatFilesystem();
                    return;
                }
            }

            throw new InvalidOperationException("Could not set volume label: no space available in root directory.");
        }

        private void UpdateVolumeLabelEntry(Span<byte> entry, string label)
        {
            if (label.Length > 11)
                label = label.Substring(0, 11);

            // Pad label with spaces
            var paddedLabel = label.PadRight(11);
            var labelBytes = System.Text.Encoding.ASCII.GetBytes(paddedLabel);

            // Write name (8 bytes) and extension (3 bytes)
            for (int i = 0; i < 11; i++) entry[i] = labelBytes[i];

            // Attribute: volume label (0x08) - preserve existing attribute bits
            entry[11] = 0x08;
        }

        /// <summary>
        /// Moves a file to a different directory within the disk image.
        /// </summary>
        /// <param name="sourcePath">Full path to the source file inside the image.</param>
        /// <param name="targetDirectory">Target directory path (empty string for root).</param>
        public void MoveEntry(string sourcePath, string targetDirectory)
            => MoveEntryCore(sourcePath, targetDirectory);

        /// <summary>
        /// Deletes several files from their current paths and recreates them in <paramref name="targetDirectory"/>
        /// as one atomic change. Every path is validated against the same pre-move image, and the directory view is
        /// rebuilt once after the whole batch succeeds.
        /// </summary>
        public void MoveEntries(IEnumerable<string> paths, string targetDirectory)
            => RunImageBatch(() =>
            {
                var target = targetDirectory == null ? string.Empty : NormalizeImagePath(targetDirectory);
                foreach (var path in PrepareBatchPaths(paths))
                    MoveEntryCore(path, target, parse: false);
            }, "moving files");

        private void MoveEntryCore(string sourcePath, string targetDirectory, bool parse = true)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before moving files.");

            var lastSlash = sourcePath.LastIndexOf('\\');
            var sourceDirectory = lastSlash >= 0 ? sourcePath.Substring(0, lastSlash) : string.Empty;
            var fileName = lastSlash >= 0 ? sourcePath.Substring(lastSlash + 1) : sourcePath;

            // If moving within the same directory, just rename. Batch callers suppress the nested reparse because
            // the enclosing batch rebuilds the parsed view once after every move has completed.
            if (sourceDirectory.Equals(targetDirectory, StringComparison.OrdinalIgnoreCase))
            {
                if (parse)
                    RenameEntry(sourcePath, fileName);

                return;
            }

            var partitionByteOffset = _partitionStartSector * BytesPerSector;
            var bpb = ParseBpb(new ReadOnlySpan<byte>(_imageData, (int)partitionByteOffset, 512));

            // Validate every precondition up front so a move that cannot complete never touches the image.
            if (!TryResolveDirectory(sourceDirectory, bpb, out var sourceDir)
                || !TryFindFileEntry(sourceDir, fileName, bpb, out var sourceEntryOffset, out var firstCluster, out var fileSize))
                throw new FileNotFoundException($"File '{sourcePath}' not found in the disk image.");

            if (!TryResolveDirectory(targetDirectory, bpb, out var targetDir))
                throw new InvalidOperationException($"Directory '{targetDirectory}' not found on the disk image.");

            // Reject a move onto an existing name before anything is written so the source entry is never touched
            // when the destination already holds an entry with the same readable or short name.
            ThrowIfNameCollision(targetDir, fileName, bpb);

            // Create the destination entry first, reusing the source's cluster chain so no file data is copied and no
            // clusters are reallocated. Creation is transactional and chain-aware: it grows the target directory as
            // needed and, on any failure, rolls back its own directory bytes and appended clusters. Until this returns
            // successfully the source entry is untouched, so a move that cannot complete never loses the file.
            // Capture the source entry before it is deleted so the destination inherits its exact attribute bits
            // and all FAT timestamp fields instead of freshly generated defaults.
            var sourceEntryMetadata = _imageData!.AsSpan(sourceEntryOffset, 32).ToArray();
            CreateDirectoryEntry(targetDir, fileName, fileSize, firstCluster, false, bpb, sourceEntryMetadata);

            // The destination entry now exists and is discoverable, so only the source's directory entries have to go.
            // The cluster chain is deliberately NOT freed here: it belongs to the destination entry.
            var sourceIndex = CreateDirectoryEntryIndex(sourceDir, bpb);
            foreach (var lfnOffset in GetLfNEntryOffsets(sourceDir, sourceEntryOffset, bpb, sourceIndex))
                _imageData[lfnOffset] = 0xE5;

            _imageData[sourceEntryOffset] = 0xE5;

            if (parse)
                ParseFatFilesystem();
        }

        private void DeleteEntryInternal(DirectoryLocation directory, string name, Bpb bpb)
        {
            var imageData = _imageData!;
            var directoryIndex = CreateDirectoryEntryIndex(directory, bpb);

            System.Diagnostics.Debug.WriteLine($"DeleteEntryInternal: looking for '{name}' in directory starting at sector {directory.StartSector}");

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];

                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte))
                    continue;

                // Skip LFN entries - they'll be processed with the short name entry
                if (IsLfNEntry(entry))
                    continue;

                var entryName = DecodeEntryName(entry);

                System.Diagnostics.Debug.WriteLine($"  Entry '{entryName}' (firstByte=0x{firstByte:X2}, attr=0x{entry[11]:X2})");

                // Skip volume label entries
                if ((entry[11] & 0x08) != 0)
                    continue;

                // Skip special entries
                if (entryName == "." || entryName == "..")
                    continue;

                // Try to get LFN name for comparison
                var longName = ReadLongFileName(directory, offset, bpb, directoryIndex);
                var compareName = longName ?? entryName;

                // Check if this is the entry we're looking for
                var matches = compareName.Equals(name, StringComparison.OrdinalIgnoreCase);
                System.Diagnostics.Debug.WriteLine($"    Comparing '{compareName}' with '{name}' -> {matches}");
                if (matches)
                {
                    var firstCluster = GetFirstCluster(entry);
                    if (IsDirectoryEntry(entry))
                    {
                        if (IsDataCluster(firstCluster, bpb))
                        {
                            DeleteDirectoryContents(GetSubdirectoryLocation(firstCluster, bpb), bpb);
                            FreeClusterChain(firstCluster, bpb);
                        }
                    }
                    else
                    {
                        FreeClusterChain(firstCluster, bpb);
                    }

                    // Delete the LFN entries belonging to this short name entry. They are resolved through the
                    // directory's cluster chain instead of by stepping back 32 bytes at a time.
                    foreach (var lfnOffset in GetLfNEntryOffsets(directory, offset, bpb, directoryIndex))
                    {
                        imageData[lfnOffset] = 0xE5;
                    }

                    // Mark short name entry as deleted
                    imageData[offset] = 0xE5;

                    return;
                }
            }

            var availableEntries = new List<string>();
            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];
                if (firstByte == 0x00)
                    break;
                if (IsDeletedEntry(firstByte)) continue;
                if (IsLfNEntry(entry)) continue;
                if ((entry[11] & 0x08) != 0) continue;
                var entryName = DecodeEntryName(entry);
                if (entryName != "." && entryName != "..")
                    availableEntries.Add(entryName);
            }
            throw new FileNotFoundException($"Entry '{name}' not found. Available entries: [{string.Join(", ", availableEntries)}]");
        }

        private void RenameEntryInternal(DirectoryLocation directory, string oldName, string newName, Bpb bpb)
        {
            var imageData = _imageData!;
            var directoryIndex = CreateDirectoryEntryIndex(directory, bpb);

            System.Diagnostics.Debug.WriteLine($"RenameEntryInternal: renaming '{oldName}' to '{newName}' in directory starting at sector {directory.StartSector}");

            // Reject a rename onto an existing name (matching readable names or existing short aliases), while never
            // treating the entry currently being renamed as a collision with itself.
            ThrowIfNameCollision(directory, newName, bpb, ignoreName: oldName);

            // Find and rename the entry
            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];

                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte))
                    continue;

                if (IsLfNEntry(entry))
                    continue;

                if ((entry[11] & 0x08) != 0)
                    continue;

                var entryName = DecodeEntryName(entry);
                var longName = ReadLongFileName(directory, offset, bpb, directoryIndex);
                var compareName = longName ?? entryName;

                if (compareName.Equals(oldName, StringComparison.OrdinalIgnoreCase))
                {
                    // Collect the existing LFN entries through the directory's cluster chain
                    var lfnOffsets = GetLfNEntryOffsets(directory, offset, bpb, directoryIndex);
                    int lfnCount = lfnOffsets.Count;

                    // Calculate the final alias before deciding how many LFN slots preserve the requested name.
                    var takenShortNames = CollectShortNames(directory, bpb);
                    takenShortNames.Remove(entryName);
                    var newShortName = GenerateUniqueShortName(newName, takenShortNames);
                    int newLfnCount = GetRequiredLfnEntryCount(newName, newShortName);

                    if (newLfnCount != lfnCount)
                    {
                        throw new IOException($"Renaming '{oldName}' to '{newName}' would change the number of directory entries required. This operation is not supported. Delete and re-create the entry instead.");
                    }

                    if (newLfnCount > 0)
                    {
                        // Update LFN entries and short name
                        var shortNameBytes = EncodeShortNameBytes(newShortName);
                        WriteLfNEntries(lfnOffsets, newName, shortNameBytes, newLfnCount);

                        // Update short name entry
                        var entryBuffer = new byte[32];
                        entry.CopyTo(entryBuffer);
                        for (int i = 0; i < shortNameBytes.Length; i++)
                        {
                            entryBuffer[i] = shortNameBytes[i];
                        }
                        entryBuffer.AsSpan().CopyTo(imageData.AsSpan(offset, 32));
                    }
                    else
                    {
                        // No LFN - just update the short name

                        // Clear old LFN entries if any
                        foreach (var lfnOffset in lfnOffsets)
                        {
                            imageData[lfnOffset] = 0xE5;
                        }

                        // Update short name entry
                        var entryBuffer = new byte[32];
                        entry.CopyTo(entryBuffer);
                        var shortNameBytes = EncodeShortNameBytes(newShortName);
                        for (int i = 0; i < shortNameBytes.Length; i++)
                        {
                            entryBuffer[i] = shortNameBytes[i];
                        }
                        entryBuffer.AsSpan().CopyTo(imageData.AsSpan(offset, 32));
                    }

                    System.Diagnostics.Debug.WriteLine($"  Renamed '{oldName}' to '{newName}'");
                    return;
                }
            }

            throw new FileNotFoundException($"Entry '{oldName}' not found.");
        }

        private void FreeClusterChain(uint firstCluster, Bpb bpb)
        {
            if (!IsDataCluster(firstCluster, bpb))
                return;

            foreach (var cluster in EnumerateClusterChain(firstCluster, bpb).ToList())
            {
                SetFatEntry(cluster, 0, bpb);
                _nextFreeCluster = Math.Min(_nextFreeCluster, cluster);
            }
        }

        private void DeleteDirectoryContents(DirectoryLocation directory, Bpb bpb)
        {
            var imageData = _imageData!;

            foreach (var offset in EnumerateDirectoryEntryOffsets(directory, bpb))
            {
                var entry = new ReadOnlySpan<byte>(imageData, offset, 32);
                var firstByte = entry[0];
                if (firstByte == 0x00)
                    break;

                if (IsDeletedEntry(firstByte))
                    continue;

                if ((entry[11] & 0x08) != 0)
                    continue;

                var entryName = DecodeEntryName(entry);
                if (entryName == "." || entryName == "..")
                    continue;

                var firstCluster = GetFirstCluster(entry);
                if (IsDirectoryEntry(entry))
                {
                    if (IsDataCluster(firstCluster, bpb))
                    {
                        DeleteDirectoryContents(GetSubdirectoryLocation(firstCluster, bpb), bpb);
                        FreeClusterChain(firstCluster, bpb);
                    }
                }
                else
                {
                    FreeClusterChain(firstCluster, bpb);
                }

                imageData[offset] = 0xE5;
            }
        }

        private uint GetNextCluster(uint currentCluster, Bpb bpb)
        {
            // Calculate FAT entry offset (FAT12 uses 1.5 bytes per entry, FAT16 uses 2 bytes)
            var fatStartSector = _partitionStartSector + bpb.ReservedSectors;
            var fatOffset = (int)(fatStartSector * bpb.BytesPerSector);
            var sectorsPerFat = bpb.SectorsPerFat == 0 ? bpb.SectorsPerFat16 : bpb.SectorsPerFat;
            var fatSizeBytes = (int)(sectorsPerFat * bpb.BytesPerSector);

            System.Diagnostics.Debug.WriteLine($"    GetNextCluster: cluster={currentCluster}, fatStartSector={fatStartSector}, fatOffset={fatOffset}");

            // For FAT12: each entry is 1.5 bytes
            if (IsFat12(bpb))
            {
                var entryOffset = (int)(currentCluster * 3 / 2);
                var fatEntryStart = fatOffset + entryOffset;

                if (fatEntryStart + 2 > _imageData!.Length || entryOffset + 2 > fatSizeBytes)
                {
                    System.Diagnostics.Debug.WriteLine($"    FAT12: out of bounds, returning 0");
                    return 0;
                }

                var fatValue = (ushort)(_imageData[fatEntryStart] | (_imageData[fatEntryStart + 1] << 8));
                System.Diagnostics.Debug.WriteLine($"    FAT12: entryOffset={entryOffset}, fatEntryStart={fatEntryStart}, rawValue=0x{fatValue:X4}");

                if (currentCluster % 2 == 0)
                {
                    fatValue &= 0x0FFF;
                }
                else
                {
                    fatValue >>= 4;
                }

                System.Diagnostics.Debug.WriteLine($"    FAT12: final value=0x{fatValue:X4}");
                return (uint)fatValue;
            }
            else
            {
                // FAT16: each entry is 2 bytes
                var entryOffset = (int)(currentCluster * 2);
                var fatEntryStart = fatOffset + entryOffset;

                if (fatEntryStart + 2 > _imageData!.Length || entryOffset + 2 > fatSizeBytes)
                {
                    System.Diagnostics.Debug.WriteLine($"    FAT16: out of bounds, returning 0");
                    return 0;
                }

                var fatValue = BitConverter.ToUInt16(_imageData.AsSpan(fatEntryStart, 2));
                System.Diagnostics.Debug.WriteLine($"    FAT16: entryOffset={entryOffset}, fatEntryStart={fatEntryStart}, value=0x{fatValue:X4}");
                return (uint)fatValue;
            }
        }

        public enum SectorType
        {
            BootSector,
            PartitionTable,
            FatTable,
            RootDirectory,
            Allocated,
            Free,
            Reserved
        }

        public class SectorMapInfo
        {
            public SectorType[] SectorTypes { get; set; } = Array.Empty<SectorType>();
            public int TotalSectors { get; set; }
            public int AllocatedSectors { get; set; }
            public int FreeSectors { get; set; }
            public int TotalAllocatedSectors { get; set; }
            public int TotalFreeSectors { get; set; }
            public int MaxSectorsToShow { get; set; } = 50000;
            public bool HasPartition { get; set; }
            public uint PartitionStartSector { get; set; }
            public uint BytesPerSector { get; set; } = 512;
            public byte SectorsPerCluster { get; set; }
        }

        public class ClusterMapInfo
        {
            public SectorType[] ClusterTypes { get; set; } = Array.Empty<SectorType>();
            public int TotalClusters { get; set; }
            public int AllocatedClusters { get; set; }
            public int FreeClusters { get; set; }
            public int TotalAllocatedClusters { get; set; }
            public int TotalFreeClusters { get; set; }
            public int MaxClustersToShow { get; set; } = 10000;
            public bool HasPartition { get; set; }
            public uint PartitionStartSector { get; set; }
            public uint BytesPerSector { get; set; } = 512;
            public byte SectorsPerCluster { get; set; }
            public int TotalSectors { get; set; }
        }

        public enum FatType
        {
            Fat12,
            Fat16,
            Fat32
        }

        /// <summary>
        /// Gets the FAT filesystem type of the loaded image, or null if not loaded.
        /// </summary>
        public FatType? FilesystemType => _fatType;

        private readonly struct DirectoryLocation(uint startSector, int numSectors, uint firstCluster)
        {
            public uint StartSector { get; } = startSector;
            public int NumSectors { get; } = numSectors;
            public uint FirstCluster { get; } = firstCluster;
        }

        private struct Bpb
        {
            public uint BytesPerSector { get; set; }
            public byte SectorsPerCluster { get; set; }
            public uint ReservedSectors { get; set; }
            public byte NumFats { get; set; }
            public uint RootDirEntries { get; set; }
            public uint TotalSectors16 { get; set; }
            public byte MediaDescriptor { get; set; }
            public uint SectorsPerFat16 { get; set; }
            public uint SectorsPerTrack { get; set; }
            public uint HeadsPerCylinder { get; set; }
            public uint HiddenSectors { get; set; }
            public uint TotalSectors32 { get; set; }
            public uint SectorsPerFat { get; set; }
            public uint ClusterCount { get; set; }
        }

        /// <summary>
        /// Creates a new blank FAT12 disk image with the specified size.
        /// </summary>
        /// <param name="imageSize">Total size of the image in bytes (must be a multiple of 512).</param>
        /// <param name="volumeLabel">Optional volume label (max 11 characters).</param>
        public void CreateBlankImage(long imageSize, string volumeLabel = "")
        {
            CreateBlankFloppy(imageSize, volumeLabel);
        }

        /// <summary>
        /// Creates a new blank FAT16 (or, for small geometries, FAT12) hard disk image with an MBR partition table.
        /// The filesystem type is derived from the resulting cluster count so sizing, reserved-entry initialization,
        /// the MBR partition type and the reported <see cref="FilesystemType"/> all agree, and reopening classifies
        /// the same image with the identical type.
        /// </summary>
        /// <param name="cylinders">Number of cylinders (1-16383).</param>
        /// <param name="heads">Number of heads per cylinder (1-255).</param>
        /// <param name="sectorsPerTrack">Number of sectors per track (1-255).</param>
        /// <param name="volumeLabel">Optional volume label (max 11 characters).</param>
        public void CreateHardDiskImage(uint cylinders, uint heads, uint sectorsPerTrack, string volumeLabel = "")
        {
            if (cylinders == 0 || cylinders > 16383)
                throw new ArgumentException("Cylinders must be between 1 and 16383.");
            if (heads == 0 || heads > 255)
                throw new ArgumentException("Heads must be between 1 and 255.");
            if (sectorsPerTrack == 0 || sectorsPerTrack > 255)
                throw new ArgumentException("Sectors per track must be between 1 and 255.");

            if (!string.IsNullOrEmpty(volumeLabel) && volumeLabel.Length > 11)
                volumeLabel = volumeLabel.Substring(0, 11);

            const uint bytesPerSector = 512;
            long imageSize = (long)cylinders * heads * sectorsPerTrack * bytesPerSector;
            _imageData = new byte[imageSize];
            _partitionStartSector = 63; // Standard: first partition starts at sector 63
            BytesPerSector = bytesPerSector;

            uint totalSectors = cylinders * heads * sectorsPerTrack;
            uint partitionSectors = totalSectors - _partitionStartSector;

            // Derive the geometry exactly as the boot sector will describe it, then classify the filesystem from the
            // data-cluster count using the same thresholds <see cref="GetFatType"/> applies when the image is reopened.
            byte sectorsPerCluster = GetSectorsPerClusterForFat16(partitionSectors);
            uint reservedSectors = 32;
            byte numFats = 2;
            uint rootDirEntries = 512;
            uint sectorsPerFat = CalculateFat16Sectors(partitionSectors, sectorsPerCluster, reservedSectors, numFats, rootDirEntries);

            var fatType = ClassifyHardDisk(partitionSectors, sectorsPerCluster, reservedSectors, numFats, rootDirEntries, sectorsPerFat);
            if (fatType == FatType.Fat32)
                throw new ArgumentException("The requested geometry yields too many clusters for the supported FAT12/FAT16 formats.");

            CreateMbr(_imageData.AsSpan(0, 512), cylinders, heads, sectorsPerTrack, GetPartitionType(fatType, totalSectors));
            var bpb = CreateHardDiskBootSector(_imageData.AsSpan((int)(_partitionStartSector * bytesPerSector), 512), partitionSectors, heads, sectorsPerTrack);
            InitializeHardDiskFileTables(bpb, _partitionStartSector, fatType, volumeLabel);

            _isLoaded = true;
            _fatType = fatType;
            VolumeLabel = volumeLabel;
            FilesAndFolders.Clear();
        }

        /// <summary>
        /// Computes the data-cluster count for a hard-disk geometry using the identical arithmetic to
        /// <see cref="ParseBpb"/>, then classifies it with <see cref="GetFatType"/> so creation and reopening agree.
        /// </summary>
        private FatType ClassifyHardDisk(uint partitionSectors, byte sectorsPerCluster, uint reservedSectors, byte numFats, uint rootDirEntries, uint sectorsPerFat)
        {
            uint rootDirSectors = ((rootDirEntries * 32) + (512 - 1)) / 512;
            uint dataAreaStart = reservedSectors + ((uint)numFats * sectorsPerFat) + rootDirSectors;
            uint dataSectors = partitionSectors > dataAreaStart ? partitionSectors - dataAreaStart : 0;
            uint clusterCount = sectorsPerCluster == 0 ? 0 : dataSectors / sectorsPerCluster;

            return GetFatType(new Bpb { ClusterCount = clusterCount });
        }

        /// <summary>
        /// Returns the MBR partition type byte matching the filesystem that will actually be written.
        /// </summary>
        private static byte GetPartitionType(FatType fatType, uint totalSectors) => fatType switch
        {
            FatType.Fat12 => 0x01,
            _ => totalSectors > 65536 ? (byte)0x0E : (byte)0x06,
        };

        private void CreateMbr(Span<byte> mbr, uint cylinders, uint heads, uint sectorsPerTrack, byte partitionType)
        {
            // MBR boot code (446 bytes) - simple NOPs with a message
            for (int i = 0; i < 3; i++) mbr[i] = 0xEB; // JMP instruction

            // Partition table starts at offset 446
            // Create one primary partition spanning the entire disk

            var partitionEntry = mbr.Slice(446, 16);

            // Boot indicator (0x80 = active/bootable)
            partitionEntry[0] = 0x80;

            // CHS start location: head=0, sector=1, cylinder=0
            partitionEntry[1] = 0x00; // Head
            partitionEntry[2] = 0x01; // Sector (high 2 bits of cyl | sector)
            partitionEntry[3] = 0x00; // Cylinder

            // Partition type supplied by the caller so it always matches the filesystem actually written.
            partitionEntry[4] = partitionType;

            // CHS end location
            byte endHead = (byte)(heads - 1);
            byte endSector = (byte)(0x3F | (((cylinders - 1) >> 2) & 0xC0));
            byte endCylinder = (byte)((cylinders - 1) & 0x3F);
            partitionEntry[5] = endHead;
            partitionEntry[6] = endSector;
            partitionEntry[7] = endCylinder;

            // Starting LBA sector (little-endian, 4 bytes)
            uint startLba = 63;
            partitionEntry[8] = (byte)(startLba & 0xFF);
            partitionEntry[9] = (byte)((startLba >> 8) & 0xFF);
            partitionEntry[10] = (byte)((startLba >> 16) & 0xFF);
            partitionEntry[11] = (byte)((startLba >> 24) & 0xFF);

            // Partition size in sectors (little-endian, 4 bytes)
            uint sectorCount = cylinders * heads * sectorsPerTrack - startLba;
            partitionEntry[12] = (byte)(sectorCount & 0xFF);
            partitionEntry[13] = (byte)((sectorCount >> 8) & 0xFF);
            partitionEntry[14] = (byte)((sectorCount >> 16) & 0xFF);
            partitionEntry[15] = (byte)((sectorCount >> 24) & 0xFF);

            // MBR signature at offset 510-511
            mbr[510] = 0x55;
            mbr[511] = 0xAA;
        }

        private Bpb CreateHardDiskBootSector(Span<byte> bootSector, uint partitionSectors, uint heads, uint sectorsPerTrack)
        {
            // Calculate FAT parameters (the BPB layout is identical for FAT12 and FAT16 hard disks)
            byte sectorsPerCluster = GetSectorsPerClusterForFat16(partitionSectors);
            uint reservedSectors = 32; // Standard for FAT16 hard disks
            byte numFats = 2;
            uint rootDirEntries = 512; // Standard for FAT16

            uint bytesPerSector = 512;
            uint sectorsPerFat = CalculateFat16Sectors(partitionSectors, sectorsPerCluster, reservedSectors, numFats, rootDirEntries);

            // Build boot sector
            // Jump instruction to skip BPB
            bootSector[0] = 0xEB;
            bootSector[1] = 0x76; // Jump offset (to boot code)
            bootSector[2] = 0x90; // NOP

            // OEM ID (8 bytes) - "MSDOS5.0" for FAT16
            var oemBytes = System.Text.Encoding.ASCII.GetBytes("MSDOS5.0");
            for (int i = 0; i < Math.Min(oemBytes.Length, 8); i++) bootSector[3 + i] = oemBytes[i];

            // Bytes per sector (offset 11, 2 bytes)
            bootSector[11] = (byte)(bytesPerSector & 0xFF);
            bootSector[12] = (byte)((bytesPerSector >> 8) & 0xFF);

            // Sectors per cluster (offset 13, 1 byte)
            bootSector[13] = sectorsPerCluster;

            // Reserved sectors (offset 14, 2 bytes)
            bootSector[14] = (byte)(reservedSectors & 0xFF);
            bootSector[15] = (byte)((reservedSectors >> 8) & 0xFF);

            // Number of FATs (offset 16, 1 byte)
            bootSector[16] = numFats;

            // Root directory entries (offset 17, 2 bytes)
            bootSector[17] = (byte)(rootDirEntries & 0xFF);
            bootSector[18] = (byte)((rootDirEntries >> 8) & 0xFF);

            // Total sectors (16-bit, offset 19, 2 bytes) - for FAT16 <= 32MB
            uint totalSectors16 = partitionSectors <= 65535 ? partitionSectors : 0;
            bootSector[19] = (byte)(totalSectors16 & 0xFF);
            bootSector[20] = (byte)((totalSectors16 >> 8) & 0xFF);

            // Media descriptor (offset 21, 1 byte) - 0xF8 for hard disk
            bootSector[21] = 0xF8;

            // Sectors per FAT (16-bit, offset 22, 2 bytes)
            bootSector[22] = (byte)(sectorsPerFat & 0xFF);
            bootSector[23] = (byte)((sectorsPerFat >> 8) & 0xFF);

            // Sectors per track (offset 24, 2 bytes)
            bootSector[24] = (byte)(sectorsPerTrack & 0xFF);
            bootSector[25] = (byte)((sectorsPerTrack >> 8) & 0xFF);

            // Heads per cylinder (offset 26, 2 bytes)
            bootSector[26] = (byte)(heads & 0xFF);
            bootSector[27] = (byte)((heads >> 8) & 0xFF);

            // Hidden sectors (offset 28, 4 bytes) - sectors before this partition
            uint hiddenSectors = _partitionStartSector;
            bootSector[28] = (byte)(hiddenSectors & 0xFF);
            bootSector[29] = (byte)((hiddenSectors >> 8) & 0xFF);
            bootSector[30] = (byte)((hiddenSectors >> 16) & 0xFF);
            bootSector[31] = (byte)((hiddenSectors >> 24) & 0xFF);

            // Total sectors (32-bit, offset 32, 4 bytes) - for >32MB partitions
            bootSector[32] = (byte)(partitionSectors & 0xFF);
            bootSector[33] = (byte)((partitionSectors >> 8) & 0xFF);
            bootSector[34] = (byte)((partitionSectors >> 16) & 0xFF);
            bootSector[35] = (byte)((partitionSectors >> 24) & 0xFF);

            // Boot signature (offset 510, 2 bytes)
            bootSector[510] = 0x55;
            bootSector[511] = 0xAA;

            // Return BPB struct for later use
            return new Bpb
            {
                BytesPerSector = 512,
                SectorsPerCluster = sectorsPerCluster,
                ReservedSectors = reservedSectors,
                NumFats = numFats,
                RootDirEntries = rootDirEntries,
                SectorsPerFat16 = sectorsPerFat,
                SectorsPerTrack = sectorsPerTrack,
                HeadsPerCylinder = heads,
                TotalSectors32 = partitionSectors
            };
        }

        private byte GetSectorsPerClusterForFat16(uint totalSectors)
        {
            // Choose sectors per cluster for FAT16 based on partition size
            if (totalSectors <= 32768) return 4;   // Up to ~16MB
            if (totalSectors <= 65536) return 8;   // Up to ~32MB
            if (totalSectors <= 131072) return 16; // Up to ~64MB
            if (totalSectors <= 262144) return 32; // Up to ~128MB
            return 64;                              // Larger partitions
        }

        private uint CalculateFat16Sectors(uint totalSectors, byte sectorsPerCluster, uint reservedSectors, byte numFats, uint rootDirEntries)
        {
            return ComputeSectorsPerFat(totalSectors, sectorsPerCluster, reservedSectors, numFats, rootDirEntries, 512);
        }

        /// <summary>
        /// Computes how many sectors each FAT copy needs by solving the circular dependency between
        /// the FAT size and the cluster count. The data-cluster count depends on how many sectors the
        /// FATs occupy, while the FAT size depends on the cluster count, so the scan starts at one
        /// sector per FAT and grows until the FAT is large enough to store every entry (the data
        /// clusters plus the two reserved entries, clusters 0 and 1) implied by its own size. The
        /// required size never increases as the FAT grows, so the first size that already fits is both
        /// correct and minimal, which guarantees the scan terminates and converges to a stable value.
        /// Entry width follows the same &lt; 4085 cluster-count threshold used by <see cref="GetFatType"/>
        /// so a freshly built image is later read back with the matching FAT12/FAT16 interpretation, and
        /// the total byte count is rounded up to whole sectors.
        /// </summary>
        private static uint ComputeSectorsPerFat(
            uint totalSectors,
            byte sectorsPerCluster,
            uint reservedSectors,
            byte numFats,
            uint rootDirEntries,
            uint bytesPerSector)
        {
            if (sectorsPerCluster == 0 || numFats == 0 || bytesPerSector == 0)
                return 1;

            var rootDirSectors = ((rootDirEntries * 32u) + (bytesPerSector - 1u)) / bytesPerSector;

            for (uint sectorsPerFat = 1; sectorsPerFat <= totalSectors; sectorsPerFat++)
            {
                var reservedOverhead = (ulong)reservedSectors + rootDirSectors + ((ulong)numFats * sectorsPerFat);
                var dataSectors = reservedOverhead >= totalSectors ? 0u : (uint)(totalSectors - reservedOverhead);
                var dataClusters = dataSectors / sectorsPerCluster;

                // Include the two reserved entries (clusters 0 and 1). FAT12 packs 12 bits per entry
                // (1.5 bytes); FAT16 uses a full 16-bit word (2 bytes).
                var entries = (ulong)dataClusters + 2u;
                var fatBytes = dataClusters < 4085
                    ? (entries * 3u + 1u) / 2u   // round 1.5 bytes/entry up to a whole byte
                    : entries * 2u;              // 2 bytes/entry

                var needed = (uint)((fatBytes + bytesPerSector - 1u) / bytesPerSector);
                if (needed == 0)
                    needed = 1;

                if (sectorsPerFat >= needed)
                    return sectorsPerFat;
            }

            return 1;
        }

        private void InitializeHardDiskFileTables(Bpb bpb, uint partitionStart, FatType fatType, string volumeLabel)
        {
            var imageData = _imageData!;
            uint bytesPerSector = bpb.BytesPerSector;
            byte numFats = bpb.NumFats;
            uint sectorsPerFat = bpb.SectorsPerFat16;
            const byte mediaDescriptor = 0xF8; // fixed hard-disk media byte written by CreateHardDiskBootSector

            // Initialize every FAT copy's reserved entries for the filesystem type that was actually chosen.
            for (byte fatNum = 0; fatNum < numFats; fatNum++)
            {
                uint fatStartSector = partitionStart + bpb.ReservedSectors + (fatNum * sectorsPerFat);
                int fatOffset = (int)(fatStartSector * bytesPerSector);

                if (fatType == FatType.Fat12)
                    WriteReservedFat12Entries(fatOffset, mediaDescriptor);
                else
                    WriteReservedFat16Entries(fatOffset, mediaDescriptor);
            }

            // Initialize root directory with volume label
            uint rootDirStartSector = partitionStart + bpb.ReservedSectors + ((uint)numFats * sectorsPerFat);
            uint rootDirOffset = rootDirStartSector * bytesPerSector;

            if (!string.IsNullOrEmpty(volumeLabel))
            {
                CreateVolumeLabelEntry(imageData.AsSpan((int)rootDirOffset), volumeLabel);
            }
        }

        private void CreateBlankFloppy(long imageSize, string volumeLabel)
        {
            if (imageSize <= 0 || imageSize % 512 != 0)
                throw new ArgumentException("Image size must be a positive multiple of 512 bytes.");

            if (!string.IsNullOrEmpty(volumeLabel) && volumeLabel.Length > 11)
                volumeLabel = volumeLabel.Substring(0, 11);

            _imageData = new byte[imageSize];
            _partitionStartSector = 0;
            BytesPerSector = 512;
            var totalSectors = (uint)(imageSize / 512);

            // Calculate FAT12 parameters
            uint bytesPerSector = 512;
            byte sectorsPerCluster = GetSectorsPerCluster(totalSectors);
            uint reservedSectors = 1; // Standard for FAT12 floppies
            byte numFats = 2;
            uint rootDirEntries = 224; // Standard for 360KB+ floppies
            uint sectorsPerFat = CalculateSectorsPerFat(totalSectors, sectorsPerCluster);
            uint sectorsPerTrack = 18; // Standard for high-density floppies
            uint headsPerCylinder = 2; // Standard for high-density floppies

            // Build boot sector
            var bootSector = _imageData.AsSpan(0, 512);

            // Jump instruction to skip BPB
            bootSector[0] = 0xEB;
            bootSector[1] = 0x58; // Jump offset
            bootSector[2] = 0x90; // NOP

            // OEM ID (8 bytes)
            var oemBytes = System.Text.Encoding.ASCII.GetBytes("MSDOS5.0");
            for (int i = 0; i < oemBytes.Length; i++) bootSector[3 + i] = oemBytes[i];

            // Bytes per sector (offset 11, 2 bytes)
            bootSector[11] = (byte)(bytesPerSector & 0xFF);
            bootSector[12] = (byte)((bytesPerSector >> 8) & 0xFF);

            // Sectors per cluster (offset 13, 1 byte)
            bootSector[13] = sectorsPerCluster;

            // Reserved sectors (offset 14, 2 bytes)
            bootSector[14] = (byte)(reservedSectors & 0xFF);
            bootSector[15] = (byte)((reservedSectors >> 8) & 0xFF);

            // Number of FATs (offset 16, 1 byte)
            bootSector[16] = numFats;

            // Root directory entries (offset 17, 2 bytes)
            bootSector[17] = (byte)(rootDirEntries & 0xFF);
            bootSector[18] = (byte)((rootDirEntries >> 8) & 0xFF);

            // Total sectors (16-bit, offset 19, 2 bytes) - set to 0 for >32768 sectors
            bootSector[19] = 0x00;
            bootSector[20] = 0x00;

            // Media descriptor (offset 21, 1 byte) - 0xF8 for 1.44MB floppy
            bootSector[21] = 0xF8;

            // Sectors per FAT (16-bit, offset 22, 2 bytes)
            bootSector[22] = (byte)(sectorsPerFat & 0xFF);
            bootSector[23] = (byte)((sectorsPerFat >> 8) & 0xFF);

            // Sectors per track (offset 24, 2 bytes)
            bootSector[24] = (byte)(sectorsPerTrack & 0xFF);
            bootSector[25] = (byte)((sectorsPerTrack >> 8) & 0xFF);

            // Heads per cylinder (offset 26, 2 bytes)
            bootSector[26] = (byte)(headsPerCylinder & 0xFF);
            bootSector[27] = (byte)((headsPerCylinder >> 8) & 0xFF);

            // Hidden sectors (offset 28, 4 bytes)
            bootSector[28] = 0x00;
            bootSector[29] = 0x00;
            bootSector[30] = 0x00;
            bootSector[31] = 0x00;

            // Total sectors (32-bit, offset 32, 4 bytes)
            bootSector[32] = (byte)(totalSectors & 0xFF);
            bootSector[33] = (byte)((totalSectors >> 8) & 0xFF);
            bootSector[34] = (byte)((totalSectors >> 16) & 0xFF);
            bootSector[35] = (byte)((totalSectors >> 24) & 0xFF);

            // Boot code (offset 63, 448 bytes) - NOPs
            // Already zeroed

            // Boot signature (offset 510, 2 bytes)
            bootSector[510] = 0x55;
            bootSector[511] = 0xAA;

            // Initialize FATs
            InitializeFats(sectorsPerFat, reservedSectors, numFats, bytesPerSector, bootSector[21]);

            // Initialize root directory
            InitializeRootDirectory(rootDirEntries, reservedSectors, numFats, sectorsPerFat, bytesPerSector, volumeLabel);

            _isLoaded = true;
            _fatType = FatType.Fat12;
            VolumeLabel = volumeLabel;
            FilesAndFolders.Clear();
        }

        private byte GetSectorsPerCluster(uint totalSectors)
        {
            // Choose sectors per cluster based on total size
            // Aim for reasonable cluster count for FAT12 (< 4085 clusters)
            if (totalSectors <= 306) // ~160KB
                return 1;
            if (totalSectors <= 720) // ~360KB
                return 1;
            if (totalSectors <= 1440) // ~720KB
                return 1;
            if (totalSectors <= 2880) // ~1.44MB
                return 1;
            return 2; // ~2.88MB
        }

        private uint CalculateSectorsPerFat(uint totalSectors, byte sectorsPerCluster)
        {
            const uint reservedSectors = 1;  // Standard for FAT12 floppies
            const byte numFats = 2;
            const uint rootDirEntries = 224; // Standard for 360KB+ floppies
            const uint bytesPerSector = 512;

            return ComputeSectorsPerFat(totalSectors, sectorsPerCluster, reservedSectors, numFats, rootDirEntries, bytesPerSector);
        }

        private void InitializeFats(uint sectorsPerFat, uint reservedSectors, byte numFats, uint bytesPerSector, byte mediaDescriptor)
        {
            var imageData = _imageData!;
            for (byte fatNum = 0; fatNum < numFats; fatNum++)
            {
                uint fatStart = reservedSectors + (fatNum * sectorsPerFat);
                uint fatOffset = fatStart * bytesPerSector;

                // FAT12 reserved entries:
                // cluster 0 = media descriptor + 0xF high bits
                // cluster 1 = reserved/end-of-chain marker
                imageData[fatOffset] = mediaDescriptor;
                imageData[fatOffset + 1] = 0xFF;
                imageData[fatOffset + 2] = 0xFF;
            }
        }

        /// <summary>
        /// Writes the two reserved FAT16 entries at the start of a FAT copy so that image creation
        /// and formatting can never diverge. Entry[0] holds the media descriptor with its high byte
        /// forced to 0xFF (e.g. 0xF8 -> 0xFFF8); entry[1] is the reserved end-of-chain marker 0xFFFF.
        /// Data cluster 2 (entry[2]) is deliberately left untouched so it stays free for allocation.
        /// </summary>
        private void WriteReservedFat16Entries(int fatOffset, byte mediaDescriptor)
        {
            var imageData = _imageData!;

            // entry[0] = 0xFF00 | media descriptor
            imageData[fatOffset] = mediaDescriptor;
            imageData[fatOffset + 1] = 0xFF;

            // entry[1] = 0xFFFF (reserved / end-of-chain)
            imageData[fatOffset + 2] = 0xFF;
            imageData[fatOffset + 3] = 0xFF;
        }

        /// <summary>
        /// Writes the two reserved FAT12 entries at the start of a FAT copy: entry[0] carries the media descriptor and
        /// entry[1] is an end-of-chain marker, packed as the three bytes [media, 0xFF, 0xFF]. The byte after them is left
        /// zero so data cluster 2 (which occupies that following byte pair under FAT12's 1.5-byte packing) stays free.
        /// </summary>
        private void WriteReservedFat12Entries(int fatOffset, byte mediaDescriptor)
        {
            var imageData = _imageData!;

            imageData[fatOffset] = mediaDescriptor;
            imageData[fatOffset + 1] = 0xFF;
            imageData[fatOffset + 2] = 0xFF;
        }

        private void InitializeRootDirectory(uint rootDirEntries, uint reservedSectors, byte numFats, uint sectorsPerFat, uint bytesPerSector, string volumeLabel)
        {
            uint rootDirStart = reservedSectors + (numFats * sectorsPerFat);
            uint rootDirOffset = rootDirStart * bytesPerSector;

            // Add volume label if specified
            if (!string.IsNullOrEmpty(volumeLabel))
            {
                CreateVolumeLabelEntry(_imageData.AsSpan((int)rootDirOffset), volumeLabel);
            }
        }

        private void CreateVolumeLabelEntry(Span<byte> entry, string label)
        {
            if (label.Length > 11)
                label = label.Substring(0, 11);

            // Pad label with spaces
            var paddedLabel = label.PadRight(11);
            var labelBytes = System.Text.Encoding.ASCII.GetBytes(paddedLabel);

            // Write name (8 bytes) and extension (3 bytes)
            for (int i = 0; i < 11; i++) entry[i] = labelBytes[i];

            // Attribute: volume label (0x08)
            entry[11] = 0x08;

            // Remaining fields are zeroed (reserved, time, date, clusters, size)
        }

        /// <summary>
        /// Formats the currently loaded disk image by clearing the FAT and root directory.
        /// </summary>
        public void FormatImage()
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("Image must be opened before formatting.");

            // The helper reparses exactly once; a non-loaded result is converted to the format-specific failure below.
            RunImageTransaction(
                () =>
                {
                    var partitionByteOffset = _partitionStartSector * BytesPerSector;
                    var bootSectorSpan = new ReadOnlySpan<byte>(_imageData, (int)partitionByteOffset, 512);
                    var bpb = ParseBpb(bootSectorSpan);

                    // 1. Clear FAT and Root Directory
                    var fatStartOffset = (int)((_partitionStartSector + bpb.ReservedSectors) * bpb.BytesPerSector);
                    var fatSizeBytes = (int)(bpb.NumFats * bpb.SectorsPerFat * bpb.BytesPerSector);

                    var rootDirStartOffset = fatStartOffset + fatSizeBytes;
                    var rootDirSectors = ((bpb.RootDirEntries * 32) + (bpb.BytesPerSector - 1)) / bpb.BytesPerSector;
                    var rootDirSizeBytes = (int)(rootDirSectors * bpb.BytesPerSector);

                    if (fatStartOffset + fatSizeBytes + rootDirSizeBytes > _imageData.Length)
                        throw new InvalidOperationException("Calculated FAT/Root Directory size exceeds image capacity.");

                    Array.Clear(_imageData, fatStartOffset, fatSizeBytes + rootDirSizeBytes);

                    // 2. Re-initialize FAT Reserved Clusters at the partition's boot-sector offset.
                    for (byte fatNum = 0; fatNum < bpb.NumFats; fatNum++)
                    {
                        var currentFatOffset = fatStartOffset + (int)(fatNum * bpb.SectorsPerFat * bpb.BytesPerSector);

                        if (IsFat12(bpb))
                        {
                            _imageData[currentFatOffset] = bpb.MediaDescriptor;
                            _imageData[currentFatOffset + 1] = 0xFF;
                            _imageData[currentFatOffset + 2] = 0xFF;
                        }
                        else
                        {
                            // Reserved FAT16 entries (clusters 0 and 1); data cluster 2 stays free.
                            WriteReservedFat16Entries(currentFatOffset, bpb.MediaDescriptor);
                        }
                    }

                    // 3. Re-create Volume Label entry if it existed
                    if (!string.IsNullOrEmpty(VolumeLabel))
                        CreateVolumeLabelEntry(_imageData.AsSpan(rootDirStartOffset), VolumeLabel);
                },
                result => result == ParseResult.Loaded
                    ? true
                    : throw new InvalidOperationException("Formatting produced an invalid FAT filesystem."));
        }

        private sealed class OperationProgressTracker(string rootFolderPath, long totalBytes, IProgress<OperationProgress>? progress)
        {
            private readonly string _rootFolderPath = rootFolderPath;
            private readonly long _totalBytes = totalBytes;
            private readonly IProgress<OperationProgress>? _progress = progress;
            private long _processedBytes;

            public void ReportCurrent(string filePath)
            {
                _progress?.Report(new OperationProgress(_processedBytes, _totalBytes, Path.GetRelativePath(_rootFolderPath, filePath)));
            }

            public void Advance(long fileSize, string filePath)
            {
                _processedBytes = Math.Min(_processedBytes + fileSize, _totalBytes);
                _progress?.Report(new OperationProgress(_processedBytes, _totalBytes, Path.GetRelativePath(_rootFolderPath, filePath)));
            }

            public void ReportCompleted()
            {
                _progress?.Report(new OperationProgress(_totalBytes, _totalBytes, string.Empty));
            }
        }

        /// <summary>
        /// Returns a copy of the current image data.
        /// </summary>
        public byte[]? GetImageData()
        {
            if (_imageData == null)
                return null;
            return (byte[])_imageData.Clone();
        }

        /// <summary>
        /// Returns a 512-byte copy of the loaded image's boot sector without cloning
        /// the entire image. The byte offset comes from <see cref="GetBootSectorOffset"/>.
        /// </summary>
        public byte[] GetBootSector()
        {
            if (_imageData == null)
                throw new InvalidOperationException("No image data loaded.");

            var offset = GetBootSectorOffset();
            var bootSector = new byte[512];
            Array.Copy(_imageData, offset, bootSector, 0, bootSector.Length);
            return bootSector;
        }

        /// <summary>
        /// Returns the partition start sector (0 for raw FAT images, >0 for partitioned images).
        /// </summary>
        public uint GetPartitionStartSector()
        {
            return _partitionStartSector;
        }

        /// <summary>
        /// Returns the byte offset of the loaded image's boot sector. This is the offset the UI should use when
        /// reading or updating boot-sector bytes; it accounts for the BPB sector size and the MBR partition start.
        /// </summary>
        public int GetBootSectorOffset()
        {
            if (_imageData == null)
                throw new InvalidOperationException("No image data loaded.");

            var offset = (long)_partitionStartSector * BytesPerSector;
            if (offset < 0 || offset + 512 > _imageData.Length)
                throw new InvalidOperationException("Boot sector offset is outside the image.");

            return checked((int)offset);
        }

        /// <summary>
        /// Updates the boot sector at the specified byte offset.
        /// </summary>
        /// <param name="offset">Byte offset where the boot sector starts.</param>
        /// <param name="bootSector">The 512-byte boot sector data.</param>
        public void UpdateBootSector(int offset, byte[] bootSector)
        {
            if (_imageData == null || !_isLoaded)
                throw new InvalidOperationException("No image data loaded.");
            if (bootSector == null || bootSector.Length != 512)
                throw new ArgumentException("Boot sector must be exactly 512 bytes.", nameof(bootSector));

            var expectedOffset = checked((int)((long)_partitionStartSector * BytesPerSector));
            if (offset != expectedOffset || offset < 0 || offset + 512 > _imageData.Length)
                throw new ArgumentOutOfRangeException(nameof(offset), "Offset is not the loaded image's boot sector.");

            // Parse into a candidate image first. The bytes and every derived field are restored if the edited
            // sector is invalid, so a rejected edit never leaves a half-updated worker or an unreadable image.
            RunImageTransaction(
                () => Array.Copy(bootSector, 0, _imageData, offset, 512),
                result =>
                {
                    if (result != ParseResult.Loaded || (long)_partitionStartSector * BytesPerSector != offset)
                        throw new ArgumentException("The supplied boot sector is not a valid FAT12/FAT16 boot sector for this image.", nameof(bootSector));

                    return true;
                },
                ex =>
                {
                    if (ex is ArgumentException)
                        return;

                    throw new ArgumentException("The supplied boot sector could not be applied to this image.", nameof(bootSector), ex);
                });
        }

        /// <summary>
        /// Analyzes the disk image and returns sector map information.
        /// </summary>
        public SectorMapInfo GetSectorMap()
        {
            var info = new SectorMapInfo();

            if (_imageData == null || !_isLoaded)
                return info;

            info.HasPartition = _partitionStartSector > 0;
            info.PartitionStartSector = _partitionStartSector;

            if (_fatType == null)
            {
                var rawSectors = (_imageData.Length + 511) / 512;
                info.TotalSectors = rawSectors;
                info.BytesPerSector = 512;
                info.SectorTypes = new SectorType[Math.Min(rawSectors, info.MaxSectorsToShow)];
                Array.Fill(info.SectorTypes, SectorType.Free);
                info.FreeSectors = info.SectorTypes.Length;
                info.TotalFreeSectors = rawSectors;
                return info;
            }

            var bootSectorOffset = (long)_partitionStartSector * BytesPerSector;
            if (bootSectorOffset + 512 > _imageData.Length)
                return info;

            var bootSector = new ReadOnlySpan<byte>(_imageData, (int)bootSectorOffset, 512);
            if (!IsFatBootSector(bootSector))
                return info;

            var bpb = ParseBpb(bootSector);
            var bytesPerSector = bpb.BytesPerSector;
            var totalSectors = (uint)((_imageData.Length + (long)bytesPerSector - 1) / bytesPerSector);

            info.TotalSectors = (int)totalSectors;
            info.BytesPerSector = bytesPerSector;
            info.SectorsPerCluster = bpb.SectorsPerCluster;
            info.SectorTypes = new SectorType[(int)Math.Min(totalSectors, (uint)info.MaxSectorsToShow)];
            Array.Fill(info.SectorTypes, SectorType.Reserved);

            // Sector 0 is the MBR for a partitioned image and the boot sector for a raw filesystem.
            info.SectorTypes[0] = _partitionStartSector == 0 ? SectorType.BootSector : SectorType.PartitionTable;

            var filesystemEndSector = (ulong)_partitionStartSector + GetTotalSectors(bpb);
            var fatStartSector = (ulong)_partitionStartSector + bpb.ReservedSectors;
            var rootDirStartSector = fatStartSector + ((ulong)bpb.NumFats * bpb.SectorsPerFat);
            var rootDirSectors = GetRootDirSizeSectors(bpb);
            var dataStartSector = rootDirStartSector + rootDirSectors;
            var usableDataSectors = (ulong)bpb.ClusterCount * bpb.SectorsPerCluster;
            var dataEndSector = dataStartSector + usableDataSectors;

            bool IsInDisplayBounds(ulong sector) => sector < (ulong)info.SectorTypes.Length;

            // Mark reserved sectors (including the boot sector inside the partition).
            for (var s = (ulong)_partitionStartSector;
                 s < (ulong)_partitionStartSector + bpb.ReservedSectors && s < filesystemEndSector;
                 s++)
            {
                if (!IsInDisplayBounds(s)) break;
                info.SectorTypes[(int)s] = s == _partitionStartSector ? SectorType.BootSector : SectorType.Reserved;
            }

            for (byte fatNum = 0; fatNum < bpb.NumFats; fatNum++)
            {
                var fatBegin = fatStartSector + ((ulong)fatNum * bpb.SectorsPerFat);
                var fatEnd = fatBegin + bpb.SectorsPerFat;
                for (var s = fatBegin; s < fatEnd && s < filesystemEndSector; s++)
                {
                    if (!IsInDisplayBounds(s)) break;
                    info.SectorTypes[(int)s] = SectorType.FatTable;
                }
            }

            for (var s = rootDirStartSector; s < rootDirStartSector + rootDirSectors && s < filesystemEndSector; s++)
            {
                if (!IsInDisplayBounds(s)) break;
                info.SectorTypes[(int)s] = SectorType.RootDirectory;
            }

            foreach (var cluster in GetAllocatedClusters(bpb))
            {
                var startSector = dataStartSector + ((ulong)(cluster - 2) * bpb.SectorsPerCluster);
                if (startSector >= dataEndSector)
                    continue;

                var sectorsInCluster = Math.Min((ulong)bpb.SectorsPerCluster, dataEndSector - startSector);
                info.TotalAllocatedSectors += (int)sectorsInCluster;

                for (var i = 0UL; i < sectorsInCluster; i++)
                {
                    if (!IsInDisplayBounds(startSector + i)) break;
                    info.SectorTypes[(int)(startSector + i)] = SectorType.Allocated;
                }
            }

            info.TotalFreeSectors = (int)Math.Max(0UL, usableDataSectors - (ulong)info.TotalAllocatedSectors);

            for (var s = dataStartSector; s < dataEndSector; s++)
            {
                if (!IsInDisplayBounds(s)) break;
                if (info.SectorTypes[(int)s] == SectorType.Reserved)
                    info.SectorTypes[(int)s] = SectorType.Free;
            }

            foreach (var type in info.SectorTypes)
            {
                if (type == SectorType.Allocated)
                    info.AllocatedSectors++;
                else if (type == SectorType.Free)
                    info.FreeSectors++;
            }

            return info;
        }

        /// <summary>
        /// Analyzes the disk image and returns cluster map information.
        /// </summary>
        public ClusterMapInfo GetClusterMap()
        {
            var info = new ClusterMapInfo();

            if (_imageData == null || !_isLoaded)
                return info;

            info.HasPartition = _partitionStartSector > 0;
            info.PartitionStartSector = _partitionStartSector;

            if (_fatType == null)
                return info;

            var bootSectorOffset = (long)_partitionStartSector * BytesPerSector;
            if (bootSectorOffset + 512 > _imageData.Length)
                return info;

            var bootSector = new ReadOnlySpan<byte>(_imageData, (int)bootSectorOffset, 512);
            if (!IsFatBootSector(bootSector))
                return info;

            var bpb = ParseBpb(bootSector);
            info.BytesPerSector = bpb.BytesPerSector;
            info.SectorsPerCluster = bpb.SectorsPerCluster;
            info.TotalSectors = (int)((_imageData.Length + (long)bpb.BytesPerSector - 1) / bpb.BytesPerSector);

            // Use the BPB's validated data-cluster count so trailing bytes beyond the declared filesystem are not
            // misreported as usable clusters.
            var totalClusters = (int)bpb.ClusterCount;
            info.TotalClusters = totalClusters;
            var clustersToShow = Math.Min(totalClusters, info.MaxClustersToShow);

            info.ClusterTypes = new SectorType[clustersToShow];
            Array.Fill(info.ClusterTypes, SectorType.Free);

            foreach (var cluster in GetAllocatedClusters(bpb))
            {
                var index = (int)(cluster - 2);
                if (index >= 0 && index < info.ClusterTypes.Length)
                {
                    info.ClusterTypes[index] = SectorType.Allocated;
                    info.AllocatedClusters++;
                }
                info.TotalAllocatedClusters++;
            }

            info.FreeClusters = clustersToShow - info.AllocatedClusters;
            info.TotalFreeClusters = info.TotalClusters - info.TotalAllocatedClusters;

            return info;
        }

        /// <summary>
        /// Returns a list of allocated cluster numbers from the FAT.
        /// </summary>
        private List<uint> GetAllocatedClusters(Bpb bpb)
        {
            var allocated = new List<uint>();
            var fatStartSector = _partitionStartSector + bpb.ReservedSectors;
            var fatStartOffset = (int)(fatStartSector * bpb.BytesPerSector);
            var fatEndOffset = fatStartOffset + (int)(bpb.SectorsPerFat * bpb.BytesPerSector);
            var clusterLimit = bpb.ClusterCount + 2;

            for (uint cluster = 2; cluster < clusterLimit; cluster++)
            {
                uint fatValue;

                if (IsFat12(bpb))
                {
                    var fatEntryStart = fatStartOffset + (int)(cluster * 3 / 2);
                    if (fatEntryStart + 2 > fatEndOffset || fatEntryStart + 2 > _imageData!.Length)
                        break;

                    var rawValue = _imageData[fatEntryStart] | (_imageData[fatEntryStart + 1] << 8);
                    fatValue = (uint)((cluster & 1) == 0 ? (rawValue & 0xFFF) : (rawValue >> 4));
                }
                else // FAT16
                {
                    var fatEntryStart = fatStartOffset + (int)(cluster * 2);
                    if (fatEntryStart + 2 > fatEndOffset || fatEntryStart + 2 > _imageData!.Length)
                        break;

                    fatValue = BitConverter.ToUInt16(_imageData.AsSpan(fatEntryStart, 2));
                }

                // A cluster is allocated when its FAT entry is non-zero.
                if (fatValue != 0)
                    allocated.Add(cluster);
            }

            return allocated;
        }
    }
}
