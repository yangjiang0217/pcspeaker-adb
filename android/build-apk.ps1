$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$sdk = 'D:\AndroidSdk'
$bt = Join-Path $sdk 'build-tools\35.0.0'
$androidJar = Join-Path $sdk 'platforms\android-34\android.jar'
$out = Join-Path $here 'build'
$ks = Join-Path $here 'pcspeaker.jks'
$pass = 'pcspeaker2026'

New-Item -ItemType Directory -Force -Path $out | Out-Null
Remove-Item (Join-Path $here 'classes') -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force -Path (Join-Path $here 'classes') | Out-Null

Write-Host '[1/6] javac 编译'
$srcs = Get-ChildItem (Join-Path $here 'src') -Recurse -Filter *.java | ForEach-Object { $_.FullName }
& javac -encoding UTF-8 --release 8 -cp $androidJar -d (Join-Path $here 'classes') $srcs
if ($LASTEXITCODE -ne 0) { throw 'javac 失败' }

Write-Host '[2/6] d8 生成 dex'
$classFiles = Get-ChildItem (Join-Path $here 'classes') -Recurse -Filter *.class | ForEach-Object { $_.FullName }
& (Join-Path $bt 'd8.bat') --lib $androidJar --min-api 26 --output $out $classFiles
if ($LASTEXITCODE -ne 0) { throw 'd8 失败' }

Write-Host '[3/6] aapt2 编译并链接资源与清单'
$res = Join-Path $here 'res'
$resZip = Join-Path $out 'res.zip'
if (Test-Path $resZip) { Remove-Item $resZip -Force }
& (Join-Path $bt 'aapt2.exe') compile --dir $res -o $resZip
if ($LASTEXITCODE -ne 0) { throw 'aapt2 compile 失败' }
$base = Join-Path $out 'base.apk'
if (Test-Path $base) { Remove-Item $base -Force }
& (Join-Path $bt 'aapt2.exe') link -o $base -I $androidJar -R $resZip `
    --manifest (Join-Path $here 'AndroidManifest.xml') `
    --min-sdk-version 26 --target-sdk-version 33 --version-code 1 --version-name '1.0'
if ($LASTEXITCODE -ne 0) { throw 'aapt2 link 失败' }

Write-Host '[4/6] 写入 classes.dex'
& jar uf $base -C $out classes.dex

Write-Host '[5/6] 对齐'
$aligned = Join-Path $out 'aligned.apk'
& (Join-Path $bt 'zipalign.exe') -f 4 $base $aligned

Write-Host '[6/6] 签名'
if (-not (Test-Path $ks)) {
    & keytool -genkeypair -keystore $ks -alias pcspeaker -keyalg RSA -keysize 2048 `
        -validity 10000 -storepass $pass -keypass $pass -dname "CN=PCSpeaker, O=Doubao" | Out-Null
}
$signed = Join-Path $here '手机当音箱.apk'
& (Join-Path $bt 'apksigner.bat') sign --ks $ks --ks-pass "pass:$pass" --key-pass "pass:$pass" `
    --out $signed $aligned
if ($LASTEXITCODE -ne 0) { throw 'apksigner 失败' }

Write-Host ''
Write-Host ("APK 已生成：" + $signed)
Write-Host ("大小：" + [math]::Round((Get-Item $signed).Length / 1024, 1) + " KB")
