@echo off
setlocal EnableExtensions
set "ROOT=%~dp0"
if "%ROOT:~-1%"=="\" set "ROOT=%ROOT:~0,-1%"
set "EXE=%ROOT%\src\RimcpV3.Probe\bin\Release\net8.0\RimcpV3.Probe.exe"
set "DATA=%ROOT%\data"
set "DB=%DATA%\rimworld_base.db"
set "OV=%DATA%\rimworld_local.db"
set "HIST=%DATA%\mods-history.json"
set "PATHCFG=%DATA%\rimcp-paths.cmd"
if not exist "%DATA%" mkdir "%DATA%"

set "GAME="
set "MODS="
set "WORKSHOP="
set "MODSCONFIG=%USERPROFILE%\AppData\LocalLow\Ludeon Studios\RimWorld by Ludeon Studios\Config\ModsConfig.xml"
if exist "%PATHCFG%" call "%PATHCFG%"

if not defined GAME if exist "%ProgramFiles(x86)%\Steam\steamapps\common\RimWorld\Assembly-CSharp.dll" set "GAME=%ProgramFiles(x86)%\Steam\steamapps\common\RimWorld"
if not defined GAME if exist "%ProgramFiles%\Steam\steamapps\common\RimWorld\Assembly-CSharp.dll" set "GAME=%ProgramFiles%\Steam\steamapps\common\RimWorld"

if /I "%~1"=="setup" goto :setup
if not defined GAME goto :setup

:live
if not exist "%EXE%" (
  echo RimcpV3.Probe.exe not found. Running dotnet build...
  dotnet build "%ROOT%\RimcpV3.slnx" -c Release --nologo
  if errorlevel 1 (
    echo.
    echo Build failed. Install the .NET 8 SDK and run: dotnet build RimcpV3.slnx -c Release
    pause
    exit /b 1
  )
)
if not defined MODS set "MODS=%GAME%\Mods"
set "MODS_ARG=--local-mods "%MODS%""
set "WORKSHOP_ARG="
if defined WORKSHOP if exist "%WORKSHOP%" set WORKSHOP_ARG=--workshop "%WORKSHOP%"
set "MODSCONFIG_ARG="
if defined MODSCONFIG if exist "%MODSCONFIG%" set MODSCONFIG_ARG=--mods-config "%MODSCONFIG%"

echo.
echo Starting rimcp_v3 live dashboard...
echo Game      : %GAME%
echo Mods      : %MODS%
echo Workshop  : %WORKSHOP%
echo ModsConfig: %MODSCONFIG%
echo Keep this window open. Close it or press Ctrl+C to stop the dashboard.
echo.
"%EXE%" mods --db "%DB%" --overlay "%OV%" --game "%GAME%" %MODSCONFIG_ARG% %MODS_ARG% %WORKSHOP_ARG% --history "%HIST%" --serve --interval 5 --open
echo.
echo Dashboard stopped.
pause
exit /b 0

:setup
echo.
echo ============================================================
echo   rimcp_v3 folder setup
echo ============================================================
echo Enter a folder path or drag a folder into this window.
echo Press Enter to keep the value shown in brackets.
echo.
if not defined GAME echo First run: enter the RimWorld game root folder (contains Data and Assembly-CSharp.dll).
set "TMP="
set /p "TMP=Game folder [%GAME%]: "
if defined TMP set "GAME=%TMP%"
set "GAME=%GAME:"=%"
if not defined GAME (
  echo Game folder is required.
  pause
  goto :setup
)
if not defined MODS set "MODS=%GAME%\Mods"
set "TMP="
set /p "TMP=Local Mod folder [%MODS%] (Mods root or one Mod folder): "
if defined TMP set "MODS=%TMP%"
set "MODS=%MODS:"=%"
if not defined MODS set "MODS=%GAME%\Mods"
set "TMP="
set /p "TMP=Workshop folder [%WORKSHOP%] (optional, enter - to clear): "
if "%TMP%"=="-" set "WORKSHOP="
if not "%TMP%"=="-" if defined TMP set "WORKSHOP=%TMP%"
set "WORKSHOP=%WORKSHOP:"=%"
set "TMP="
set /p "TMP=ModsConfig.xml [%MODSCONFIG%]: "
if defined TMP set "MODSCONFIG=%TMP%"
set "MODSCONFIG=%MODSCONFIG:"=%"
> "%PATHCFG%" echo @echo off
>> "%PATHCFG%" echo set "GAME=%GAME%"
>> "%PATHCFG%" echo set "MODS=%MODS%"
>> "%PATHCFG%" echo set "WORKSHOP=%WORKSHOP%"
>> "%PATHCFG%" echo set "MODSCONFIG=%MODSCONFIG%"
echo.
echo Saved folder settings.
if not exist "%GAME%\Data" echo [WARN] Game Data folder not found: "%GAME%\Data"
if not exist "%MODS%" echo [WARN] Mod folder not found: "%MODS%"
if defined WORKSHOP if not exist "%WORKSHOP%" echo [WARN] Workshop folder not found: "%WORKSHOP%"
if not exist "%MODSCONFIG%" echo [WARN] ModsConfig.xml not found: "%MODSCONFIG%"
timeout /t 2 /nobreak >nul
goto :live
