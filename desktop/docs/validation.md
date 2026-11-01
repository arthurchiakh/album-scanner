# Validation log — 1 November 2026

## Connected hardware

- Device: HP DeskJet 2700 series (USB), reported manufacturer HP.
- OS: Windows build 26200, version 25H2 (the legacy registry ProductName reads Windows 10 Pro).
- SDK/runtime: .NET SDK 10.0.400 / Windows Desktop runtime 10.0.11, x64.
- WIA service: running. Native USB image interface and Microsoft eSCL-over-USB interface both present. The tested NAPS2 WIA backend selected the native HP USB device.
- Driver protocol: WIA 2.0. Flatbed supported; feeder/duplex not supported.
- Driver-reported full scan area: 8.5 × 11.693 inches / 215.9 × 297.0022 mm.
- Reported dpi: 75, 100, 200, 300, 600, 1200. Color, grayscale, and black-and-white reported; tests used color.

## Actual captures

The glass was empty. These prove image transfer and full-bed dimensions, not photo-cropping quality.

| Capture | Requested dpi | Decoded dimensions | Acquisition/save duration | Detection |
| --- | --- | --- | --- | --- |
| USB WIA | 300 | 2550 × 3507 | 19.0 seconds | 0 photos |
| USB WIA | 600 | 5100 × 7015 | 71.5 seconds | 0 photos |

Local evidence: `artifacts/hardware/usb-300.log`, `usb-600.log`, and the corresponding PNGs. These artifacts are ignored by source control. The scanner harness did not print or change printer settings.

## Software validation

- Debug build: no warnings/errors after final fixes.
- The initial implementation and rotation optimization passed 21 tests. The revised confirm-only workflow has its own expanded checks, described below.
- Desktop smoke test connected to the actual USB scanner, imported a synthetic three-region scan, saved three provisional JPEGs, retained one review batch, loaded the source and preview, and rendered the desktop successfully.
- Synthetic geometry fixtures verify three clean rectangles, expected dimensions, clockwise rotation, and invalid-corner rejection. These are not representative physical photo fixtures.

## First physical-photo pilot

The owner placed photos and explicitly replied ready. A 600 dpi scan captured 5100 × 7015 pixels. The first export attempt encountered a minimum-area rectangle extending slightly beyond the captured edge. The batch journal retained the complete source without a rescan. Detection now limits edge-touching crops to captured pixels and keeps concrete review reasons.

The lower two prints were joined into one region by a scanner-frame connector. A dominant-background estimate and a strong blank internal gap separated this group into two plausible 4R regions. This behavior has a synthetic regression test and always flags the split for inner-edge review.

Recovery from the same retained scan saved and decoded these JPEGs, at 600 dpi with embedded sRGB:

| File | Pixels | Bytes |
| --- | --- | --- |
| Family_0001.jpg | 3597 × 2389 | 2,063,665 |
| Family_0002.jpg | 2385 × 3557 | 1,927,024 |
| Family_0003.jpg | 2340 × 3557 | 1,530,465 |

Location: `Albums/Family/`. Sequence reservations and output hashes were persisted in `data/albums.db`; at the end of the initial pilot the 23,996,161-byte source was retained for pending review. The owner later confirmed that batch through the app. No copy was added to a labeled development-photo fixture set. The photographs were processed locally and were not opened for cloud visual analysis. All three regions touched scan boundaries. The initial failure and recovery are recorded in `artifacts/hardware/photo-pilot.log` and `photo-recovery.log`.

## Outstanding gates

## Confirm-only workflow revision

The owner requested Ctrl+Z, grouped left/right/180° rotation with quick repeated clicks, right-click/F2 photo naming, JPEG export only at confirmation, removal of manual-add/split/layout tools, faster review, and hidden discarded scans. Those controls and storage rules replace the first build's provisional album-folder exports.

The revised workflow creates only small unrotated private previews before confirmation. Rotation changes metadata and transforms cached display images; it does not encode or decode a full-resolution photo. In a 12-action test using the same synthetic 5100 × 7015 source, rotation metadata averaged 2.30 ms including an 11.07 ms first-call cost; later actions took about 1.4–1.6 ms. No album files were created. This excludes desktop rendering. Evidence: `artifacts/performance/review-only.json`.

40 focused automated checks passed with a clean Release build. They cover deferred export throughout edits, quick left/right/half-turn rotation and undo, final JPEG rotation pixels without downscaling, crop undo, draft and confirmed renames, filename validation and collisions, hidden discard and undo, temporary cleanup, bounded history, interrupted export/undo/rename recovery, older-draft migration, numbering, source retention, geometry, sRGB and dpi, and confirmation when an empty destination folder was removed during review.

