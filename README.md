# GH3-Sync

Manage custom songs for Guitar Hero III on Windows, build charts from audio, and match setlists with friends before a multiplayer session.

[Download GH3-Sync for Windows x64](https://github.com/tbailey639/GH3-Sync/releases/latest/download/GH3-Sync-Setup.exe)

If you have a 1.1.x build or the earlier 1.0.0, run the installer manually. The update checker won't offer a lower or identical version number.

![Home with practice goals and recent songs](docs/screenshots/home.jpg)

## First run

1. Install GH3-Sync and open Settings. Check that the game folder contains `GH3.exe`.
2. Open Career Saves and take a snapshot before changing your setlist. Keep the save and its matching custom setlist together.
3. Open Import & Convert to bring in a Clone Hero folder or song archive. You can also use Song Creator to start from audio or an existing chart.
4. Find the song in My Customs. Use Highway Preview to check timing before you launch GH3.

The installer includes the compiler and FFmpeg. Install the optional stem separation and audio import tools from Tools & Stems if you need them.

![My Customs song list](docs/screenshots/my-customs.jpg)

## Playing with friends

Open Friends & Trust and search by stage name or friend code. Pick the request type before sending. The other player sees the same choice in Notifications.

| Request | What you can do |
| --- | --- |
| Add Friend | Sync songs for the current session. Temporary songs clear when you end the session or exit GH3. |
| Add Trusted Friend | Sync temporarily, keep individual songs, or queue downloads while your friend is offline. |

To change an existing friendship, open the player's profile and select **Request trusted friendship**. The other player needs to accept.

Use the same build on both PCs. Enable direct installation in Settings for temporary sync. Open **Sync Songs** on your friend's profile, compare libraries, then sync the songs you plan to play. Once both players have the songs, use Ready Up in the lobby.

If cleanup stops because a file is in use, close GH3 and retry **End Session & Clean Up**.

## Building on Windows

Install the .NET 10 SDK. Place FFmpeg at `tools/compiler/ffmpeg.exe` before packaging. The executable is included in the installer but isn't tracked in Git.

```powershell
dotnet publish GH3-Sync.csproj -c Release -r win-x64 --self-contained true
dotnet run --project tools/RegressionTests -- tools/compiler/ffmpeg.exe
dotnet run --project tools/UiChecks
```

Compile `Setup-Installer.iss` with Inno Setup 7 to create `dist/GH3-Sync-Setup.exe`.

[Credits](CREDITS.md) · [Report a bug](https://github.com/tbailey639/GH3-Sync/issues)
