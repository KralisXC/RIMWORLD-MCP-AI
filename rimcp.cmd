@echo off
setlocal EnableExtensions
chcp 65001 >nul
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

rem Try common Steam locations when no saved game directory exists.
if not defined GAME if exist "%ProgramFiles(x86)%\Steam\steamapps\common\RimWorld\Assembly-CSharp.dll" set "GAME=%ProgramFiles(x86)%\Steam\steamapps\common\RimWorld"
if not defined GAME if exist "%ProgramFiles%\Steam\steamapps\common\RimWorld\Assembly-CSharp.dll" set "GAME=%ProgramFiles%\Steam\steamapps\common\RimWorld"

:start
if not exist "%EXE%" (
  echo 未找到工具可执行文件，正在执行 dotnet build...
  dotnet build "%ROOT%\RimcpV3.slnx" -c Release --nologo
  if errorlevel 1 (
    echo.
    echo 编译失败：请确认已安装 .NET 8 SDK，并在项目目录运行 dotnet build。
    pause
    exit /b 1
  )
)
if not defined GAME goto :setup
if not defined MODS set "MODS=%GAME%\Mods"
set "MODS_ARG=--local-mods "%MODS%""
set "WORKSHOP_ARG="
if defined WORKSHOP if exist "%WORKSHOP%" set WORKSHOP_ARG=--workshop "%WORKSHOP%"
set "MODSCONFIG_ARG="
if defined MODSCONFIG if exist "%MODSCONFIG%" set MODSCONFIG_ARG=--mods-config "%MODSCONFIG%"
goto :menu

:menu
cls
echo.
echo ============================================================
echo   rimcp_v3 本地工具
echo ============================================================
echo   游戏目录    : %GAME%
echo   本地 Mod 目录: %MODS%
echo   创意工坊目录: %WORKSHOP%
echo   ModsConfig  : %MODSCONFIG%
echo   数据库      : %DB%
echo ------------------------------------------------------------
echo   [1] 全量构建（pack：重建基础库 + 预热，可能几分钟）
echo   [2] 增量更新 Mod XML（update-mod，输入 packageId）
echo   [3] 仅重建基础索引（build，不预热）
echo   [4] 启动实时看板（只读，手动记录版本）
echo   [5] 选择/修改游戏、Mod、创意工坊目录
echo   [6] 退出
echo ============================================================
choice /C 123456 /N /M "请选择 [1-6]: "
if errorlevel 6 goto :eof
if errorlevel 5 goto :setup
if errorlevel 4 goto :live
if errorlevel 3 goto :buildonly
if errorlevel 2 goto :incremental
if errorlevel 1 goto :full
goto :menu

:full
echo.
echo === 全量构建 ===
if not exist "%GAME%\Data" (
  echo [错误] 游戏目录无效，未找到 "%GAME%\Data"。
  pause
  goto :menu
)
"%EXE%" pack --db "%DB%" --overlay "%OV%" --game "%GAME%" %MODSCONFIG_ARG% %MODS_ARG% %WORKSHOP_ARG% --include-engine --include-mod-code --include-nested --include-cross-graph --out "%DATA%\hybrid_pack.json"
if errorlevel 1 (
  echo.
  echo [失败] 全量构建失败，请查看上面的错误信息。
  pause
  goto :menu
)
echo.
echo [完成] 全量构建完成；正在记录当前本地版本快照...
"%EXE%" mods --db "%DB%" --overlay "%OV%" --game "%GAME%" %MODSCONFIG_ARG% %MODS_ARG% %WORKSHOP_ARG% --history "%HIST%"
echo.
echo 可以运行选项 [4] 打开实时看板。
pause
goto :menu

