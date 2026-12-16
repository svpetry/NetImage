# NetImage project review

Review date: 2026-10-23.

Eight issues were identified during review of disk image operations, UI coordination,
and tests. Isolated reproductions confirmed the behaviors described below. No
application source files were changed during the review.

Priority: **P1** indicates data loss, corruption, or writes outside the extraction
destination; **P2** indicates other functional or filesystem correctness issues.

## 1. [P1] Extraction can overwrite files outside the destination

**Location:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs), line 1007,
`ExtractFolderInternal`.

Image filenames are combined with the destination without checking whether the
resolved path remains inside that destination. A crafted image containing
`../outside.txt` overwrote an existing file above the extraction folder after the
image was saved, reopened, and extracted.

**Recommended fix:** Reject unsafe image paths and verify that every resolved
destination path remains inside the selected extraction directory before creating
directories or writing files. Apply the same protection to the extraction paths in
`MainViewModel`.

## 2. [P1] Newly created images have undersized FAT tables

**Locations:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs), line 2864,
`CalculateSectorsPerFat`, and line 2678, `CalculateFat16Sectors`.

The FAT12 calculation rounds down and does not correctly account for the reserved
entries. A newly created 1.44 MB floppy allocates 4,096 bytes per FAT but requires
4,274 bytes for its 2,847 data clusters plus reserved entries. Adding a
1,400,000-byte file overwrote root directory metadata.

The FAT16 calculation incorrectly uses 1.5 bytes per entry instead of two. A hard
disk created with geometry `1024 x 4 x 63` allocated 12,288 bytes per FAT but
required 16,120 bytes.

**Recommended fix:** Calculate the FAT size using the correct entry width, include
reserved entries, round up to whole sectors, and account for the resulting change
in the data cluster count. Keep FAT entry reads and writes within each FAT's bounds.

## 3. [P1] Adding files to fragmented directories can corrupt unrelated files

**Location:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs), line 1643,
`CreateDirectoryEntry`.

Free directory entries across different clusters are treated as physically
consecutive. `WriteEntryChain` then writes at contiguous byte offsets, even when
the directory's next cluster is elsewhere in the image.

Reproduction:

1. Create `DOCS`, then a 512-byte `BLOCK.BIN` so its data follows the first directory
   cluster.
2. Add 15 empty files, `F00.TXT` through `F14.TXT`, to `DOCS`, extending the directory.
3. Delete `DOCS\F13.TXT` and `DOCS\F14.TXT`, leaving free entries on both sides of the
   directory cluster boundary.
4. Add `DOCS\lower.txt`, which requires a long filename entry and a short entry.

The operation overwrote part of `BLOCK.BIN`, and the intended new filename was
absent from the parsed directory.

**Recommended fix:** Write through the actual directory entry offsets across the
cluster chain rather than assuming physical contiguity. Use the same approach
when reading and updating long filename entry chains.

## 4. [P1] A failed move deletes the original file

**Location:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs), line 2032,
`MoveEntry`.

The source is deleted before the destination entry is created. Moving
`DOCS\KEEP.TXT` into a full root directory threw `No free directory entries
available.` and left the source missing.

**Recommended fix:** Preserve the source until the destination succeeds, or roll
back all changes on failure. Prefer moving directory metadata while retaining the
existing file cluster chain.

## 5. [P1] Choosing Save can discard an unsaved new image

**Locations:** [MainViewModel.cs](../ViewModels/MainViewModel.cs), lines 319, 374,
and 609, in the new, open, and close command flows.

These flows save only when the worker already has a nonempty `FilePath`. For a
new image, choosing Yes in the unsaved changes prompt skips saving and proceeds
with discarding the image. An isolated close-command reproduction with
`SaveChanges=true` and an empty path cleared the worker and the dirty flag.

**Recommended fix:** Invoke Save As when no path exists. Proceed with closing or
replacing the image only after a successful save; retain it if saving is canceled
or fails.

## 6. [P2] Adding entries permits duplicate names and short-name collisions

**Locations:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs), line 1616,
`CreateDirectoryEntry`, and line 920, `EncodeFileName`.

Adding `SAME.TXT` twice succeeds, but reading that path returns only the first
entry's contents. Different long filenames also receive identical truncated short
aliases: `abcdefgh-one.txt` and `abcdefgh-two.txt` both produced `ABCDEFGH.TXT`.

**Recommended fix:** Check names case-insensitively before adding an entry and
generate unique FAT 8.3 aliases for long filenames. Apply collision checks to
renaming and moving as well.

## 7. [P2] FAT16 initialization incorrectly allocates cluster 2

**Locations:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs), line 2717,
`InitializeFat16`, and line 2958, `FormatImage`.

Creation and formatting write `0x0FFF` into both reserved FAT entry 1 and data
entry 2. This leaves an invalid reserved entry and creates an orphan allocation
at cluster 2 that points to cluster 4095.

**Recommended fix:** Initialize the two reserved FAT16 entries correctly and leave
data cluster 2 free. Verify both FAT copies after creation and formatting.

## 8. [P2] Selecting 2.88 MB throws an unhandled exception

**Locations:** [NewDiskImageDialog.xaml](../Views/NewDiskImageDialog.xaml), line
27, and [MainViewModel.cs](../ViewModels/MainViewModel.cs), `ExecuteNew`.

The 2.88 MB option supplies `3006476` bytes, which is not divisible by 512.
`CreateBlankImage` rejects it with an `ArgumentException`, and the `async void`
creation command does not catch the exception.

**Recommended fix:** Use the standard 2.88 MB floppy size of `2949120` bytes and
handle image creation failures in the command.

## Validation results

Command run:

```powershell
dotnet test NetImage.Tests/NetImage.Tests.csproj --nologo
```

The project built successfully. Test results: **62 passed, 1 failed, 63 total**.

The failing test, `OpenAsync_WithInvalidBootSector_DoesNotCrash`, expects an
invalid boot sector to produce `IsLoaded=true`. That expectation conflicts with
the current rejection behavior. See
[DiskImageWorkerTests.cs](../NetImage.Tests/Workers/DiskImageWorkerTests.cs),
line 137. Update the expectation to match the intended invalid-image behavior
while retaining the check that opening it does not crash.

The build also emitted an unnecessary `System.Text.Encoding.CodePages` package
reference warning (`NU1510`) and a nullable dereference warning (`CS8602`) at
`MainViewModel.cs:840`.

The isolated reproductions ran outside the repository. Interactive UI behavior
was assessed from the command and dialog code; the full application was not
manually exercised.
