# GH3-Sync

A desktop companion for **Guitar Hero III: Legends of Rock (PC)** that lets players sync custom songs peer-to-peer, manage accounts and friends, create new playable charts, convert Clone Hero tracks, and protect career save files.

---

## Core Features

### Peer-to-Peer Song Library Sync & Offline Queue
- **Side-by-Side Comparison**: Connect with a friend to compare installed Guitar Hero III custom songs and see what is missing on either side.
- **Direct & Relayed Transfers**: Transfers songs directly over your local network or UPnP/NAT traversal when available, falling back automatically to an encrypted WebSocket relay when peers are behind strict NATs.
- **Offline Friend Catalogs**: Browse a friend's synced song list even while they are offline and queue missing tracks to download automatically as soon as they launch GH3-Sync or keep it running in the system tray.
- **Library Management**: Scan `DATA\SONGS`, inspect `.sgh` setlists, remove duplicate or unwanted custom tracks, and launch batch actions directly from your song list.

### Account, Profiles, Friends & Recovery
- **Account & Profile Tab**: Upload a compressed profile photo, edit your Stage Name, pick your Favorite Song, manage your password with show/hide confirmation checks, view, regenerate, or download backup recovery codes (`.txt`), configure security questions, and sign out or switch accounts safely without touching local GH3 songs.
- **Live Friend Search & Offline Requests**: Search players in real time as you type with avatars, online/offline status, and song counts, and send friend requests even while they are offline.
- **Multi-Method Account Recovery**: Restore your Stage Name, Friend Code, avatar, favorite song, and Friends List on any new PC using your Password, Backup Codes (`ROCK-...`), Security Questions, or an Owner Reset Code (`RST-...`).

### Onogami Song Creator
- **Audio to Playable GH3 Song**: Turn an MP3, OGG, WAV, or FLAC file into a ready-to-play Guitar Hero III custom song installed directly into your game directory.
- **Stem Isolation & Charting**: Separates guitar, bass, rhythm, drums, vocals, and crowd chanting tracks, detects BPM/beatgrids, and charts sustained notes, chords, and solos across Expert, Hard, Medium, and Easy difficulties.
- **Re-Chart & Batch Mode**: Queue multiple songs from your library to re-chart or refresh crowd audio together.
- **Practice & Preview Highway**: Preview notes scrolling down the five-fret highway in real time before building.

### Clone Hero Converter
- **One-Click & Batch Conversion**: Import Clone Hero `.chart` or `.mid` song folders and compile them into Guitar Hero III PC format with album art, audio stems, and setlist entries.

### Career Saves & Online Setup
- **Save Backups & Repair**: Back up `.sgh` career progress files locally and repair common save corruption issues.
- **OpenSpy Patcher**: Configure Guitar Hero III PC to connect to community OpenSpy servers with automatic hosts restoration.

---

## Installation