:incremental
echo.
echo === 增量更新单个 Mod 的 XML ===
if not exist "%DB%" (
  echo [错误] 未找到基础库 "%DB%"，请先运行 [1] 全量构建。
  pause
  goto :menu
)
echo 提示：packageId 可在实时看板的 Mod 行中看到，例如 "Dubwise.DubsBadHygiene"。
set "PKG="
set /p "PKG=请输入 packageId（留空取消）: "
if not defined PKG goto :menu
set "PKG=%PKG:"=%"
"%EXE%" update-mod --db "%DB%" --overlay "%OV%" --package-id "%PKG%" --game "%GAME%" %MODSCONFIG_ARG% %MODS_ARG% %WORKSHOP_ARG% --out "%DATA%\last_update_mod.json"
if errorlevel 1 (
  echo.
  echo [失败] 增量更新失败，请查看上面的错误信息。
  pause
  goto :menu
)
echo.
echo [完成] XML 已增量写入 overlay；正在记录当前本地版本快照...
"%EXE%" mods --db "%DB%" --overlay "%OV%" --game "%GAME%" %MODSCONFIG_ARG% %MODS_ARG% %WORKSHOP_ARG% --history "%HIST%"
pause
goto :menu

:buildonly
echo.
echo === 仅重建基础索引（不预热源码） ===
if not exist "%GAME%\Data" (
  echo [错误] 游戏目录无效，未找到 "%GAME%\Data"。
  pause
  goto :menu
)
"%EXE%" build --db "%DB%" --game "%GAME%" %MODSCONFIG_ARG% %MODS_ARG% %WORKSHOP_ARG% --include-engine --include-mod-code --include-nested --include-cross-graph --out "%DATA%\hybrid_build.json"
if errorlevel 1 (
  echo.
  echo [失败] 重建基础索引失败，请查看上面的错误信息。
  pause
  goto :menu
)
echo.
echo [完成] 基础索引已重建（overlay 未清理；首次使用或更换游戏/Mod 目录建议用 [1] 全量构建）。
pause
goto :menu

:live
echo.
if not exist "%DB%" (
  echo [错误] 未找到基础库 "%DB%"，请先运行 [1] 全量构建。
  pause
  goto :menu
)
echo 正在启动实时看板（窗口保持打开；关闭看板请按 Ctrl+C 或关闭本窗口）。
"%EXE%" mods --db "%DB%" --overlay "%OV%" --game "%GAME%" %MODSCONFIG_ARG% %MODS_ARG% %WORKSHOP_ARG% --history "%HIST%" --serve --interval 5 --open
echo.
echo 看板已停止。
pause
goto :menu

:setup
echo.
echo === 选择目录 ===
echo 可直接输入或拖入文件夹路径；直接回车保留方括号中的当前值。
if not defined GAME echo 首次使用需要先填写游戏根目录（包含 Assembly-CSharp.dll 和 Data 文件夹）。
set "TMP="
set /p "TMP=游戏目录 [%GAME%]: "
if defined TMP set "GAME=%TMP%"
set "GAME=%GAME:"=%"
if not defined GAME (
  echo 游戏目录不能为空。
  pause
  goto :setup
)
if not defined MODS set "MODS=%GAME%\Mods"
set "TMP="
set /p "TMP=本地 Mod 目录 [%MODS%]（可填 Mods 根目录或单个 Mod 文件夹）: "
if defined TMP set "MODS=%TMP%"
set "MODS=%MODS:"=%"
if not defined MODS set "MODS=%GAME%\Mods"
set "TMP="
set /p "TMP=创意工坊目录 [%WORKSHOP%]（可留空）: "
if defined TMP set "WORKSHOP=%TMP%"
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
echo 已保存目录配置到 "%PATHCFG%"。
if not exist "%GAME%\Data" echo [警告] 未找到 "%GAME%\Data"，请确认游戏目录是否正确。
if not exist "%MODS%" echo [警告] 未找到 Mod 目录 "%MODS%"。
if defined WORKSHOP if not exist "%WORKSHOP%" echo [警告] 未找到创意工坊目录 "%WORKSHOP%"。
if not exist "%MODSCONFIG%" echo [警告] 未找到 ModsConfig.xml "%MODSCONFIG%"。
pause
goto :start