Undo holds up to 40 actions per album. It covers capture/import, crop editing, rotation, rename, removal, redetection, confirmation, and discard. Sources needed for confirmation/discard undo stay in private temporary storage until normal app exit or history expiration. Active unresolved sources remain recoverable across restarts. A discarded scan is excluded from batch queries and counts immediately. File hashes protect confirmation undo and confirmed-name changes from overwriting or deleting externally changed JPEGs. Confirmation, rename, and interrupted undo are journaled for recovery.

An isolated desktop test passed rapid double rotation followed by undo, selection preservation, original-resolution coordinates with an 1800-pixel display image, draft rename, discard disappearance and restoration, confirm/export, and undo/export removal. The test uses generated rectangles, separate data and no scanner hardware. See `artifacts/workflow-check/desktop-check.txt` and its synthetic desktop render.

Existing confirmed JPEGs are preserved. Older pending app-owned provisional JPEGs are moved out of the album folder into `data/previous-drafts` as recovery copies. Historical discarded entries are removed from the app; files previously exported by the older discard behavior are preserved.

The remaining hardware/quality gates below are unchanged; this workflow revision does not claim additional scanner or orientation-model validation.

## Enlarged photo viewer revision

Double-clicking the selected preview or a thumbnail opens an owned modal viewer. It provides pointer-centered wheel zoom, plus/minus buttons and keys, Fit, 100%, double-click Fit/100% switching, drag panning, scroll bars, Escape/Close, and synchronized rotation, naming, undo and removal. Photo menus in the main preview and thumbnail strip now expose all relevant photo actions. Viewer menus add zoom, fit, actual size and close. Confirmed-photo menus disable rotation/removal while retaining rename/viewing.

Drafts are rendered from the retained original scan on a background worker without generating JPEG output. The worker produces a frozen unrotated full-resolution bitmap, reused during zoom and rotation. Work is serialized and canceled when superseded or when the viewer closes. Confirmed photos load their existing JPEG. The quick cached preview is available while the original loads; an unavailable original is reported explicitly.

50 automated tests pass, including the existing workflow checks plus zoom limits, Fit, pointer anchoring with centered-image padding, scroll bounds, original-resolution draft loading without album export, frozen background bitmap transfer, and cancellation. A live-journal inspection also revealed a draft-processing failure when the album destination had been removed externally. Sequence reconciliation now tolerates an absent destination without recreating it during review; confirmation creates it. A regression test covers scan/import, recovery and confirmation in this state. Captured pending sources are retained for retry without rescanning.

An isolated desktop check verifies modal ownership, full-resolution loading, 100%/zoom-in/zoom-out/Fit, live modal rotation and undo, preserved selection, and draft/confirmed menu states. Synthetic renders are saved in the check folder; no private photo was opened for cloud visual analysis.

Rotation performance follow-up: the first implementation decoded the full source for both validation and export, made a BMP round trip, and reloaded the full source view after every edit. The fix caches exactly one decoded source, transfers crop pixels directly to the JPEG encoder, updates the preview immediately, and reuses a reduced source display while retaining original crop coordinates. The selected photo now stays selected after saving.

A local synthetic 5100 × 7015 source and 2400 × 3600 crop were used for identical four-edit comparisons against the previous compiled core. Before: cold 1489 ms, repeated-save mean 1156 ms. After: cold 722 ms, repeated-save mean 220 ms. These are export-path timings, not a claim about all real photos. Evidence: `artifacts/performance/rotation-before.json` and `rotation-after.json`. Temporary benchmark JPEGs were removed after verification. An isolated desktop test rotated the second photo, verified saved orientation and selection, and verified source-preview reuse at 1800 display pixels with original 2550 × 3507 coordinates. No user photo was opened for visual analysis or changed by the benchmark.

1. The first physical batch produced three JPEGs, but local review must still confirm boundary preservation, focus, upright orientation, and color appearance. Reposition away from scan edges if margins were clipped.
2. Representative album pages and 50–100 varied photos: label development/held-out examples with owner permission, tune thresholds and measure recall, crop loss, and review rate separately by mode.
3. Wi-Fi: local AirScan discovery returned an empty list. No claim of Wi-Fi acquisition is made. Recheck once the printer's network setup is available; do not change working USB settings blindly.
4. TWAIN, 1200 dpi, physical cancellation/disconnect, disk exhaustion, and forced process termination during capture/export need integration validation. Unit tests simulate export interruptions and disconnect errors; hardware behavior is not inferred from them.
5. Orientation classifier: not selected, downloaded, or enabled. All crops ask for upright confirmation. Packaging and held-out accuracy must be assessed before auto-rotation can be enabled.
6. Confirm outputs in an independent viewer and compare scanner color appearance with actual prints. The current sRGB policy is an explicit assumption for unprofiled scanner RGB.
7. A self-contained Windows x64 portable publish and ZIP were created. The final app layout is rendered with synthetic content for visual verification; the Scan button remains outside the scrolling setup area. The portable application includes its .NET runtime and dependency notices.