1. Download **`GH3-Sync-Setup.exe`** from the [Latest Release](https://github.com/tbailey639/GH3-Sync/releases/latest).
2. *(Optional, shows verified publisher locally)* Download `MadScientist.cer` and run `Install-Certificate.bat` as Administrator to trust the `Mad Scientist` code-signing certificate in your local Trusted Root & Trusted Publishers store.
3. Run **`GH3-Sync-Setup.exe`** and launch **GH3-Sync**.
4. Finish your **Account Setup** (keep your Stage Name & Friend Code, set your Password, save your Backup Codes, and optionally add Security Questions), and point the app to your **Guitar Hero III** installation folder if needed.

---

## Building from Source

Requirements on Windows x64:
- **.NET 10 SDK** (`net10.0-windows`)
- **Inno Setup 6 / 7** (`ISCC.exe`) for building `GH3-Sync-Setup.exe`

```powershell
dotnet publish GH3-Sync.csproj -c Release -r win-x64 --self-contained true
dotnet run --project tools/RegressionTests/RegressionTests.csproj
dotnet run --project tools/UiChecks/UiChecks.csproj
```

The desktop build and isolated checks do not require installer signing. The maintainer's release scripts in `dist` are local. FFmpeg is separate from a clean checkout. To run the optional normalization check, append `-- "C:\path\to\ffmpeg.exe"` to the regression command. The application's `--self-test` is an integration suite that uses live services. Use a separate test profile for it.

### Development branch guide

- **Home** shows a tour recap, recent tracks, a daily pick, in-session alerts and queued downloads. Opt into Home at startup or keep My Customs. Ctrl+B toggles the sidebar. Ctrl+K searches commands, songs and friends.
- **Controller navigation** is optional on Home. With the main window active, use the D-pad to move, A or Cross to select and B or Circle to go back. Shoulder buttons switch pages. Start opens Home. X or Square jumps to the filtered setlist. There, select previews audio, X or Square toggles lobby membership, and Y or Triangle toggles a favorite. Guitar controls use strum, green to select, red to go back, blue for songs or lobby, yellow for favorite and orange for the next page. Release the buttons after connecting. Text entry, custom dialogs and the command palette may still require a keyboard or mouse.
- **Recent notifications** on Home keeps the latest 50 alerts in memory. Search titles or details, filter unread items, mark all read, dismiss one or clear all. Consecutive identical alerts within 30 seconds are grouped. Streamer privacy clears the list and suspends recording.
- **Theme accents** in Settings → Appearance & Overlay lets you pick a color or type #RRGGBB. Apply stores it only for the active theme. Reset restores the original accent. The editor checks the stage, card and selected navigation colors at a minimum contrast of 4.5 to 1, or 7 to 1 for High Contrast. Animated backgrounds and custom controls can vary.
- **Guided setup** on Home checks the folder for GH3.exe, offers a verified snapshot of current saves and setlist, then links to import or creation. All steps are optional. Pause saves your step. Finish closes the guide.
- **Settings → Appearance & Overlay** offers High Contrast and an independent option for matching lane shapes on Highway Preview gems, targets and the chart editor. Both are optional. The notebook retains its paper styling.
- **Year in review** on Home shows monthly Highway Preview activity starting with this version. Play mode runs with a song ID and at least 15 hits count, including partial runs. A quarter starts in January, April, July or October with goals of 1,000, 5,000 and 10,000 hits. The local monthly totals exclude imported career scores and store no track names. Select a month for details or copy a year summary.
- **Downloads** on Home shows 25 items per page. Move songs up or down to change the order for each friend. Trusted friends can transfer independently. Pause takes effect between songs. Resume tries pending friends again. Retry peer retries that friend's queue.
- **My Customs** retains the notebook. Album grid opens song details. Smart filters include unscored songs, full combos, projects and shared songs. Select All applies to the filtered list. Manual removals request Windows Recycle Bin where supported. A career snapshot does not include original song audio.
- **Custom playlists** in My Customs saves named rules for artist, title, album, release years, tag, favorites and installation. Text fields match parts of words. Tags match exactly, ignoring case. Leave years blank to include songs with no year. Other filters still apply. Use Clear to reset the view.
- **Deleted songs** under Career Saves lists verified local archives made by manual single and batch removal. Archives include compiled files and any project files selected for removal. They can be large and are stored unencrypted in `%LOCALAPPDATA%\GH3-Sync\DeletedSongs`. Retention defaults to 0 days (keep indefinitely). A positive value removes expired copies on list refresh, including when applying that value. Recovery requires the original folders. Close GH3 and end temporary sessions first. Conflicting files stop recovery. After interruption, retry with the archive intact. Recovery merges the installed song into the current setlist and may change its position. Earlier deletions and automatic cleanup are excluded.
- **Song Creator** offers simple mode and presets. Edit .chart supports existing single-guitar tracks, quarter-beat steps, sustains and undo/redo. Copy four beats of fretted notes and sustains, then paste at the first visible beat on any existing guitar difficulty. Conflicting notes block the paste. Set BPM and Set section edit events on the first visible beat in existing SyncTrack and Events blocks. Blank fields indicate no event at that exact beat. Tempo edits change playback timing. Save a new file, then preview it. The Windows user's local queue is saved under `%LOCALAPPDATA%\GH3-Sync\studio-queue.json`, including project paths and selected cover data. Failed jobs stay queued.
- **Timeline audio** uses the Song Creator audio file or a nearby song track. Choose audio overrides the editor preview only. Loop 4 beats plays the visible range in mono at the preview volume. The waveform follows the chart offset and BPM changes. It uses the original audio before compiler trim or mix settings. Timing anchors and windows over 30 seconds disable audio preview. Changing the range or tempo stops playback.
- **Rebuild from Expert** simplifies the visible four beats for Easy, Medium or Hard. It keeps star power, limits chord sizes and shortens sustains at the next generated note or window edge. Open notes or modifiers in the destination and incoming sustains block replacement. Undo restores the original passage.
- **Draft history** in Song Creator saves incomplete inputs, selected artwork, trim points, tempo and creation options under `%LOCALAPPDATA%\GH3-Sync\StudioDrafts`. Manual versions remain until deleted. Optional autosave checks for changes every 15 seconds and retains ten versions across songs. Files are unencrypted. Regular drafts reference original files. **Save with files** archives the selected audio and chart in a manual ZIP version with SHA-256 checks. Restoring this version creates a new Studio folder under the parent you choose. Allow space for both the archive and recovered files. Import URLs, unsaved chart edits, other project files, stem caches and compiled game files are excluded. Restore opens a standalone form and leaves queued jobs unchanged.
- **Soundcheck** measures project masters, skips unknown measurements and keeps originals. Select Cancel Soundcheck in Studio Tools to stop. The meter measures the project master before game mixing.
- **Career Saves** records hashes for new snapshots. Verify checks those files. Older backups lack original hashes. A restore creates a snapshot of current files first when present.
- **Rematch** in lobby chat proposes the selected shared song to a connected trusted friend for two minutes. Both players need this version. Accepting updates the two song votes and suggests the other player choose next. Ready Up and game launch remain separate. No request is sent automatically.
- **Lobby** compares installed IDs. Verify files and slots uses the connected peer's latest catalog. Older clients may lack slot data. Chat and votes require a connected trusted friend and two updated clients. Messages use the app relay inbox and are not private from the service operator. Delivery is not guaranteed. Reconnect and refresh the comparison to resume missing tracks.

See [the development checklist](ROADMAP.md) for limitations and testing still needed.

---

## Credits

- Created by **Mad Scientist**
- Charting and conversion workflow powered by **Onogami**, **Onyx** (`onyxite-customs`), **Demucs**, **Basic Pitch**, and **FFmpeg**
- Relay, presence, and account directory backed by **Cloudflare Workers, Durable Objects & D1**

---

## License

Released under the [PolyForm Noncommercial License 1.0.0](LICENSE).
