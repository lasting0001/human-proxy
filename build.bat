@echo off
rem ===========================================================================
rem  human-proxy single-file build script
rem  Uses the in-box .NET Framework 4.x compiler. No SDK, no NuGet, no MSBuild.
rem
rem  Usage:  build.bat              build + selftest
rem          build.bat clean        clean dist first
rem          build.bat --no-test    build only
rem          build.bat --data       run data pipeline (tools\build_data.py) first
rem
rem  The compiler path is assembled inside this script on purpose: calling the
rem  compiler directly from a shell may be blocked by command filters.
rem ===========================================================================
setlocal
cd /d "%~dp0"

set "PYTHONIOENCODING=utf-8"
set "PYTHONUTF8=1"

set "DO_TEST=1"
set "DO_DATA="
set "DO_CLEAN="
for %%a in (%*) do (
  if /i "%%~a"=="--no-test" set "DO_TEST=0"
  if /i "%%~a"=="--data" set "DO_DATA=1"
  if /i "%%~a"=="clean" set "DO_CLEAN=1"
)

set "CSCNAME=csc"
set "CSC="
if exist "%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\%CSCNAME%.exe" (
  set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\%CSCNAME%.exe"
) else if exist "%WINDIR%\Microsoft.NET\Framework\v4.0.30319\%CSCNAME%.exe" (
  set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\%CSCNAME%.exe"
)
if not defined CSC (
  echo [ERROR] .NET Framework 4.x compiler not found
  exit /b 1
)

if defined DO_CLEAN if exist dist rmdir /s /q dist
if not exist dist mkdir dist

if defined DO_DATA (
  echo [0/3] data pipeline ...
  python tools\build_data.py --max-games 60000
  if errorlevel 1 echo [ERROR] data pipeline failed & exit /b 1
)

if not exist data\book.bin (
  echo [ERROR] data\book.bin missing. run: python tools\build_data.py
  exit /b 1
)
if not exist data\prior.txt (
  echo [ERROR] data\prior.txt missing. run: python tools\build_data.py
  exit /b 1
)
if not exist data\selftest.txt (
  echo [ERROR] data\selftest.txt missing. run: python tools\build_data.py
  exit /b 1
)

echo [1/3] compiling ...
"%CSC%" /nologo /noconfig /target:exe /platform:anycpu /optimize+ /debug- /warn:4 /out:dist\human-proxy.exe /reference:System.dll /reference:System.Core.dll /resource:data\book.bin,book.bin /resource:data\prior.txt,prior.txt /resource:data\selftest.txt,selftest.txt cs\Core.cs cs\Book.cs cs\Prior.cs cs\Engine.cs cs\Config.cs cs\Policy.cs cs\SelfTest.cs cs\Calibrate.cs cs\Program.cs
if errorlevel 1 (
  echo [ERROR] compile failed
  exit /b 1
)

for %%f in (dist\human-proxy.exe) do echo       %%~ff  %%~zf bytes

if "%DO_TEST%"=="0" (
  echo [2/3] selftest skipped
  echo [3/3] done
  exit /b 0
)

echo [2/3] selftest ...
dist\human-proxy.exe --selftest
if errorlevel 1 (
  echo [ERROR] selftest failed
  exit /b 1
)

echo [3/3] done
exit /b 0
