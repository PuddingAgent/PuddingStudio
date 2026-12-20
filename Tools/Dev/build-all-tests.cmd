@echo off
rem Compile every automated test suite serially, including the desktop suites.
rem Run from the repository root. Keep this script ASCII for cmd.exe.
setlocal enabledelayedexpansion
if not exist temp mkdir temp
set "failed=0"
set "count=0"
echo RUN > temp\alltests.txt
for /d %%d in (Tests\*Tests) do (
  for %%p in ("%%d\*Tests.csproj") do (
    set /a count+=1 >nul
    dotnet build "%%p" -v q --nologo > temp\one-build.log 2>&1
    if errorlevel 1 (
      set "failed=1"
      echo FAILED %%~np>> temp\alltests.txt
      type temp\one-build.log >> temp\alltests.txt
    ) else (
      echo OK %%~np>> temp\alltests.txt
    )
  )
)
if !count! equ 0 set "failed=1"
echo DONE count=!count! exit=!failed!>> temp\alltests.txt
exit /b !failed!
