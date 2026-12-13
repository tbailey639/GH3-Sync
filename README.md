# GH3-Sync

A desktop companion for **Guitar Hero III: Legends of Rock (PC)** that lets players sync custom songs peer-to-peer, manage accounts and friends, create new playable charts, convert Clone Hero tracks, and protect career save files.

![GH3-Sync Home](docs/screenshots/home.jpg)

---

## Core Features

### Peer-to-Peer Song Library Sync & Offline Queue
- **Side-by-Side Comparison**: Connect with a friend to compare installed Guitar Hero III custom songs and see what is missing on either side.
- **Direct & Relayed Transfers**: Transfers songs directly over your local network or UPnP/NAT traversal when available, falling back automatically to an encrypted WebSocket relay when peers are behind strict NATs.
- **Offline Friend Catalogs**: Browse a friend's synced song list even while they are offline and queue missing tracks to download automatically as soon as they launch GH3-Sync or keep it running in the system tray.
- **Library Management**: Scan `DATA\SONGS`, inspect `.sgh` setlists, remove duplicate or unwanted custom tracks, and launch batch actions directly from your song list.

![GH3-Sync My Customs](docs/screenshots/my-customs.jpg)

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

![GH3-Sync Settings & Hardware](docs/screenshots/settings.jpg)

---

### Adjusting Settings knobs

On a controller, press Select on a knob. Up and Down make small adjustments. Left and Right take bigger steps. The controller bar shows the proposed value. Press Select to apply or Back to cancel.

On a keyboard, Tab to a knob. Arrow keys adjust immediately, Page Up and Page Down take larger steps, and Home and End jump to the limits.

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

For offline library measurements, run `dotnet run --project tools/UiChecks -- "C:\path\to\Custom_Songs"`. This reads project file sizes and decodes local cover images at both thumbnail sizes. Timings cover those operations and synthetic scroll jumps. Allocation counts exclude native WPF memory.

For optional offline setlist recovery checks, run `dotnet run --project tools/PakChecks -- "C:\path\to\DATA\customs.pak.xen"` with the toolkit DLLs and QBDebug dictionary in `tools/compiler`. The input should be a populated custom setlist. The harness reads the original, performs all edits on a temporary copy, and uses simulated career files and session state.

### Installer file checks

Run `dotnet publish GH3-Sync.csproj -c Release -r win-x64 --self-contained true -o bin/Studio-Win64` for the candidate. Keep the previous Windows publish in a separate directory before rebuilding. From the repository root, use PowerShell 7 and run `./tools/Check-InstallerPayload.ps1 -Prior bin/Previous-Win64` with the path to that earlier publish. The two builds must differ. Use `-Compiler` to override the Inno Setup 7 compiler path.

The fixture compiles only the file list into temporary installers under obj. It installs the prior build, overlays the candidate and restores the prior executable. Both versions use the current bundled compiler files. The test omits registration, elevation, shortcuts, uninstallation, signing and app launch. A production upgrade still needs testing in a disposable Windows environment.

### Hardware and recovery checks

- The main window and Highway Preview use per-monitor scaling and fit within the available desktop. On smaller displays the controls scale down together. Highway editor controls wrap when the loop and editing tools need more space. Use F11 for fullscreen in the main window.

- Run **Settings → Scan hardware & files** before troubleshooting compilation. Check the selected game folder first. Use **Fix files** for missing supported components and check the follow-up result.
- **Check GPU** reports Windows rendering and Demucs separately. Enable **Use CUDA for Demucs when available** and save the setting before checking. On NVIDIA machines with CPU-only PyTorch, choose **Fix files** beside **Check GPU**. Review the repair prompt before starting the download. The built-in repair reinstalls the portable packages and rechecks the device. Look for a successful CUDA calculation. CPU separation remains available for other setups.
- Under **ONOGAMI → Draft history**, select **Include stems** before **Save with files** to archive available guitar, vocals, bass, drums, piano and other WAVs under `stems/htdemucs_6s/<audio filename without extension>` beside the selected audio. Leave room for the archive and a full restored copy. Restore writes to a fresh folder with the audio named song and the matching stems under `stems/htdemucs_6s/song`. Existing drafts without stems still load.
- For an optional Windows recycle test, append `-- --recycle-copy "C:\path\to\notes.chart"` to the regression command without the FFmpeg argument. One disposable chart copy goes to the Windows Recycle Bin. The original remains in place.

