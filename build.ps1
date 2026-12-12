param(
    [string]$GameDir = 'F:\SteamLibrary\steamapps\common\Slay the Spire 2',
    [switch]$Samples,
    [switch]$Workshop,
    [switch]$Package
)
$ErrorActionPreference = 'Stop'
$release = Get-Content -LiteralPath (Join-Path $GameDir 'release_info.json') -Raw | ConvertFrom-Json
if ($release.version -notin 'v0.111.1','v0.114.0','v0.115.0') { throw "需要 STS2 v0.111.1、v0.114.0 或 v0.115.0，当前为 $($release.version)" }
if ($Workshop) {
    if ($Package -or $Samples) { throw 'Build the Workshop variant separately.' }
    $artifacts = "$PSScriptRoot/dist/workshop-build"
    dotnet build "$PSScriptRoot/CharaLib.csproj" -c Release --nologo "-p:GameDir=$GameDir" -p:WorkshopBuild=true --artifacts-path $artifacts
    if ($LASTEXITCODE) { throw 'Workshop build failed.' }
    $dest = (New-Item -ItemType Directory -Path "$PSScriptRoot/dist/workshop/CharaLib" -Force).FullName
    Copy-Item "$artifacts/bin/CharaLib/release/CharaLib.dll" $dest
    $manifest = Get-Content "$PSScriptRoot/CharaLib.json" -Raw | ConvertFrom-Json
    $manifest.description = 'Character album for installed mods with PNG previews and an opt-in SDK for private pools.'
    $manifest | ConvertTo-Json | Set-Content "$dest/CharaLib.json" -Encoding utf8NoBOM
    return
}
dotnet build "$PSScriptRoot/CharaLib.csproj" -c Release --nologo "-p:GameDir=$GameDir"
if ($LASTEXITCODE) { throw 'CharaLib build failed.' }
$dist = New-Item -ItemType Directory -Path "$PSScriptRoot/dist/mods/CharaLib" -Force
Copy-Item -LiteralPath "$PSScriptRoot/CharaLib.json","$PSScriptRoot/bin/Release/net9.0/CharaLib.dll" -Destination $dist.FullName
if ($Package) {
    $templates = (New-Item -ItemType Directory -Path "$PSScriptRoot/dist/public/templates" -Force).FullName
    $mods = "$PSScriptRoot/dist/public/mods"
    New-Item -ItemType Directory -Path "$mods/CharaLib" -Force | Out-Null
    Copy-Item -LiteralPath "$($dist.FullName)/CharaLib.dll","$($dist.FullName)/CharaLib.json" -Destination "$mods/CharaLib"
    Copy-Item -LiteralPath "$PSScriptRoot/tools/render_template.py" -Destination $templates
    foreach ($style in 'cover','tag') {
        $template = Get-Content -LiteralPath "$PSScriptRoot/templates/$style.json" -Raw | ConvertFrom-Json
        $template.artwork = $null
        $template | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath "$templates/$style.json" -Encoding utf8NoBOM
        python "$templates/render_template.py" "$templates/$style.json" "$templates/$style.png"
        if ($LASTEXITCODE) { throw "Could not render the $style template." }
    }
    $releaseFiles = @($mods, $templates, "$PSScriptRoot/README.md", "$PSScriptRoot/tools/pack.py")
    $version = (Get-Content -LiteralPath "$PSScriptRoot/CharaLib.json" -Raw | ConvertFrom-Json).version
    Compress-Archive -LiteralPath $releaseFiles -DestinationPath "$PSScriptRoot/dist/CharaLib-$version.zip" -Force
}
if ($Samples) {
    python "$PSScriptRoot/tools/samples.py"
    if ($LASTEXITCODE) { throw 'Sample packaging failed.' }
}
