# GH3-Sync development checklist

The development branch starts from main at a1ffb32. The first recovery checkpoint is 23540b7. Checked items describe local implementation. See the validation section for the limits of the tests. The four-page GH3-Sync and GH3-Sync-Admin feature reference describes existing features across separate applications. No Admin deployment or live Worker change is included here.

## 1. Reliability
- [x] Share the song comparison between list, batch transfer and offline queue. Distinguish installed audio and charts from project-only songs.
- [x] Compare chart and audio SHA-256 independently. Read slot order only when tier and download arrays can both be mapped and agree.
- [x] Preserve failed session cleanup for retry. Preserve the backup, check kept files and avoid deleting pre-existing songs on re-sync.
- [x] Hash new paired snapshots. Check them before restore and preserve the current state in a separate snapshot.
- [x] Measure integrated loudness and true peak, skip unknown readings, use the chosen target, verify processed masters and report failed compilations.
- [x] Detect setlist changes between lobby installs and across restart. Use selective cleanup when changed and verify new pre-session backups before replacement.
- [ ] Test real PAK order and restoration with disposable game copies, including unrelated edits during a temporary session, staging and interrupted restore. Verify final in-game multistem audio separately.

## 2. Performance and testing
- [x] Virtualize notebook rows and album rows, cache thumbnails, discard outdated background scans and bound filtered selection.
- [x] Add diagnostic summary export, Windows build workflow and isolated checks.
- [x] Separate preview cache files by source path, size and modification time and ignore superseded conversions.
- [ ] Measure actual library scanning, scrolling, memory and thumbnail decoding. Extend common retry and error handling to remaining operations.

## 3. Maintainability
- [x] Separate core comparison, timeline, sound measurement, list control and dashboard, library, lobby and timeline handlers.
- [ ] Continue extracting the original window into independent WPF views and view models.

## 4. Navigation and interface
- [x] Add Home with contextual setup help, recent songs, notifications, online count, launch and creation actions. Keep My Customs as default for configured installs.
- [x] Move import under Library, add Ctrl+B, extend Ctrl+K search beyond 40 tracks and wrap crowded controls.
- [x] Preserve the notebook, spotlight and particle layers, Rock Meter and theme resources. Fix paperclip overlap and GPU settings label contrast.
- [x] Add resumable guided setup with optional game selection, snapshot verification and links to import and creation.
- [x] Add session notification search, unread counts, dismiss and clear, duplicate grouping and privacy clearing.
- [ ] Test live DPI and physical controller navigation.

## 5. Library and saves
- [x] Add album grid, song details, score and project filters, empty actions, queue pause/removal and backup history verification.
- [x] Request Windows Recycle Bin for manual deletion. Availability depends on drive and OS settings.
- [x] Add local deleted-song recovery, opt-in retention, named dynamic playlists and paged downloads with pause, resume, reorder, status and peer retry.
- [ ] Validate Windows recycling and recovery against disposable real projects. Test queue reordering and retries between two live clients, then add in-flight cancellation.

## 6. Multiplayer
- [x] Add chat and next-song votes for trusted connected peers through the existing app relay, integrate picks into drafts, record local match history, separate background transfers from active peer selection and support stopping between tracks.
- [x] Add two-minute rematch proposals for shared songs, with replies and alternating pick suggestions. Ready Up stays separate.
- [ ] Test delivery and ordering with two updated clients. Add coordinated draft turn rotation, byte-range resume, bandwidth caps and invitations through Discord.

## 7. ONOGAMI Studio
- [x] Add simple mode, five chart presets, .chart single-guitar note editing across existing difficulties, sustains, undo/redo and save-as-copy.
- [x] Persist the local batch queue, retain failed jobs and link Chart Doctor from song details.
- [x] Copy and paste four beats of fretted notes across difficulties with grouped undo. Set tempo and named sections in existing chart blocks.
- [x] Show a tempo-aware waveform, loop the visible four beats and regenerate a selected lower-difficulty passage from Expert.
- [x] Add manual draft history and optional autosave for Song Creator inputs, artwork, preview and trim settings.
- [x] Save optional project versions containing the selected source audio, chart and draft. Verify SHA-256 and restore to a separate folder.
- [ ] Verify playback on real hardware, including charts with offsets, and add timing anchor support. Validate source recovery with large multi-stem projects.

## 8. Community and statistics
- [x] Add score recap, copyable stats and a daily challenge using actual installed tracks.
- [x] Track monthly Highway Preview stats, quarterly note goals and an interactive annual recap. Count a preview once when results remain visible at close.
- [ ] Add community ratings, expanded tournaments and per-song performance trends.

## 9. Accessibility and customization
- [x] Add larger content option, reduced-motion shortcut, independent effect volume, labeled controls and additional streamer masking.
- [x] Add a high-contrast stage palette and optional matching symbols for the highway notes, targets and chart grid.
- [x] Add optional main-window controller navigation with device prompts, focus outline and filtered song browsing. Add screen reader names for virtualized song rows and actions.
- [x] Save per-theme accent choices with contrast checks and a reset control.
- [ ] Extend controller support to custom dialogs, text entry and the command palette. Audit with a screen reader and verify live background contrast.

## 10. Release preparation
- [x] Document local build, test commands, installer separation and new controls in README.
- [ ] Add sanitized screenshots and video, hardware guidance, clean-install tests and upgrade/rollback verification. Keep publishing separate.

## Validation
Run the commands in README on Windows with .NET 10. The isolated regression suite uses temporary game and career files, fake PAK operations and an optional FFmpeg tone. UI checks load six palettes, test five fret symbols, lay out ten static pages at three widths in Dark and High Contrast and check virtualized rows and recycled accessibility names across 100 to 5,000 synthetic items. The shell test removes event handlers, replaces custom controls and skips startup. It does not validate live animations, real songs, multiplayer, production accounts, the installer or the running game.
