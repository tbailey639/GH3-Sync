param(
    [string]$Compiler = "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
    [string]$Prior = "bin\Release\net10.0-windows\win-x64\publish",
    [string]$Candidate = "bin\Studio-Win64"
)
$ErrorActionPreference = "Stop"
$repo = (Get-Item -LiteralPath "$PSScriptRoot\..").FullName
$work = New-Item -ItemType Directory -Path (Join-Path $repo ("obj\installer-check-" + [guid]::NewGuid().ToString("N")))
$target = Join-Path $work.FullName "Application"
$recipe = Get-Content -LiteralPath "$repo\Setup-Installer.iss" -Raw
# Only the payload list is exercised. No registry, app launch, elevation, uninstall or shortcuts.
$payload = [regex]::Match($recipe, '(?ms)^\[Files\]\s*(.*?)^\[').Groups[1].Value.Trim()
if (!$payload -or ($payload -split '\r?\n' | Where-Object { $_ -notmatch '^Source: "[^"]+"; DestDir: "\{app\}[^"]*";' })) {
    throw "Check the installer file list before running this fixture."
}
$payload = $payload.Replace('; Permissions: users-modify','')
function New-PayloadFixture([string]$build, [string]$name) {
    $folder = (Get-Item -LiteralPath (Join-Path $repo $build)).FullName
    $files = $payload.Replace('bin\Release\net10.0-windows\win-x64\publish\*', "$folder\*")
    $script = "$work\$name.iss"
    @"
[Setup]
AppName=GH3 Sync disposable payload check
AppVersion=1
AppId=GH3SyncFixture-$name
DefaultDirName=$target
SourceDir=$repo
OutputDir=$work
OutputBaseFilename=$name
PrivilegesRequired=lowest
Uninstallable=no
CreateUninstallRegKey=no
CloseApplications=no
RestartApplications=no
UsePreviousAppDir=no
DisableProgramGroupPage=yes
Compression=none
[Files]
$files
"@ | Set-Content -LiteralPath $script -Encoding utf8BOM
    & $Compiler /Qp $script | Out-Null
    if ($LASTEXITCODE) { throw "Inno compilation failed for $name." }
}
function Test-PayloadInstall([string]$name, [string]$expected, [string]$phase) {
    $process = Start-Process -FilePath "$work\$name.exe" -WindowStyle Hidden -Wait -PassThru -ArgumentList '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-'
    if ($process.ExitCode) { throw "$phase failed with exit code $($process.ExitCode)" }
    if ((Get-FileHash -LiteralPath "$target\GH3-Sync.exe").Hash -ne $expected) { throw "$phase executable differs" }
    foreach ($file in 'ffmpeg.exe','GH-Toolkit-Core.dll','QBDebug\keys.txt','MIDI\Sections.txt','List Files\Skeletons.txt','List Files\SongCategories.txt') {
        if ((Get-FileHash -LiteralPath "$target\tools\compiler\$file").Hash -ne (Get-FileHash -LiteralPath "$repo\tools\compiler\$file").Hash) {
            throw "$phase compiler mismatch for $file"
        }
    }
    if ((Test-Path "$target\cloudflare-worker") -or (Test-Path "$target\GH3-Sync.pdb")) { throw "Unexpected developer files" }
    foreach ($file in 'Backups\fixture.txt','QBDebug\keys_user.txt') {
        $path = "$target\tools\compiler\$file"
        if ($phase -eq 'Clean') {
            if (Test-Path $path) { throw "User data was bundled" }
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
            [IO.File]::WriteAllText($path, 'preserve')
        } elseif ([IO.File]::ReadAllText($path) -ne 'preserve') { throw "$phase overwrote user data" }
    }
    Write-Output "PASS $phase payload and compiler files"
}
try {
    $a = (Get-FileHash -LiteralPath "$repo\$Prior\GH3-Sync.exe").Hash
    $b = (Get-FileHash -LiteralPath "$repo\$Candidate\GH3-Sync.exe").Hash
    if ($a -eq $b) { throw "Use distinct builds to verify replacement." }
    New-PayloadFixture $Prior 'prior'
    New-PayloadFixture $Candidate 'candidate'
    Test-PayloadInstall 'prior' $a 'Clean'
    Test-PayloadInstall 'candidate' $b 'Upgrade'
    Test-PayloadInstall 'prior' $a 'Rollback'
} finally {
    $resolved = (Resolve-Path -LiteralPath $work.FullName).Path
    if ($resolved -eq $work.FullName -and $work.Parent.FullName -eq "$repo\obj" -and $work.Name -match '^installer-check-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
