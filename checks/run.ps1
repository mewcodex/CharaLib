#Requires -Version 7.4
param(
    [ValidateSet('Mathematician','ConceptGeneration','Aeonglass')]
    [string]$Sample = 'Mathematician',
    [ValidatePattern('^[A-Za-z0-9-]+$')]
    [string]$Session = 'v1',
    [string]$Runtime = 'F:\sts2modding-smoke\CharaLib',
    [string]$ArtifactsPath,
    [string]$SampleFile,
    [string]$WrongVersionCard,
    [string]$InvalidCallbackCard,
    [string]$InvalidCoverCard,
    [switch]$Workshop,
    [switch]$Restore,
    [switch]$Render,
    [switch]$AllCards,
    [ValidateSet('Png','Sdk','SdkPool','Catalogue','Preview','PreviewIsolation','Recovery','Unsupported','Archive','ArchiveDependency','ArchiveDependencyRejected','Update','External','Settings','Multiplayer')]
    [string]$Mode = 'Png',
    [switch]$SmallWindow,
    [ValidateRange(30, 300)]
    [int]$TimeoutSeconds = 100,
    [ValidateSet('zhs','eng')]
    [string]$Language = 'zhs',
    [switch]$FourByThree,
    [switch]$WithoutBaseLib,
    [switch]$ArchiveForContinue,
    [switch]$RepairForContinue,
    [switch]$LegacyArchiveForContinue,
    [ValidateSet('Queue','Deferred','Applied','Preflight','Failed','Recovered','Interrupted','Manage')]
    [string]$UpdateCheck,
    [string]$UpdateFixture,
    [ValidateSet('Arm','Clean','Host','Client')]
    [string]$MultiplayerCheck,
    [uint16]$MultiplayerPort = 38219,
    [string]$MultiplayerExtraCard,
    [switch]$MultiplayerMissing,
    [string[]]$PreviewCards
)