### Development branch guide

- **Community chart ratings** appear on search results with a chart ID. Choose one to five stars, copy your code and share it yourself. Friends can paste it on the same chart. Reimporting an updated ballot replaces its previous score. Sorting uses your vote and imported codes on this PC. Codes are unverified and contain a chart ID, a random per-chart ballot ID and the score. No ratings are uploaded.
- **Controller typing** supports editable app text fields and masked password replacement. Apply replaces the field. Back cancels. Password entry starts empty. Anyone watching the screen can see the key highlights, so use a physical keyboard for private entry when sharing a screen.

- **Test a song** on Home opens the highway picker. Choose a project or browse for a local .chart, then select Playable Practice and Play. The default frets are A S J K L. Space strums and Right Shift activates Star Power at half charge. The full meter lasts 12 seconds of active play.
- **Today’s practice** shows progress and a seven-day breakdown from your last 500 qualifying Highway Preview runs. Change goal cycles between 100, 250, 500 and 1,000 hits. Standalone charts without a library song ID do not count.
- **Cover art** uses local files and embedded artwork where available. Open a Home tile and choose a cover to link a local image or reset it to restore automatic detection. Tracks without art receive a generated record sleeve.
- **Home** shows a tour recap, recent tracks, a daily pick, in-session alerts and queued downloads. Opt into Home at startup or keep My Customs. Ctrl+B toggles the sidebar. Ctrl+K searches commands, songs and friends.
- **Controller navigation** is optional in Settings → General & Paths. With the main window active, use the D-pad to move, A or Cross to select and B or Circle to go back. Shoulder buttons switch pages. Start opens Home. X or Square jumps to the filtered setlist. There, select previews audio, X or Square toggles lobby membership, and Y or Triangle toggles a favorite. Guitar controls use strum, green to select, red to go back, blue for songs or lobby, yellow for favorite and orange for the next page. Release the buttons after connecting. Use Back to exit the command palette and supported dialogs. Select a supported text field to open the controller keyboard. This includes song and notification search, the command palette, song metadata, timeline markers, setlist names and tournament scores. Apply commits edits and Back cancels. The keyboard supports Latin letters, digits and basic punctuation. Some dialogs and system file pickers still require a keyboard or mouse.
- **Recent notifications** opens under the Home bell. Escape and controller Back dismiss the drawer. It keeps the latest 50 alerts in memory. Search titles or details, filter unread items, mark all read, dismiss one or clear all. Consecutive identical alerts within 30 seconds are grouped. Streamer privacy clears the list and suspends recording.
- **Theme accents** in Settings → Appearance & Overlay lets you pick a color or type #RRGGBB. Apply stores it only for the active theme. Reset restores the original accent. The editor checks the stage, card and selected navigation colors at a minimum contrast of 4.5 to 1, or 7 to 1 for High Contrast. Animated backgrounds and custom controls can vary.
- **Guided setup** on Home checks the folder for GH3.exe, offers a verified snapshot of current saves and setlist, then links to import or creation. All steps are optional. Pause saves your step. Finish closes the guide.
- **Settings → Appearance & Overlay** offers High Contrast and an independent option for matching lane shapes on Highway Preview gems, targets and the chart editor. Both are optional. The notebook retains its paper styling.
- **Year in review** on Home shows monthly Highway Preview activity starting with this version. Play mode runs with a song ID and at least 15 hits count, including partial runs. A quarter starts in January, April, July or October with goals of 1,000, 5,000 and 10,000 hits. The local monthly totals exclude imported career scores and store no track names. Select a month for details or copy a year summary.
- **Getting started** opens a welcome dialog once for this update and stays available under Settings → General & Paths. Finish or pause to hide it. Change startup, controller and display preferences there. Use ☰ or Ctrl+B to toggle navigation. Controller Back restores a hidden sidebar from the main page.
- **On rotation** on Home lets you switch between Favorites, Recently updated and Recently played. Use the arrows to browse beyond 20 songs or move left and right on a cover with the controller. Select a cover to view details or favorite it. The bell opens session notifications. Open Account & Profile for your profile and trophy wall.
- **Performance history** keeps the last 500 qualifying Highway Preview runs locally. Song details compare accuracy across up to eight runs matching the latest difficulty and speed. This includes partial runs and starts with this update.
- **Setlist Draft** builds a best of three from installed songs. When connected to a trusted friend, both players can select the same series number to alternate first pick using existing votes and shared song IDs. Compare the preview on both PCs before replacing your setlist. With two songs the opener repeats as the decider. Copy invite puts song titles and artists on the clipboard for manual sharing. Opening the draft does not send messages or refresh the relay.
- **Tournaments** under Your tour saves one local bracket for 2–16 players. Enter names in seed order and record results or undo the last score. Controller navigation adds a score pad. Copy bracket puts Markdown on your clipboard. No invitations are sent.
- **Keep offline requests local until I start them** in Home → Downloads is optional. It skips new queue notifications and automatic queue downloads. It cannot retract earlier requests. Other online features still use the network. Cancel before installation to hold a queued song until Start song. Speed limits apply to individual direct song downloads only, not relay transfers.
- **Downloads** on Home shows 25 items per page. Move songs up or down to change the order for each friend. Trusted friends can transfer independently. Pause takes effect between songs. Resume tries pending friends again. Retry peer retries that friend's waiting songs immediately, leaving held tracks alone. If discovery or a transfer fails, automatic attempts for those tracks wait at least five minutes within the current session. A new online status or queue resume can then trigger another attempt. There is no background retry timer.
- **My Customs** retains the notebook. Album grid opens song details. Smart filters include unscored songs, full combos, projects and shared songs. Select All applies to the filtered list. Manual removals request Windows Recycle Bin where supported. A career snapshot does not include original song audio.
- **Custom playlists** in My Customs saves named rules for artist, title, album, release years, tag, favorites and installation. Text fields match parts of words. Tags match exactly, ignoring case. Leave years blank to include songs with no year. Other filters still apply. Use Clear to reset the view.
- **Deleted songs** under Career Saves lists verified local archives made by manual single and batch removal. Archives include compiled files and any project files selected for removal. They can be large and are stored unencrypted in `%LOCALAPPDATA%\GH3-Sync\DeletedSongs`. Retention defaults to 0 days (keep indefinitely). A positive value removes expired copies on list refresh, including when applying that value. Recovery requires the original folders. Close GH3 and end temporary sessions first. Conflicting files stop recovery. After interruption, retry with the archive intact. Recovery merges the installed song into the current setlist and may change its position. Earlier deletions and automatic cleanup are excluded.
- **Song Creator** offers simple mode and presets. Edit .chart supports existing single-guitar tracks, quarter-beat steps, sustains and undo/redo. Copy four beats of fretted notes and sustains, then paste at the first visible beat on any existing guitar difficulty. Conflicting notes block the paste. Set BPM and Set section edit events on the first visible beat in existing SyncTrack and Events blocks. Blank fields indicate no event at that exact beat. Tempo edits change playback timing. Save a new file, then preview it. The Windows user's local queue is saved under `%LOCALAPPDATA%\GH3-Sync\studio-queue.json`, including project paths and selected cover data. Failed jobs stay queued.
- **Timeline audio** uses the Song Creator audio file or a nearby song track. Choose audio overrides the editor preview only. Loop 4 beats plays the visible range in mono at the preview volume. The waveform follows the chart offset and BPM changes. It uses the original audio before compiler trim or mix settings. Set or remove a timing anchor at the first visible beat using seconds before the chart offset. The editor reads and writes SyncTrack A events in microseconds. It scales the intervening BPM timing proportionally between anchors and resumes the BPM map after the last one. Anchor edits support undo and redo. The compiler and game may interpret anchors differently. Windows over 30 seconds disable audio preview. Changing the range or tempo stops playback.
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
