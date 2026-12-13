# GH3-Sync development checklist

The development branch starts from main at a1ffb32. The first recovery checkpoint is 23540b7. Checked items describe local implementation. See the validation section for the limits of the tests. The four-page GH3-Sync and GH3-Sync-Admin feature reference describes existing features across separate applications. No Admin deployment or live Worker change is included here.

## 1. Reliability
- [x] Wait for GPU discovery before choosing portable PyTorch packages. Route CUDA package problems to the existing Fix files workflow and recheck PyTorch, TorchAudio and Demucs after installation.
- [x] Share the song comparison between list, batch transfer and offline queue. Distinguish installed audio and charts from project-only songs.
- [x] Compare chart and audio SHA-256 independently. Read slot order only when tier and download arrays can both be mapped and agree.
- [x] Preserve failed session cleanup for retry. Preserve the backup, check kept files and avoid deleting pre-existing songs on re-sync.
- [x] Hash new paired snapshots. Check them before restore and preserve the current state in a separate snapshot.
- [x] Measure integrated loudness and true peak, skip unknown readings, use the chosen target, verify processed masters and report failed compilations.
- [x] Detect setlist changes between lobby installs and across restart. Use selective cleanup when changed and verify new pre-session backups before replacement.
- [x] Test real PAK order and recovery on a disposable 83-slot copy. Cover unrelated edits, invalid staging, locked files, interrupted cleanup, and byte-exact retry with tools/PakChecks.
- [ ] Verify final in-game multistem audio separately.

## 2. Performance and testing
- [x] Virtualize notebook rows and album rows, cache thumbnails, discard outdated background scans and bound filtered selection.
- [x] Add diagnostic summary export, Windows build workflow and isolated checks.
- [x] Separate preview cache files by source path, size and modification time and ignore superseded conversions.
- [x] Deduplicate project folders, stream size scans, bound thumbnail caching and separate background file decoding from online lookup. Measure project size traversal, managed cover allocations and virtualized scroll jumps in UiChecks.
- [x] Record background scan and list application time, process working set and managed heap in the local diagnostic export. Coalesce forced refreshes, drop superseded results and support retries after folder errors.
- [ ] Profile live scrolling and native memory over time in the running app. Extend common retry and error handling to remaining operations.

## 3. Maintainability
- [x] Separate core comparison, timeline, sound measurement, list control and dashboard, library, lobby and timeline handlers.
- [x] Extract refresh coordination and library filtering from the main window. Use a single matching ID set for tag filtering.
- [ ] Continue extracting the original window into independent WPF views and view models.

## 4. Navigation and interface
- [x] Add Home with contextual setup help, recent songs, notifications, online count, launch and creation actions. Keep My Customs as default for configured installs.
- [x] Move import under Library, add Ctrl+B, extend Ctrl+K search beyond 40 tracks and wrap crowded controls.
- [x] Preserve the notebook, spotlight and particle layers, Rock Meter and theme resources. Fix paperclip overlap and GPU settings label contrast.
- [x] Add resumable guided setup with optional game selection, snapshot verification and links to import and creation.
- [x] Add session notification search, unread counts, dismiss and clear, duplicate grouping and privacy clearing.
- [x] Set per-monitor V2 awareness before WPF loads. Check real hidden window handles and work-area limits, simulate 125–200% scaling on all ten pages, and check Highway editor controls at three sizes.
- [ ] Test moving the running app across physical displays with different scaling and verify physical controller navigation.

- [x] Add a first-visit prompt, compact notification drawer, shared sidebar highlights, themed selectors and achievement medals.
- [x] Add practice goals, seven-day activity, a highway picker, local cover overrides and elapsed-time Star Power.

## 5. Library and saves
- [x] Add album grid, song details, score and project filters, empty actions, queue pause/removal and backup history verification.
- [x] Request Windows Recycle Bin for manual deletion. Availability depends on drive and OS settings.
- [x] Add local deleted-song recovery, opt-in retention, named dynamic playlists and paged downloads with pause, resume, reorder, status and peer retry.
- [x] Recycle a disposable real chart copy on Windows and recover it from the local archive. Verify restored bytes and the untouched source.
- [x] Test live queue reordering, removal, manual retry, pause, cooldown and mid-read cancellation with two simulated peers and local streams. Limit automatic retries to new events after a five-minute cooldown in the same app session.
- [ ] Verify reordering, cancellation and retries across two live clients.

- [x] Add direct song download speed limits, cancellation before install and an optional local queue.

