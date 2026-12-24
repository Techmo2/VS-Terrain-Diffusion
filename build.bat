@echo off
rem Builds the mod and its Watersheds companion and packs them into
rem     dist\vsterraindiffusion_<version>.zip
rem     dist\vstdwatershedscompat_<version>.zip
rem
rem Set VINTAGE_STORY to your Vintage Story install if it is not in %APPDATA%\Vintagestory.
rem Usage: build.bat [Configuration]   (default Release)

setlocal

set "root=%~dp0"
if "%root:~-1%"=="\" set "root=%root:~0,-1%"
set "project=%root%\src\VSTerrainDiffusion"
set "companion=%root%\src\VSTDWatershedsCompat"

set "configuration=%~1"
if "%configuration%"=="" set "configuration=Release"

set "output=%project%\bin\%configuration%"
set "dist=%root%\dist"
set "staging="

rem The project file finds the game itself on Linux and macOS, but has no default that exists on
rem Windows, so the usual install location is offered here before asking for the variable.
if not defined VINTAGE_STORY (
    if exist "%APPDATA%\Vintagestory\VintagestoryAPI.dll" (
        set "VINTAGE_STORY=%APPDATA%\Vintagestory"
        echo Using Vintage Story at %APPDATA%\Vintagestory
    )
)
if not defined VINTAGE_STORY goto :novintagestory
if not exist "%VINTAGE_STORY%\VintagestoryAPI.dll" goto :novintagestory

for /f "usebackq delims=" %%v in (`powershell -NoProfile -ExecutionPolicy Bypass -Command "(Get-Content -Raw -LiteralPath '%project%\modinfo.json' | ConvertFrom-Json).version"`) do set "version=%%v"
if not defined version (
    echo Could not read the mod version from "%project%\modinfo.json".
    goto :fail
)

set "archive=%dist%\vsterraindiffusion_%version%.zip"

for /f "usebackq delims=" %%v in (`powershell -NoProfile -ExecutionPolicy Bypass -Command "(Get-Content -Raw -LiteralPath '%companion%\modinfo.json' | ConvertFrom-Json).version"`) do set "companionVersion=%%v"
if not defined companionVersion (
    echo Could not read the companion's version from "%companion%\modinfo.json".
    goto :fail
)
set "companionArchive=%dist%\vstdwatershedscompat_%companionVersion%.zip"

echo Building %configuration%...
dotnet build "%project%" -c %configuration% -v minimal -nologo
if errorlevel 1 goto :fail
dotnet build "%companion%" -c %configuration% -v minimal -nologo
if errorlevel 1 goto :fail

echo Packing %archive%
if not exist "%dist%" mkdir "%dist%"
if errorlevel 1 goto :fail

set "staging=%TEMP%\vsterraindiffusion-build-%RANDOM%%RANDOM%"
mkdir "%staging%"
if errorlevel 1 goto :fail

copy /y "%output%\VSTerrainDiffusion.dll" "%staging%\" >nul
if errorlevel 1 goto :fail
copy /y "%output%\TerrainDiffusion.Water.dll" "%staging%\" >nul
if errorlevel 1 goto :fail
copy /y "%project%\modinfo.json" "%staging%\" >nul
if errorlevel 1 goto :fail
copy /y "%project%\worldconfig.json" "%staging%\" >nul
if errorlevel 1 goto :fail
if exist "%project%\modicon.png" (
    copy /y "%project%\modicon.png" "%staging%\" >nul
    if errorlevel 1 goto :fail
)
xcopy "%project%\assets" "%staging%\assets\" /e /i /q /y >nul
if errorlevel 1 goto :fail

call :zip "%staging%" "%archive%"
if errorlevel 1 goto :fail
rmdir /s /q "%staging%"

echo Packing %companionArchive%
set "staging=%TEMP%\vstdwatershedscompat-build-%RANDOM%%RANDOM%"
mkdir "%staging%"
if errorlevel 1 goto :fail
copy /y "%companion%\bin\%configuration%\VSTDWatershedsCompat.dll" "%staging%\" >nul
if errorlevel 1 goto :fail
copy /y "%companion%\modinfo.json" "%staging%\" >nul
if errorlevel 1 goto :fail
call :zip "%staging%" "%companionArchive%"
if errorlevel 1 goto :fail

call :cleanup
endlocal
exit /b 0

:novintagestory
echo Could not locate the Vintage Story installation.
echo Set the VINTAGE_STORY environment variable to the folder holding VintagestoryAPI.dll, e.g.
echo     set "VINTAGE_STORY=%%APPDATA%%\Vintagestory"
goto :fail

:fail
call :cleanup
echo Build failed.
endlocal
exit /b 1

:cleanup
if defined staging if exist "%staging%" rmdir /s /q "%staging%"
exit /b 0

rem Writes folder %1 into zip %2 and lists it. Compress-Archive writes entry names with backslashes on
rem Windows PowerShell, which the game cannot read assets out of, so the archive is written through the zip
rem API with the separator the format actually specifies.
:zip
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference = 'Stop'; Add-Type -AssemblyName System.IO.Compression.FileSystem; $s = [System.IO.Path]::GetFullPath('%~1'); $z = '%~2'; if (Test-Path -LiteralPath $z) { Remove-Item -LiteralPath $z -Force }; $a = [System.IO.Compression.ZipFile]::Open($z, 'Create'); try { foreach ($f in Get-ChildItem -LiteralPath $s -Recurse -File) { $n = $f.FullName.Substring($s.Length + 1).Replace([char]92, [char]47); [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($a, $f.FullName, $n) } } finally { $a.Dispose() }"
if errorlevel 1 exit /b 1
echo Done: %~2
powershell -NoProfile -ExecutionPolicy Bypass -Command "$ErrorActionPreference = 'Stop'; Add-Type -AssemblyName System.IO.Compression.FileSystem; $a = [System.IO.Compression.ZipFile]::OpenRead('%~2'); try { $a.Entries | ForEach-Object { '{0,10}  {1}' -f $_.Length, $_.FullName } } finally { $a.Dispose() }"
if errorlevel 1 exit /b 1
exit /b 0
