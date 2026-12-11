# GH3-Sync

A desktop companion for **Guitar Hero III: Legends of Rock (PC)** that lets players sync custom songs peer-to-peer, manage friends, create new playable charts, convert Clone Hero tracks, and protect career save files.

---

## Core Features

### Peer-to-Peer Song Library Sync
- **Side-by-Side Comparison**: Connect with a friend to compare installed Guitar Hero III custom songs and see what is missing on either side.
- **Direct & Relayed Transfers**: Transfers songs directly over your local network or UPnP/NAT traversal when available, falling back automatically to an encrypted WebSocket relay when peers are behind strict NATs.
- **Library Management**: Scan `DATA\SONGS`, inspect `.sgh` setlists, remove duplicate or unwanted custom tracks, and launch batch actions directly from your song list.

### Stage Names, Friends & Offline Requests
- **Claimed Stage Names**: Reserve a unique Stage Name with a generated Recovery Key and optional passphrase so you can restore your identity and encrypted friends list on any PC.
- **Offline Friend Search & Requests**: Look up friends by Stage Name or Friend Code even when they are offline, and deliver pending requests as soon as they open the app.
- **Cryptographic Friend Verification**: Peer connections verify mutual friendship and public-key signatures before sharing setlists or files.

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
2. *(Optional, removes Windows publisher prompt on first run)* Download `MadScientist.cer` and run `Install-Certificate.bat` as Administrator to trust the `Mad Scientist` code-signing certificate in your local Trusted Root & Trusted Publishers store.
3. Run **`GH3-Sync-Setup.exe`** and launch **GH3-Sync**.
4. Choose your **Stage Name**, click **Claim & Protect Name** if you want a Recovery Key, and point the app to your **Guitar Hero III** installation folder if it was not detected automatically.

---

## Building from Source

Requirements on Windows x64:
- **.NET 10 SDK** (`net10.0-windows`)
- **Inno Setup 6** (`ISCC.exe`) for building `GH3-Sync-Setup.exe`

```powershell
dotnet publish GH3-Sync.csproj -c Release -r win-x64 --self-contained true
powershell -NoProfile -ExecutionPolicy Bypass -File dist\build_and_sign.ps1
bin\Release\net10.0-windows\win-x64\publish\GH3-Sync.exe --self-test
```

---

## Credits

- Created by **Mad Scientist**
- Charting and conversion workflow powered by **Onogami**, **Onyx** (`onyxite-customs`), **Demucs**, **Basic Pitch**, and **FFmpeg**
- Relay and directory signaling backed by **Cloudflare Workers & D1**

---

## License

Released under the [MIT License](LICENSE).
