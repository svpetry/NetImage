# Verification of the project review follow-up fixes

Review date: 2026-10-23. Reviewed commit: `2045b4a`.

The follow-up issues are **not fully resolved**. The original directory-growth,
long-filename, Unicode, and small-disk reproductions now pass, but the changes leave
an extraction bypass and introduce two regressions. Two findings below are P1
because they can overwrite outside files or make existing image files inaccessible.

This review checks [project-review-follow-up.md](project-review-follow-up.md).
No application source or repository tests were changed.

## Status of the five follow-up issues

| Follow-up issue | Result |
| --- | --- |
| 1. Extraction through junctions | Partially fixed. Existing junction descendants and final-file symlinks are rejected in the tested whole-image flow. Extracting a selected image folder can still overwrite outside files because its generated destination is treated as a trusted root. See finding 1. |
| 2. Directory expansion hides added/moved files | The original one-trailing-slot add/move tests pass. However, the new end-marker handling hides existing files when deleted slots are reused. See finding 2. |
| 3. Names spanning multiple clusters fail and leak space | Fixed in the checked cases. Both 200- and 255-character names round-trip. An additional move test that exhausts space after appending one directory cluster restores free space, preserves the source, and retains all 14 existing destination files. |
| 4. Unicode aliases collide and invalidate LFN checksums | The reported Unicode case is fixed, and the existing Unicode rename test passes. A new alias-sanitization regression changes valid names containing `~`. See finding 3. |
| 5. Small hard disks disagree about FAT type | Fixed in the checked cases. `64 x 4 x 63` consistently creates and reopens as FAT12 with all data clusters free. Geometries `8249 x 2 x 1` and `8250 x 2 x 1` exercise 4084 and 4085 data clusters respectively; creation, reopening, free space, and formatting agree on FAT12/FAT16. |

## Remaining findings

### 1. [P1] Folder extraction promotes a junction to a trusted destination root

**Locations:**

- [MainViewModel.cs](../ViewModels/MainViewModel.cs), lines 936-941 and 982-989:
  selected image folder names are combined with the user's destination and passed
  to `ExtractFolderAsync` as a new root.
- [SafeExtraction.cs](../Utils/SafeExtraction.cs), lines 79-85:
  `EnsureDirectoryChain` trusts the root and immediately succeeds for a file whose
  parent is that root.
- [DiskImageWorker.cs](../Workers/DiskImageWorker.cs), line 1300:
  extraction creates the supplied root without checking its relationship to the
  originally selected destination.

**Confirmed reproduction:**

1. Create sibling host directories `extract` and `outside`. Put `KEEP.TXT` with
   contents `original` in `outside`.
2. Create a junction `extract\LINK` pointing to `outside`.
3. Create, save, and reopen an image containing `LINK\KEEP.TXT` with contents
   `changed`.
4. Select image folder `LINK` and choose host folder `extract` as the destination.
   The ViewModel resolves `extract\LINK` and uses it as the extraction root.

The ViewModel's worker call can be reproduced without interacting with dialogs:

```csharp
worker.ExtractFolder("LINK", Path.Combine(extractPath, "LINK"));
```

This overwrites `outside\KEEP.TXT` with `changed`. In contrast,
`ExtractFolder(string.Empty, extractPath)` correctly leaves that outside file
unchanged. The existing junction regression test covers only the latter flow.

**Required changes:**

- Keep the user's selected destination as the containment boundary throughout
  folder extraction. A path derived from an image folder name must not become a
  new trusted root without enforcing its containment against that boundary.
- Validate or safely resolve the root and its relevant ancestors as well as the
  descendants. Preserve protection if a path component changes between validation
  and the filesystem operation; a check of the final file alone is insufficient.
- Add a test for the selected-folder call pattern above, plus mixed selections
  containing a folder. Assert that the outside file remains byte-for-byte intact.

### 2. [P1] Reusing deleted directory slots hides later live entries

**Location:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs),
`EnsureEndOfDirectoryMarker`, lines 1971-1984; called by `CreateDirectoryEntry`
at line 2095.

The helper changes the next deleted slot (`0xE5`) into an end-of-directory marker
(`0x00`) after every insertion. A deleted slot can sit between live entries, so it
does not imply the logical end of the directory. Readers stop at the newly
inserted end marker and cannot reach the live entries that follow it.

**Confirmed reproduction:**

```csharp
var worker = new DiskImageWorker(string.Empty);
worker.CreateBlankImage(1_474_560);
worker.AddFile("A.TXT", new byte[] { 1 });
worker.AddFile("B.TXT", new byte[] { 2 });
worker.AddFile("KEEP.TXT", new byte[] { 3 });
worker.DeleteEntry("A.TXT");
worker.DeleteEntry("B.TXT");
worker.AddFile("NEW.TXT", new byte[] { 4 });
```

`NEW.TXT` reuses A's slot. B's deleted slot becomes `0x00`, hiding `KEEP.TXT`.
After saving and reopening, only `NEW.TXT` is listed and
`GetFileContent("KEEP.TXT")` returns null. The same reproduction in `DOCS` hides
`DOCS\KEEP.TXT`.

**Required changes:**

- Preserve deleted markers when inserting into holes before other live entries.
  Write an end marker only at the actual logical end, never merely because the
  next slot is free.
- Distinguish insertion into deleted slots from insertion that consumes or moves
  the existing terminal marker. Include any changed terminal slot in rollback
  state.
- Add root and subdirectory save/reopen tests with consecutive deleted slots
  followed by live entries. Exercise add, create-folder, and move, since they
  share directory-entry creation. Verify all pre-existing live files and contents.

### 3. [P2] Alias sanitization rewrites valid names containing a tilde

**Locations:** [DiskImageWorker.cs](../Workers/DiskImageWorker.cs),
`MapToFatChar` at lines 1044-1055 and `NeedsLfNEntry` at line 960.

The allowed short-name characters omit `~`, even though it is valid in FAT short
names and the alias generator itself produces it. It is replaced with `_`.
An uppercase 8.3 name containing `~` does not trigger LFN creation, so the original
name is lost rather than preserved separately.

**Confirmed reproduction:** Add `FOO~1.TXT` with a nonempty payload to a fresh
image, save it, and reopen it. The file is listed as `FOO_1.TXT`, and
`GetFileContent("FOO~1.TXT")` returns null.

**Required changes:**

- Preserve `~` and the other supported legal FAT short-name characters during
  alias encoding.
- Ensure an alias transformation that changes a supported original name uses an
  LFN entry when needed to preserve that name.
- Add round-trip tests for literal `~` names, alongside generated `~n` aliases,
  and cover rename and move into a directory containing colliding aliases.

## Validation

```powershell
dotnet test NetImage.Tests/NetImage.Tests.csproj --nologo
dotnet build NetImage.csproj --no-incremental --nologo
```

- Existing NUnit suite: **94 passed, 0 failed, 0 skipped**.
- Fresh application build: **0 warnings, 0 errors**.
- Additional checks used a temporary console project referencing the current
  application project. Image operations were tested through the public worker
  API, including save/reopen checks. Temporary case data and junctions were
  removed afterward.
- The selected-folder extraction bypass was reproduced using the worker call
  made by the ViewModel; interactive dialogs were not manually exercised.

The passing suite does not cover the three failures above. Fix the P1 extraction
bypass and directory-marker regression before considering the follow-up complete.
