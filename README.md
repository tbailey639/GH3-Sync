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
powershell -NoProfile -ExecutionPolicy Bypass -File dist\build_and_sign.ps1
bin\Release\net10.0-windows\win-x64\publish\GH3-Sync.exe --self-test
```

---

## Credits

- Created by **Mad Scientist**
- Charting and conversion workflow powered by **Onogami**, **Onyx** (`onyxite-customs`), **Demucs**, **Basic Pitch**, and **FFmpeg**
- Relay, presence, and account directory backed by **Cloudflare Workers, Durable Objects & D1**

---

## License

Released under the [PolyForm Noncommercial License 1.0.0](LICENSE).
