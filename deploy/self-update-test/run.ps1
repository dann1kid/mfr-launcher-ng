# БТ-9.4, БТ-9.7. Запускать через pwsh на целевой ОС.
param([switch]$CheckTimeout)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$work = [IO.Directory]::CreateTempSubdirectory('mfr-handoff-').FullName
$src = "$work/src"
$player = "$work/Launcher test"
$exe = if ($IsWindows) { 'Mfr.Launcher.exe' } else { 'Mfr.Launcher' }
$target = "$player/$exe"
New-Item -ItemType Directory $src,$player | Out-Null
Write-Host "Стенд $work"
# Отдельная копия, чтобы публикация под RID не меняла lock-файлы рабочей ветки.
Push-Location $root
try {
    $paths = git -c core.quotepath=false ls-files --cached --others --exclude-standard -- Mfr.Launcher Mfr.Core Mfr.Platform.Windows Mfr.Platform.Linux Mfr.Platform.Shared Mfr.Protocol contract Directory.Build.props Directory.Packages.props global.json nuget.config addresses.json
    if ($LASTEXITCODE) { throw 'git ls-files' }
    foreach ($path in $paths) {
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName("$src/$path")) | Out-Null
        [IO.File]::Copy("$root/$path", "$src/$path", $true)
    }
} finally { Pop-Location }

Copy-Item "$PSScriptRoot/Entry.cs" "$src/Mfr.Launcher/"
@"
<Project>
  <PropertyGroup><StartupObject>Entry</StartupObject></PropertyGroup>
  <ItemGroup><EmbeddedResource Include="padding.bin" /></ItemGroup>
</Project>
"@ | Set-Content "$src/Mfr.Launcher/Directory.Build.targets"
Push-Location $src
try {
    foreach ($v in '4.0.0','4.0.1') {
        $size = if ($v -eq '4.0.0') { 0 } else { 1500000 }
        [IO.File]::WriteAllBytes("$src/Mfr.Launcher/padding.bin", [byte[]]::new($size))
        dotnet publish Mfr.Launcher --disable-build-servers -c Release -r ([Runtime.InteropServices.RuntimeInformation]::RuntimeIdentifier) --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true "-p:Version=$v" -o "$work/$v"
        if ($LASTEXITCODE) { throw "publish $v" }
    }
} finally { Pop-Location }

Copy-Item "$work/4.0.0/$exe" $target
'personal' | Set-Content "$target.old"
$original = (Get-FileHash $target).Hash
'fail' | Set-Content "$player/fail-start"
Copy-Item "$work/4.0.1/$exe" "$player/next"
$options = if ($IsWindows) { @{ WindowStyle = 'Hidden' } } else { @{ NoNewWindow = $true } }
$failed = Start-Process -FilePath $target -WorkingDirectory $player -PassThru @options
if (!$failed.WaitForExit(60000)) { throw 'Первая попытка зависла' }
for ($i=0; $i -lt 300 -and !(Test-Path "$player/failure"); $i++) { Start-Sleep -Milliseconds 100 }
if (!(Test-Path "$player/failure") -or (Get-FileHash $target).Hash -ne $original) { throw 'После сбоя запуска потеряна рабочая версия' }
if ((Get-Content "$target.old") -ne 'personal') { throw 'Повреждён пользовательский .old' }
Remove-Item -LiteralPath "$player/fail-start","$player/failure"
Copy-Item "$work/4.0.1/$exe" "$player/next"
$expected = (Get-FileHash "$work/4.0.1/$exe").Hash
'keep' | Set-Content "$player/launcher-personal.tmp.part"
'partial' | Set-Content "$player/launcher-abcdef0123456789abcdef0123456789.tmp.part"
$process = Start-Process -FilePath $target -WorkingDirectory $player -PassThru @options
if (!$process.WaitForExit(60000)) { throw 'Лаунчер не завершился' }
if ($process.ExitCode -ne 0) { throw "Ошибка процесса $($process.ExitCode)" }
if (Test-Path "$player/replaced-before-exit") { throw 'Файл заменён до завершения исходного процесса' }
for ($i=0; $i -lt 300 -and !(Test-Path "$player/started"); $i++) { Start-Sleep -Milliseconds 100 }
if ((Get-Content "$player/started") -ne '4.0.1' -or (Get-FileHash $target).Hash -ne $expected) { throw 'Установлена неверная версия' }
if (!(Test-Path "$player/launcher-personal.tmp.part")) { throw 'Удалён посторонний файл' }
$extra = Get-ChildItem $player -File | Where-Object Name -NotIn $exe,"$exe.old",'started','launcher-personal.tmp.part'
if ($extra) { throw "Лишние файлы: $extra" }
Write-Host 'OK: 4.0.0 -> 4.0.1'

if ($CheckTimeout) {
    $slow = "$work/slow"
    New-Item -ItemType Directory $slow | Out-Null
    Copy-Item "$work/4.0.0/$exe" "$slow/$exe"
    Copy-Item "$work/4.0.1/$exe" "$slow/next"
    'wait' | Set-Content "$slow/delay-start"
    $first = Start-Process -FilePath "$slow/$exe" -WorkingDirectory $slow -PassThru @options
    if (!$first.WaitForExit(60000)) { throw 'Исходный процесс не завершился' }
    for ($i=0; $i -lt 850 -and !(Test-Path "$slow/late"); $i++) { Start-Sleep -Milliseconds 100 }
    if (!(Test-Path "$slow/late") -or (Get-Content "$slow/failure") -notmatch 'не подтвердила запуск') {
        throw 'Игрок не увидел ошибку ожидания запуска'
    }
    if ((Get-FileHash "$slow/$exe").Hash -ne $expected -or (Get-FileHash "$slow/*.backup").Hash -ne $original) {
        throw 'При таймауте изменён работающий файл или потеряна резервная копия'
    }
    Write-Host 'OK: timeout'
}

# Оставляем стенд для диагностики только при падении.
$folder = Get-Item -LiteralPath $work
$tempRoot = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('/','\')
if ($folder.Parent.FullName.TrimEnd('/','\') -ne $tempRoot -or $folder.Name -notlike 'mfr-handoff-*' -or
    $folder.LinkType -or (Get-ChildItem -LiteralPath $work -Recurse -Force -Attributes ReparsePoint)) {
    throw 'Неожиданный путь временного каталога'
}
for ($attempt = 1; $attempt -le 10; $attempt++) {
    try {
        Remove-Item -LiteralPath $folder.FullName -Recurse -Force
        break
    } catch {
        if ($attempt -eq 10) { throw }
        Start-Sleep -Milliseconds 200
    }
}
