# NetImage project review follow-up

Review date: 2026-10-23. Reviewed commit: `9e3bf25`.

The fixes address the original reproductions, but several related cases remain
incorrect. This review compares [project-review.md](project-review.md) with the
current implementation, the regression tests, and additional isolated
reproductions against the current application assembly. Application source and
repository tests were not changed during this follow-up.

## Status of the original findings

| Original issue | Assessment |
| --- | --- |
| 1. Extraction outside the destination | Partially fixed. Ordinary `..` traversal is contained, but an existing junction permits writes outside the destination. See item 1 below. |
| 2. Undersized FAT tables | Fixed for the reported FAT12 and FAT16 cases. Sizing includes reserved entries, uses the appropriate entry width, rounds up, and accounts for FAT overhead. FAT access now checks each table's bounds. Geometry and large-file regression tests pass. |
| 3. Fragmented directory corruption | The reported fragmented-cluster reproduction is covered and passes. Entry writes, LFN reads, renames, and deletions now follow actual directory offsets. Directory expansion still creates inaccessible entries and cannot handle some valid long names. See items 2 and 3. |
| 4. Failed move deletes the source | The reported full-root failure preserves the source, and successful moves reuse its data clusters. A move that expands a directory can still make the file inaccessible at both paths. See item 2. |
| 5. Save discards an unsaved new image | Fixed in the new/open/close command flows. They share a helper that prompts for a path and aborts on cancellation or save failure. Existing tests cover saving and cancellation; an additional isolated save-failure check preserved the worker and dirty flag and raised `SaveError`. |
| 6. Duplicate names and short aliases | Partially fixed. Case-insensitive duplicate checks and ASCII alias generation have passing tests, including rename and move collisions. Unicode names can still produce identical on-disk aliases and invalid LFN checksums. See item 4. |
| 7. Incorrect FAT16 reserved entries | Fixed for actual FAT16 volumes: creation and formatting write the two reserved entries correctly and leave cluster 2 free. Both FAT copies are tested. A related type/initialization mismatch remains for accepted small hard-disk geometries. See item 5. |
| 8. Unhandled 2.88 MB creation exception | Fixed. The dialog uses `2949120` bytes, the creation command catches failures and restores the previous image state, and the corrected size has a worker regression test. Full interactive dialog/error behavior was assessed from code. |

The invalid-boot-sector test now correctly expects `IsLoaded == false`. The
redundant package reference and reported nullable dereference warning are also
fixed; a fresh application build produced no warnings.

## Remaining work

### 1. [P1] Extraction follows junctions outside the destination

**Related original issue:** 1.

**Locations:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs),
`ResolveSafeDestinationPath` at line 1209 and extraction writes at lines 1275 and
1290. The extraction paths in
[MainViewModel.cs](../ViewModels/MainViewModel.cs) use the same helper.

The helper validates the textual path with `GetFullPath` and a prefix comparison.
It does not inspect the filesystem objects on that path. Windows directory
junctions therefore bypass the containment check.

**Confirmed reproduction:**

1. Create sibling host directories `extract` and `outside` under a unique temporary
   directory, and put an existing `KEEP.TXT` containing `original` in `outside`.
2. Create a directory junction `extract\LINK` pointing to `outside`.
3. Create an image containing folder `LINK` and file `LINK\KEEP.TXT` with contents
   `changed`. Save and reopen the image.
4. Call `ExtractFolder(string.Empty, extractPath)`.

The existing `outside\KEEP.TXT` becomes `changed`, even though the resolved textual
destination starts with `extract\`.

**Required changes:**

- Enforce containment against the actual filesystem destination. Reject or safely
  resolve junctions and other reparse points in destination descendants, including
  an existing final file target, before creating directories or writing files.
- Ensure the write cannot follow a reparse point substituted after validation.
  Apply the protection to worker and ViewModel extraction paths.
- Add regression tests for a junction ancestor and a redirected final file target.
  Assert that an existing file outside the selected destination remains unchanged.

### 2. [P1] Directory expansion hides added files and can lose moved files

**Related original issues:** 3 and 4.

**Locations:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs),
`CreateDirectoryEntry` at lines 1998-2000, `ReadDirectoryEntries` at line 721,
and `MoveEntry` at lines 2384-2401.

When the trailing free slots cannot hold the whole entry chain,
`CreateDirectoryEntry` expands the directory and starts writing at the beginning
of the new cluster. It leaves the old cluster's trailing `0x00` end marker intact.
Directory readers stop there, so they never reach the newly written entry.
`MoveEntry` treats that write as successful and deletes the source entry.

**Confirmed reproduction:**

```csharp
var worker = new DiskImageWorker(string.Empty);
worker.CreateBlankImage(1_474_560);
worker.CreateFolder(string.Empty, "DOCS");
for (var i = 0; i < 13; i++)
    worker.AddFile("DOCS", $"F{i:D2}.TXT", Array.Empty<byte>());

