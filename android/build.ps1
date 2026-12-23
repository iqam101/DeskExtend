# Builds the tablet app and puts it where the Windows app picks it up.
# Needs the Android SDK, a JDK (javac, jar) and the signing key in ..\signing\deskextend.keystore.
$ErrorActionPreference = "Stop"
$sdk = if ($env:ANDROID_HOME) { $env:ANDROID_HOME } else { "$env:LOCALAPPDATA\Android\Sdk" }
$tools = (Get-ChildItem "$sdk\build-tools" | Sort-Object { [version]$_.Name } | Select-Object -Last 1).FullName
$platform = (Get-ChildItem "$sdk\platforms\*\android.jar" | Sort-Object FullName | Select-Object -First 1).FullName
$key = "$PSScriptRoot\..\signing\deskextend.keystore"
$out = "$PSScriptRoot\build"
if (!(Test-Path $key)) { throw "Signing key not found: $key" }

function Invoke-Step($name, [scriptblock]$run) { Write-Host $name; & $run; if ($LASTEXITCODE) { throw "$name failed" } }

Push-Location $PSScriptRoot
try {
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    New-Item -ItemType Directory -Force "$out\obj", "$out\gen" | Out-Null
    Invoke-Step "Resources" { & "$tools\aapt2.exe" compile --dir res -o "$out\res.zip" }
    Invoke-Step "Manifest" { & "$tools\aapt2.exe" link -I $platform --manifest AndroidManifest.xml -o "$out\app.apk" "$out\res.zip" --java "$out\gen" }
    $java = (Get-ChildItem src, "$out\gen" -Filter *.java -Recurse).FullName
    Invoke-Step "Java" { javac -nowarn "-Xlint:-options" -source 8 -target 8 -encoding UTF-8 -cp $platform -d "$out\obj" $java }
    $classes = (Get-ChildItem "$out\obj" -Filter *.class -Recurse).FullName
    Invoke-Step "Dex" { & "$tools\d8.bat" --release --min-api 21 --lib $platform --output $out $classes }
    Invoke-Step "Package" { jar -uf "$out\app.apk" -C $out classes.dex }
    Invoke-Step "Align" { & "$tools\zipalign.exe" -f 4 "$out\app.apk" "$out\aligned.apk" }
    Invoke-Step "Sign" { & "$tools\apksigner.bat" sign --ks $key --ks-pass pass:android --key-pass pass:android --out "$out\DeskExtend-Tablet.apk" "$out\aligned.apk" }
    Invoke-Step "Verify" { & "$tools\apksigner.bat" verify "$out\DeskExtend-Tablet.apk" }
    Copy-Item "$out\DeskExtend-Tablet.apk" "$PSScriptRoot\..\src\DeskExtend\Assets\DeskExtend-Tablet.apk" -Force
    Write-Host "Done."
} finally { Pop-Location }
