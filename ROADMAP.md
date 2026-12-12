# GH3-Sync development checklist

The starting point for Phase 1 is main at a1ffb32. Checked items have build or isolated test coverage. Live multiplayer, the real PAK compiler and installed-game behavior still need integration testing.

## 1. Reliability
- [x] Use one song ID comparison for lobby display, full catalogs and downloads. Report partial transfers.
- [x] Preserve recovery state on cleanup failure, protect existing songs from temporary deletion and retry cleanup.
- [x] Exercise isolated comparisons, restart, locked files, kept tracks and stale backups.
- [ ] Verify chart and audio hashes, installed vs project-only songs, and setlist slot ordering separately.
- [ ] Test with disposable GH3 fixtures and two clients, including staging, concurrent library changes, crash recovery and backup restore.
- [ ] Measure integrated LUFS and true peak, honor the configured target, surface failed measurements and verify compiled audio.

## 2. Performance and testing
- [ ] Benchmark 100 to 5,000 songs. Virtualize rows, cache artwork and metadata, cancel stale work.
- [ ] Standardize errors, retries and diagnostic export. Automate Windows builds and isolated regression checks.

## 3. Maintainability
- [ ] Extract library and lobby views and view models incrementally. Preserve settings and old data formats.

## 4. Navigation and UI
- [ ] Dashboard, setup wizard, collapsible navigation, global search, notifications and responsive toolbars.
- [ ] Verify five themes, keyboard access and scaled displays before switching defaults.

## 5. Library and saves
- [ ] Album grid, smart playlists, detail view, empty states, download manager, recycle bin and backup timeline.

## 6. Multiplayer
- [ ] Invitations, voting, turn selection, chat, progress, resume, reconnect, bandwidth controls and match history.

## 7. ONOGAMI Studio
- [ ] Simple and advanced modes, presets, quality reports, timeline editing, section regeneration, autosave and project history.

## 8. Community and statistics
- [ ] Personal dashboard, discovery, ratings, challenges, activity, tournaments and shareable recaps.

## 9. Accessibility and customization
- [ ] Couch mode, controller prompts, text scaling, contrast, fret indicators, screen reader labels, motion and volume controls.

## 10. Release preparation
- [ ] Document clean builds separately from signing. Add screenshots, hardware requirements, troubleshooting and compatibility notes.
- [ ] Verify upgrade and rollback with disposable data. Keep publication separate from development.

Run the isolated checks on Windows with the .NET 10 SDK using `dotnet run --project tools/RegressionTests/RegressionTests.csproj`. The test project substitutes file fixtures for the game index and uses temporary application data.