## 6. Multiplayer
- [x] Add chat and next-song votes for trusted connected peers through the existing app relay, integrate picks into drafts, record local match history, separate background transfers from active peer selection and support stopping between tracks.
- [x] Add two-minute rematch proposals for shared songs, with replies and alternating pick suggestions. Ready Up stays separate.
- [x] Alternate picks with a shared series number and existing vote snapshots. Add clipboard invitations for Discord.
- [x] Evaluate direct resume. The current endpoint creates an encrypted package per request and the downloader buffers the response. Resuming safely requires a stable package identity across requests and a matching retained representation. Keep whole-file retry until both clients support that contract.
- [x] Test duplicate and out-of-order rematch offers with local state machines. Remember resolved and simultaneous proposals through expiry.
- [ ] Test delivery and ordering with two updated clients.

## 7. ONOGAMI Studio
- [x] Add simple mode, five chart presets, .chart single-guitar note editing across existing difficulties, sustains, undo/redo and save-as-copy.
- [x] Persist the local batch queue, retain failed jobs and link Chart Doctor from song details.
- [x] Copy and paste four beats of fretted notes across difficulties with grouped undo. Set tempo and named sections in existing chart blocks.
- [x] Show a tempo-aware waveform, loop the visible four beats and regenerate a selected lower-difficulty passage from Expert.
- [x] Add manual draft history and optional autosave for Song Creator inputs, artwork, preview and trim settings.
- [x] Save optional project versions containing the selected source audio, chart and draft. Verify SHA-256 and restore to a separate folder.
- [x] Preview anchored timeline audio and edit timing anchors with undo and redo.
- [x] Add optional source stem archives and verify six synthetic tracks totaling 96 MiB. Reject damaged archives and clean up partial recovery folders.
- [ ] Verify playback on real hardware, including charts with offsets and timing anchors.

## 8. Community and statistics
- [x] Add score recap, copyable stats and a daily challenge using actual installed tracks.
- [x] Track monthly Highway Preview stats, quarterly note goals and an interactive annual recap. Count a preview once when results remain visible at close.
- [x] Add local seeded tournaments with score correction and per-song performance history.
- [x] Add optional community chart ratings via offline ballot codes. Display only locally collected votes. No public ranking service.

## 9. Accessibility and customization
- [x] Add larger content option, reduced-motion shortcut, independent effect volume, labeled controls and additional streamer masking.
- [x] Add a high-contrast stage palette and optional matching symbols for the highway notes, targets and chart grid.
- [x] Add optional main-window controller navigation with device prompts, focus outline and filtered song browsing. Add screen reader names for virtualized song rows and actions.
- [x] Save per-theme accent choices with contrast checks and a reset control.
- [x] Add command palette and selected modal controller navigation, shelf browsing and tournament score pad.
- [x] Add a controller keyboard for search, song fields and supported dialogs. Navigate confirmation dialogs, the timeline, tags and presets.
- [x] Add pad controls to support, account setup, backup codes, passphrase prompts, library migration and victory dialogs. Add editable text and masked replacement input.
- [x] Add keyboard and controller editing to all seven Settings knobs and verify Windows UI Automation ranges offline.
- [ ] Audit with a screen reader and verify live background contrast. Test calibration, controller tester and native file pickers separately.

## 10. Release preparation
- [x] Document local build, test commands, installer separation and new controls in README.
- [x] Render six sanitized UI previews and a local walkthrough in bin/Studio-Preview. Document hardware checks. Verify the local publish includes the compiler dictionaries, toolkit and FFmpeg.
- [x] Test clean payload install, upgrade and rollback through Inno Setup on a disposable directory. Check executable and compiler hashes, excluded files and preservation of synthetic backups and user dictionaries. Keep silent relaunch under installer control.
- [ ] Run signed installer checks in a disposable Windows environment including registration, permissions, shortcuts, live update relaunch and uninstall. Keep distribution separate.

## 11. Final audio pass
- [ ] Revisit crowd chanting last. The crowd was inaudible in a listening test. Compare crowd solo, dry audio and matched-level combined audio on the same passage. Check audible group phrasing and the compiled in-game mix before marking complete.

## Validation
Run the commands in README on Windows with .NET 10. The isolated regression suite uses temporary game and career files, fake PAK operations and an optional FFmpeg tone. UI checks load six palettes, test five fret symbols, lay out ten static pages at three widths in Dark and High Contrast and check virtualized rows and recycled accessibility names across 100 to 5,000 synthetic items. The shell test removes event handlers, replaces custom controls and skips startup. It does not validate live animations, real songs, multiplayer, production accounts, the installer or the running game.