worker.AddFile("keep.txt", new byte[] { 1, 2, 3 });
worker.MoveEntry("keep.txt", "DOCS");
```

The first DOCS cluster has its two dot entries, 13 files, and one remaining empty
slot. `keep.txt` needs an LFN entry plus a short entry, triggering expansion. The
move returns without an exception. After saving and reopening, neither `keep.txt`
nor `DOCS\keep.txt` is listed or readable through `GetFileContent`.

Adding `DOCS\lower.txt` directly in the same directory layout also returns
successfully but produces an inaccessible file.

**Required changes:**

- Extend the logical free-entry run across the actual cluster chain, consuming
  trailing empty slots before continuing into newly allocated clusters. If slots
  are intentionally skipped, they must not remain end markers before live entries.
- Preserve a valid end-of-directory marker after the final live entry.
- Make entry creation and directory expansion transactional. A move must preserve
  its source until a complete, discoverable destination entry exists; failures
  must restore directory and FAT changes.
- Add save/reopen tests for both add and move with exactly one empty trailing slot
  and a two-entry filename. Verify the destination's contents, unrelated files,
  and source preservation when allocation fails.

### 3. [P2] A filename spanning more than one cluster fails after allocation

**Related original issue:** 3.

**Location:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs),
`CreateDirectoryEntry` at lines 1998-2000 and `ExpandDirectory` at line 494.

Expansion allocates exactly one cluster, then asks that cluster's chain for every
required directory slot. A valid name can require more slots than a single
512-byte cluster contains.

**Confirmed reproduction:** Create a 1.44 MB image and empty `DOCS`, record
`GetFreeBytes()`, then call:

```csharp
worker.AddFile("DOCS", new string('a', 196) + ".txt", new byte[] { 1 });
```

The 200-character name requires 16 LFN entries and one short entry, while a
512-byte cluster holds 16 entries. The call throws
`Directory entry chain does not cover the required directory entries.` and leaves
512 fewer free bytes. The unused directory extension remains allocated.

**Required changes:**

- Grow the directory by as many clusters as the logical entry run requires,
  using any existing trailing free slots.
- Roll back appended directory clusters and FAT links when the operation fails.
- Add tests for names requiring more than one cluster, including a 255-character
  name and allocation failure partway through growth. Verify successful round
  trips and unchanged allocation state after failure.

### 4. [P2] Unicode short-name encoding defeats collision checks and LFN checksums

**Related original issue:** 6.

**Locations:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs),
`GenerateUniqueShortName` at line 1082, `WriteEntryChain` at line 2053,
`WriteDirectoryEntry` at line 2171, and rename encoding at lines 2542-2559.

Alias collision checks compare Unicode strings. LFN checksums are computed from
ASCII-encoded aliases, but new short entries are written by casting each character
to a byte. These representations differ for non-ASCII names, and distinct Unicode
characters can collapse to the same on-disk byte.

**Confirmed reproduction:** Add `"\u4E2D.txt"` and `"\u4F2D.txt"` with distinct
contents to a fresh image, then save and reopen it. Both additions succeed. Both
short entries contain the identical 11 bytes:

```text
2D20202020202020545854    // "-       TXT"
```

Both files appear as `-.TXT`; neither original Unicode path is readable. Their
LFN checksums used an ASCII replacement byte instead of the `0x2D` written into
the short entries, so the reader rejects the long names.

**Required changes:**

- Generate a legal, representable FAT short alias first, then perform uniqueness
  checks on its final on-disk representation.
- Use the same 11 encoded bytes for alias comparison, LFN checksums, and short-entry
  writes in add, folder creation, rename, and move operations.
- Preserve the original Unicode name in its LFN entries. If a name cannot be
  supported, reject it before changing the image.
- Add Unicode alias-collision tests and verify distinct raw aliases, valid LFN
  checksums, and both original names and contents after saving and reopening.

### 5. [P2] Small hard disks are sized as FAT12 but initialized as FAT16

**Related original issues:** 2 and 7; the originally reported FAT16 geometry passes.

**Locations:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs),
`CreateHardDiskImage` at line 2790, `ComputeSectorsPerFat` at line 2987,
`InitializeFat16` at line 3024, and `GetFatType` at line 313.

The sizing helper switches to FAT12 entry widths below 4085 data clusters, but
hard-disk creation always writes FAT16 reserved entries, advertises a FAT16 MBR
partition, and sets `FilesystemType` to FAT16. Parsing later classifies the same
image from its cluster count as FAT12.

**Confirmed reproduction:** Create a hard disk with geometry `64 x 4 x 63`, save
it, and reopen it. Creation reports FAT16; reopening reports FAT12. Each FAT starts
with `F8 FF FF FF 00 00`. Under FAT12 interpretation, data cluster 2 is `0x0FF`
instead of free. Free space is `8,177,664` bytes before formatting and `8,179,712`
after formatting, demonstrating one orphaned 2048-byte cluster in the new image.

**Required changes:**

- Choose one filesystem type consistently across sizing, reserved-entry
  initialization, partition metadata, and the reported worker state.
- For a FAT16-only hard-disk creation flow, select a geometry-compatible cluster
  size that yields a FAT16 cluster count or reject unsupported geometries before
  changing state. If FAT12 hard disks are supported instead, initialize and
  identify them as FAT12 consistently.
- Add creation/save/reopen/format tests around the 4085-cluster boundary. Check
  both FAT copies, free cluster 2, and agreement between initial and reopened type.

## Validation

```powershell
dotnet build NetImage.csproj --no-incremental --nologo
dotnet test NetImage.Tests/NetImage.Tests.csproj --nologo
```

- Application build: **succeeded, 0 warnings, 0 errors**.
- Existing NUnit suite: **83 passed, 0 failed, 0 skipped**.
- Additional reproductions: executed in a unique directory under
  `Path.GetTempPath()`, using a temporary console project referencing the current
  application project. The extraction junction was removed after its check.
  The temporary project remains in Windows Temp because automatic approval review
  blocked recursive cleanup by policy.
- Full interactive UI behavior was not manually exercised. The remaining cases
  above are confirmed through public worker operations; save-failure handling was
  checked through the ViewModel's existing helper using reflection.

The passing suite does not cover these remaining cases. Address the P1 extraction
and directory/move problems first, then add the missing regression coverage along
with the other fixes.