$ErrorActionPreference = 'Stop'
if ($Mode -eq 'Preview' -and (!$Render -or $Restore)) {
    throw 'Preview requires -Render and a fresh session.'
}
if ($Mode -eq 'PreviewIsolation' -and ($PreviewCards.Count -lt 2 -or $Restore)) {
    throw 'PreviewIsolation requires two or more prepared PNG cards and a fresh session.'
}
if ($Mode -eq 'Recovery' -and $Restore) { throw 'Recovery requires a fresh session.' }
if ($RepairForContinue -and ($Mode -ne 'Png' -or $Sample -ne 'Aeonglass' -or $ArchiveForContinue)) {
    throw 'RepairForContinue requires the Aeonglass PNG and alternate cover in a separate session.'
}
if ($LegacyArchiveForContinue -and (!$ArchiveForContinue -or !$Restore -or $Mode -ne 'Png')) {
    throw 'LegacyArchiveForContinue requires an existing archived PNG save and -ArchiveForContinue -Restore.'
}
if ($Mode -eq 'Update' -and (!$UpdateCheck -or !$UpdateFixture -or
    !(Test-Path -LiteralPath $UpdateFixture -PathType Container) -or ($Restore -eq ($UpdateCheck -eq 'Queue')))) {
    throw 'Update requires -UpdateFixture and -UpdateCheck. Use -Restore after Queue.'
}
if ($Mode -eq 'Multiplayer' -and (!$MultiplayerCheck -or ($Restore.IsPresent -ne ($MultiplayerCheck -eq 'Clean')))) {
    throw 'Use a fresh session for Arm, Host or Client. Use the Arm session with -Restore for Clean.'
}
if ($FourByThree -and (!$Render -or $Mode -notin 'Png','Preview','Update','Settings','Catalogue')) {
    throw 'FourByThree requires -Render and Png, Preview, Update, Settings, or Catalogue mode.'
}
$project = Split-Path $PSScriptRoot
$libraryDll = if ($ArtifactsPath) { "$ArtifactsPath/bin/CharaLib/release/CharaLib.dll" } else { "$project/bin/Release/net9.0/CharaLib.dll" }
$probeDll = if ($ArtifactsPath) { "$ArtifactsPath/bin/CharacterCardProbe/release/CharacterCardProbe.dll" } else { "$PSScriptRoot/bin/Release/net9.0/CharacterCardProbe.dll" }
$exe = Join-Path $Runtime 'SlayTheSpire2.exe'
if (!(Test-Path -LiteralPath $exe) -or $Runtime -notmatch 'sts2modding-smoke') {
    throw 'Supply a dedicated CharaLib smoke runtime with the game files and BaseLib.'
}
if (Get-CimInstance Win32_Process -Filter "Name='SlayTheSpire2.exe'" | Where-Object ExecutablePath -EQ ([IO.Path]::GetFullPath($exe))) {
    throw 'The dedicated test game is already running.'
}
$profile = if ($Mode -eq 'Png') { "CharacterCard-$Sample-$Session" } else { "CharaLib-$Mode-$Session" }
$phase = if ($Mode -eq 'Update') { $UpdateCheck.ToLowerInvariant() } elseif ($Mode -eq 'Multiplayer') {
    $MultiplayerCheck.ToLowerInvariant()
} elseif ($Restore) { 'restore' } else { 'import' }
$albumCheck = switch ($Mode) {
    Sdk { if ($Restore) { 'resume' } else { 'sdk' } }
    SdkPool { 'sdk-pool' }
    Catalogue { 'catalogue' }
    Preview { 'preview' }
    PreviewIsolation { 'preview-isolation' }
    Unsupported { 'unsupported' }
    Archive { 'archive' }
    ArchiveDependency { 'archive-dependency' }
    ArchiveDependencyRejected { 'archive-dependency-rejected' }
    Update { "update-$($UpdateCheck.ToLowerInvariant())" }
    External { 'external' }
    Settings { 'settings' }
    Multiplayer { "multiplayer-$phase" }
}
$size = if ($FourByThree) { @{X=1280;Y=960} } elseif ($Mode -in 'Preview','Catalogue' -and !$SmallWindow) {
    @{X=1920;Y=1080}
} else { @{X=1280;Y=720} }
$settings = Join-Path $env:APPDATA "$profile/default/1/settings.save"
if (!$Restore) {
    if (Test-Path -LiteralPath $settings) { throw 'Use a fresh session name to verify a first import.' }
    New-Item -ItemType Directory -Force -Path (Split-Path $settings) | Out-Null
    $profileSettings = @{
        language = $Language
        seen_ea_disclaimer = $true
        fullscreen = $false
        window_size = $size
        mod_settings = @{mods_enabled=$true}
    }
    if ($FourByThree) { $profileSettings.aspect_ratio = 'four_by_three' }
    $profileSettings | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $settings -Encoding utf8NoBOM
}
if (!(Test-Path -LiteralPath $settings)) { throw 'Import first with the same Sample and Session.' }
if ($Restore -and $FourByThree) {
    $profileSettings = Get-Content -LiteralPath $settings -Raw | ConvertFrom-Json -AsHashtable
    $profileSettings.window_size = $size
    $profileSettings.aspect_ratio = 'four_by_three'
    $profileSettings | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $settings -Encoding utf8NoBOM
}
New-Item -ItemType Directory -Force -Path "$Runtime/logs","$Runtime/mods/CharaLib","$Runtime/mods/CharacterCardProbe" | Out-Null
if ($Workshop) {
    if ($Mode -notin 'PreviewIsolation','Sdk','SdkPool','Catalogue','External','Settings','Preview') {
        throw 'Choose a test supported by the Workshop edition.'
    }
    $gallery = "$project/dist/workshop/CharaLib"
    Copy-Item -LiteralPath "$gallery/CharaLib.json","$gallery/CharaLib.dll" -Destination "$Runtime/mods/CharaLib"
} else {
    Copy-Item -LiteralPath "$project/CharaLib.json",$libraryDll -Destination "$Runtime/mods/CharaLib"
}
Copy-Item -LiteralPath "$PSScriptRoot/CharacterCardProbe.json",$probeDll -Destination "$Runtime/mods/CharacterCardProbe"
$packs = Get-ChildItem -LiteralPath "$Runtime/mods" -Directory | Select-Object -ExpandProperty Name
if ($WithoutBaseLib -and 'BaseLib' -in $packs) { throw 'This check requires a runtime without BaseLib.' }
if ($Mode -in 'Sdk','SdkPool','Catalogue') {
    New-Item -ItemType Directory -Force -Path "$Runtime/mods/SdkFixture" | Out-Null
    $sdkDll = if ($ArtifactsPath) { "$ArtifactsPath/bin/SdkFixture/release/SdkFixture.dll" } else { "$PSScriptRoot/fixtures/bin/Release/net9.0/SdkFixture.dll" }
    Copy-Item -LiteralPath "$PSScriptRoot/fixtures/SdkFixture.json",$sdkDll -Destination "$Runtime/mods/SdkFixture"
}
if ($Mode -eq 'Settings') {
    $settingsFixture = "$PSScriptRoot/fixtures/settings"
    $fixtureDll = if ($ArtifactsPath) { "$ArtifactsPath/bin/SettingsFixture/release/SettingsFixture.dll" } else { "$settingsFixture/bin/Release/net9.0/SettingsFixture.dll" }
    $fixtureDir = New-Item -ItemType Directory -Force -Path "$Runtime/mods/SettingsFixture"
    Copy-Item -LiteralPath "$settingsFixture/SettingsFixture.json",$fixtureDll -Destination $fixtureDir.FullName
}
$allowed = @('BaseLib','CharaLib','CharacterCardProbe')
if ($Mode -in 'Sdk','SdkPool','Catalogue') { $allowed += 'SdkFixture' }
if ($Mode -eq 'Preview') { $allowed += 'AeonglassMod','Chimera','AutoAnthony','defUltimate' }
if ($Mode -eq 'External') { $allowed += 'Mathematician' }
if ($Mode -eq 'Settings') { $allowed += @('Mathematician','SettingsFixture') }
if ($packs | Where-Object { $_ -notin $allowed }) { throw 'Unexpected normal mod in the smoke directory.' }
"[application]`nconfig/use_custom_user_dir=true`nconfig/custom_user_dir_name=`"$profile`"" |
    Set-Content -LiteralPath "$Runtime/override.cfg" -Encoding utf8NoBOM

$log = [IO.Path]::GetFullPath("$Runtime/logs/$profile-$phase.log")
$role = if ($SampleFile) { (Resolve-Path -LiteralPath $SampleFile).Path } else { [IO.Path]::GetFullPath("$project/dist/cards/$Sample.png") }
$capture = "$Runtime/logs/$profile"
if ($Mode -in 'Preview','PreviewIsolation','Settings','Catalogue') {
    New-Item -ItemType Directory -Force -Path $capture | Out-Null
}
$arguments = @('--force-steam','off','--log-file',"`"$log`"")
if ($Render) {
    $resolution = "$($size.X)x$($size.Y)"
    $arguments += @('--rendering-method','gl_compatibility','--windowed','--resolution',$resolution)
}
else { $arguments += '--headless' }
$process = Start-Process -FilePath $exe -WorkingDirectory $Runtime -ArgumentList $arguments -WindowStyle Hidden -PassThru `
    -RedirectStandardOutput "$log.stdout" -RedirectStandardError "$log.stderr" -Environment @{
        CHARACTER_CARD_TEST = if ($Mode -eq 'Png') { $role } else { $null }
        CHARALIB_WRONG_VERSION_CARD = if ($WrongVersionCard) { (Resolve-Path -LiteralPath $WrongVersionCard).Path } else { $null }
        CHARALIB_INVALID_CALLBACK_CARD = if ($InvalidCallbackCard) { (Resolve-Path -LiteralPath $InvalidCallbackCard).Path } else { $null }
        CHARALIB_INVALID_COVER_CARD = if ($InvalidCoverCard) { (Resolve-Path -LiteralPath $InvalidCoverCard).Path } else { $null }
        CHARACTER_CARD_TEST_RESTORE = [string][int]$Restore.IsPresent
        CHARACTER_CARD_TEST_SCREENSHOT = if ($Render -and (!$Restore -or $LegacyArchiveForContinue -or
            ($Mode -eq 'Update' -and $UpdateCheck -eq 'Manage'))) { "$log.png" } else { $null }
        CHARACTER_CARD_TEST_ALBUM = [string][int]$AllCards.IsPresent
        CHARALIB_ALBUM_CHECK = $albumCheck
        CHARALIB_CAPTURE_DIR = if ($Mode -in 'Preview','PreviewIsolation','Settings','Catalogue' -and $Render) { $capture } else { $null }
        CHARALIB_RECOVERY_CARD = if ($Mode -eq 'Recovery') { $role } else { $null }
        CHARALIB_WITHOUT_BASELIB = [string][int]$WithoutBaseLib.IsPresent
        CHARALIB_ARCHIVED_RUN = [string][int]$ArchiveForContinue.IsPresent
        CHARALIB_REPAIR_RUN = [string][int]$RepairForContinue.IsPresent
        CHARALIB_LEGACY_ARCHIVE_CHOICE = [string][int]$LegacyArchiveForContinue.IsPresent
        CHARALIB_UPDATE_FIXTURE = if ($Mode -eq 'Update') { (Resolve-Path -LiteralPath $UpdateFixture).Path } else { $null }
        CHARALIB_MULTIPLAYER_CARD = if ($Mode -eq 'Multiplayer') { $role } else { $null }
        CHARALIB_MULTIPLAYER_PORT = [string]$MultiplayerPort
        CHARALIB_MULTIPLAYER_EXTRA = if ($MultiplayerExtraCard) { (Resolve-Path -LiteralPath $MultiplayerExtraCard).Path } else { $null }
        CHARALIB_MULTIPLAYER_MISSING = [string][int]$MultiplayerMissing.IsPresent
        CHARALIB_PREVIEW_PROBES = if ($Mode -eq 'PreviewIsolation') { ($PreviewCards | Resolve-Path | Select-Object -ExpandProperty Path) -join '|' } else { $null }
        CHARALIB_SNAPSHOT_4_3 = [string][int]$FourByThree.IsPresent
    }
try {
    if (!$process.WaitForExit($TimeoutSeconds * 1000)) { throw "Native probe timed out: $log" }
    $receipt = if ($Mode -eq 'Recovery') { 'CHARALIB_RECOVERY PASS' } elseif ($albumCheck) {
        "CHARALIB_ALBUM PASS $albumCheck"
    } elseif ($Restore) {
        'CHARACTER_CARD_RESTORE PASS'
    } else { 'CHARACTER_CARD_IMPORT PASS' }
    if (!(Test-Path -LiteralPath $log) -or !(Select-String -LiteralPath $log -SimpleMatch $receipt -Quiet)) {
        if (Test-Path -LiteralPath $log) {
            Select-String -CaseSensitive -LiteralPath $log -Pattern 'CHARACTER_CARD FAIL|CHARALIB_(ALBUM|CROSS_POOL|RECOVERY)|\[CharacterCardProbe\]|\[CharaLib\] (Select|Continue)' |
                Select-Object -Last 25 | ForEach-Object { $_.Line } | Out-Host
        }
        throw "Native probe did not pass: $log"
    }
    Select-String -CaseSensitive -LiteralPath $log -Pattern '\[CharacterCardProbe\]|CHARACTER_CARD_.* PASS|CHARALIB_(ALBUM|CROSS_POOL|RECOVERY)' |
        ForEach-Object { $_.Line }
    Write-Output $log
}
finally {
    if (!$process.HasExited) {
        $process.Kill()
        $process.WaitForExit()
    }
}
