# Album Scanner

[Download the Windows app from GitHub Releases](https://github.com/arthurchiakh/album-scanner/releases)

A local Windows photo scanner for the HP DeskJet 2700 series. USB color capture is verified at 300/600 dpi. Detection quality still needs a larger physical-photo pilot.

The solution, build script, and launcher live at the repository root. Source is in `src/`, tests in `tests/`, and validation records in `docs/`.

## Start

Double-click **Start Album Scanner.cmd** in the project folder. The launcher selects the current portable build and reopens the journal in the project's `data` folder. The current build is `artifacts/AlbumScanner-win-x64-viewer/AlbumScanner.exe`, with its .NET runtime included.

Launching the executable directly without `--data` uses `%LOCALAPPDATA%/AlbumScanner`. Keep using the project launcher to reopen the same albums and pending scans.

## Scan, review, confirm

1. Enter an album name, choose its destination, and click **Open album**. Reopen existing albums with the picker.
2. Select **HP DeskJet 2700 series (USB)** under the Windows scanner connection. Choose loose photos or album pages, and 300/600 dpi. The driver also reports 1200 dpi, which is optional and untested.
3. Place photos with 3–5 mm gaps, away from bed edges. For three 4R prints, place two portraits side by side and one landscape below them.
4. Click **Scan photos** or press **F5**. The app captures the full driver-reported bed, separates regions, and prepares small local previews. **Nothing is written to the album folder yet.**
5. Review the thumbnails and source outlines. Drag a crop corner to adjust it. The grouped rotation buttons turn left, right, or 180°. Quick repeated clicks are supported. Right-click a thumbnail or the selected preview and choose **Rename**, or press **F2**.
6. **Remove photo** hides a false detection. **Find edges again** retries detection on the retained scan. Album-page mode accepts any count. Manual add, split, and saved-layout tools have been removed.
7. Click **Confirm batch** to write full-resolution, quality-95 JPEGs to the album destination. JPEGs are checked and hashed before finalizing. The saved count includes confirmed photos only.
8. **Discard scan** immediately removes an unconfirmed scan from the dropdown, thumbnails, and counts. No draft JPEGs remain in the album folder.

**Ctrl+Z** or **Undo** reverses rotation, crop edits, renaming, removal, finding edges again, confirmation, discard, and capture/import. Text boxes retain their normal text undo behavior. Undo has up to 40 actions per album and clears on normal app exit. A discarded scan's private source and previews remain only as temporary undo material during that session, then are removed. Completed originals and active drafts persist across restarts.

Select a completed batch under **Review a scan** and choose **Resume editing** to reopen it without using the scanner. With the full original, you can recover previously cropped margins and find photo edges again. For older batches with only saved JPEGs, each available JPEG can be rotated or cropped further. A missing full scan cannot be reconstructed from the JPEGs.

**Confirm edits** saves changed photos. **Save as copy** chooses a new filename, including when a saved JPEG has changed outside the app. **Discard edits** returns to the previous completed batch. Originals and existing JPEGs stay in place during draft editing. Removing a crop from a reopened draft leaves any JPEG that was already saved.

The **Local originals** total shows retained storage. On a completed batch, **Remove local originals** frees that batch's retained scan or private JPEG copies when its album exports are intact. Later editing starts from the saved JPEGs.

Use **Tab** in the thumbnail list to select the next photo and **Left** or **Right** to rotate during review. Maximize the edge editor to zoom in on crop corners. Hold **Space** and drag to pan, or press **Esc** to return to review. A pop-up and chime signal when a scanner capture is ready for review.

Renaming a draft reserves its final filename without creating a file. Renaming an already-confirmed photo moves its existing JPEG safely; Ctrl+Z reverses that rename. Invalid Windows filenames and collisions are rejected. Existing files are never silently overwritten.

## Enlarged photo viewer

Double-click the selected preview or a thumbnail to open a modal viewer. With a thumbnail focused, **Enter** also opens it. The main window stays behind the viewer; **Esc** or **Close** returns to review.

- Use the mouse wheel or **+ / −** to zoom. Zoom follows the pointer; toolbar and keyboard zoom use the center.
- Drag the image to pan. Scroll bars are available when the image is larger than the window.
- **Fit** (or **0**) shows the whole photo; **100%** (or **1**) shows actual pixel size. Double-click inside the viewer to toggle Fit and 100%.
- Rotate, rename (F2), undo (Ctrl+Z), and remove are available for the same photo. Edits stay synchronized with the main window. Rotation and removal are disabled for confirmed photos; rename and viewing remain available.
- Right-click either the preview or a thumbnail for **Enlarge, Rotate left/right/180°, Rename, Undo, Remove**. The viewer's right-click menu also includes zoom, Fit, 100%, and Close. Unavailable actions are disabled.

The viewer first shows the cached preview, then loads the original-resolution crop locally in the background. Full-resolution loading does not create an album JPEG. Zoom and repeated rotation reuse that image, and closing cancels outstanding loads. If the original pixels are unavailable, the viewer explains that it is showing the quick preview.

## Performance and recovery

Rotation changes only local metadata and transforms cached previews. It does not re-read the full scan or encode a JPEG. A synthetic 5100 × 7015 scan benchmark averaged about 2.3 ms for metadata rotations (including a first-call startup cost); this excludes desktop rendering. Full-quality encoding happens once, at confirmation.

The review source display is reduced while crop coordinates retain their original resolution. Thumbnail decoding is cached and bounded. Counts are queried directly from SQLite, and the selected photo remains selected after edits.

Scan sources and the review journal live in `data`, separate from the permanent JPEG destination. Filename numbers persist across sessions and may have gaps after removal or undo. The batch journal reconciles interrupted transfers, confirmation exports, confirmed renames, and interrupted undo. A changed external file stops a destructive undo or overwrite. Keep the data folder until pending scans are resolved.

When upgrading an older pending batch, app-owned provisional JPEGs are moved out of the album destination into `data/previous-drafts` as a recovery copy. Confirmed output remains intact. Historical discarded entries are removed from the app; JPEGs exported by older versions are preserved for compatibility.

## Limits

- Upright orientation requires local confirmation. No classifier weights are bundled or enabled. The app flags ambiguity instead of guessing.
- White-on-white borders, glare, sleeves, touching photos, and complex album pages may need a rescan. No held-out physical-photo accuracy rate is claimed. Geometric correction cannot restore clipped margins or cure blur.
- Wi-Fi/AirScan discovery found no device on the tested network. Wi-Fi, TWAIN, 1200 dpi, and physical cancellation/disconnect behavior remain unverified. Selectable backends do not imply tested transports.
- Scanner RGB without a calibrated input profile is treated and tagged as sRGB. Capture dates are never treated as original photo dates. Automatic restoration, stitching, blur/glare classification, and border trimming are not included.
- Cancellation depends on the scanner driver. Closing waits for the transfer and keeps recoverable captured pixels.

## Build and test

Windows x64 and the pinned .NET 10 SDK are required. Dependencies are locked. The first restore/publish needs internet access; the portable output scans and processes offline.

Run these commands from the repository root:

```powershell
./build.ps1 -Test
./build.ps1 -Package -PackageDirectory artifacts/AlbumScanner-win-x64-viewer
```

On GitHub, open **Actions → Desktop release → Run workflow** on `main`. Enter an unused tag such as `v1.2.3` to publish the tested, self-contained Windows x64 ZIP to Releases. Leave the tag blank to build, test, and download the ZIP from the workflow run.

The scanner harness can list devices, capture a test PNG, or analyze a retained image:

```powershell
dotnet src/AlbumScanner.Harness/bin/Release/net10.0-windows/AlbumScanner.Harness.dll
dotnet src/AlbumScanner.Harness/bin/Release/net10.0-windows/AlbumScanner.Harness.dll --capture --dpi=300 --output=artifacts/hardware/test.png
dotnet src/AlbumScanner.Harness/bin/Release/net10.0-windows/AlbumScanner.Harness.dll --escl
dotnet src/AlbumScanner.Harness/bin/Release/net10.0-windows/AlbumScanner.Harness.dll --analyze=artifacts/hardware/test.png --dpi=300
```

An isolated desktop test uses synthetic photos, a separate instance lock, separate data, and no scanner hardware. Use a fresh output folder per run:

```powershell
./src/AlbumScanner.Desktop/bin/Release/net10.0-windows/AlbumScanner.exe --data=artifacts/check/state --smoke=artifacts/check
```

The test checks quick rotation, undo, selection, reduced-display coordinates, rename, hidden discard, deferred export, confirm/undo, enlarged-viewer loading and zoom, live viewer rotation/undo, and menu availability. It saves synthetic main-window and viewer renders, then exits. Focused automated tests cover file safety and recovery as well as geometry. See [the validation log](docs/validation.md) for hardware measurements and remaining gates.
