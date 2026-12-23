@echo off
rem terrabuilder for Windows: put this file in an empty folder and double-click it.
rem
rem It sets up WSL with Ubuntu (after asking), installs Podman, git, rsync and Python in
rem Ubuntu, keeps a copy of terrabuilder-nx in Ubuntu's home folder up to date and runs the
rem guided build there. Put your Terraria, tModLoader and .tmod files in the Terraria,
rem tModLoader and Mods folders it creates next to this file; finished builds and logs are
rem copied to the Output folder. Arguments go to terrabuilder: "terrabuilder.cmd doctor"
rem checks the machine. TERRABUILDER_DISTRO, TERRABUILDER_REPO and TERRABUILDER_BRANCH
rem override the WSL distribution, the repository and the branch of a new copy.
rem
rem When something fails, Output gets the one file to send with a bug report: the zip that
rem "terrabuilder report" saves, or Output\logs\<time>-launcher.log when Ubuntu can't save it.
setlocal EnableExtensions DisableDelayedExpansion
rem GiB of memory the WSL VM should have for a build; below it, the launcher offers to raise it.
set "MIN_WSL_GB=12"
if not defined TERRABUILDER_DISTRO set "TERRABUILDER_DISTRO=Ubuntu"
if not defined TERRABUILDER_REPO set "TERRABUILDER_REPO=https://github.com/JohnUzoka/terrabuilder-nx"
if not defined TERRABUILDER_BRANCH set "TERRABUILDER_BRANCH=main"
set "DISTRO=%TERRABUILDER_DISTRO%"
rem %~dp0 and %~f0 can change meaning inside subroutines: keep them now.
set "HERE=%~dp0"
set "SELF=%~f0"
set "RC=0"
set "WHY="
rem Without this, wsl.exe writes UTF-16 for some messages, which findstr can't search.
set "WSL_UTF8=1"
set "RUNONCE=HKCU\Software\Microsoft\Windows\CurrentVersion\RunOnce"
set "STATE=HKCU\Software\terrabuilder-nx"
rem OUT holds the last wsl.exe output; TRACE collects commands and outputs for the launcher log.
set "OUT=%TEMP%\terrabuilder-out-%RANDOM%%RANDOM%.txt"
set "TRACE=%TEMP%\terrabuilder-trace-%RANDOM%%RANDOM%.txt"
for %%h in ("%HERE%") do > "%TRACE%" echo terrabuilder.cmd in %%~h
rem RESUMED: this run follows the restart the launcher asked for (Windows has started since).
set "RESUMED="
set "ASKED_BOOT="
for /f "tokens=3" %%v in ('reg query "%STATE%" /v RestartAskedAt 2^>nul ^| findstr RestartAskedAt') do set "ASKED_BOOT=%%v"
if defined ASKED_BOOT call :boot_time
if defined ASKED_BOOT if not "%ASKED_BOOT%"=="%BOOT%" set "RESUMED=1"
if defined RESUMED >> "%TRACE%" echo resumed after a restart
if defined RESUMED reg delete "%STATE%" /f >nul 2>&1

rem WSL 2 and "wsl --install" need Windows 10 version 2004 (build 19041) or later.
set "BUILD=0"
for /f "tokens=3" %%b in ('reg query "HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion" /v CurrentBuildNumber 2^>nul ^| findstr CurrentBuildNumber') do set "BUILD=%%b"
>> "%TRACE%" echo Windows build %BUILD%
if %BUILD% gtr 0 if %BUILD% lss 19041 goto too_old
where wsl.exe >nul 2>&1
rem wsl.exe exits with -1 for its own errors, which "if errorlevel 1" (1 or more) misses.
if %errorlevel% neq 0 goto no_wsl

:probe
call :wslq -d %DISTRO% -e true
if %errorlevel% equ 0 goto ready
goto explain

:install
set "TRIED_INSTALL=1"
if defined RESUMED goto install_now
if defined AGREED goto install_now
echo terrabuilder builds inside WSL, the Windows Subsystem for Linux, with %DISTRO%,
echo which is not set up yet. Installing it needs administrator rights (Windows asks),
echo and Windows may need to restart afterwards.
set "ANSWER=y"
set /p "ANSWER=Install WSL and %DISTRO% now? [Y/n] "
if /i "%ANSWER%"=="yes" set "ANSWER=y"
if /i not "%ANSWER%"=="y" goto end
set "AGREED=1"
:install_now
echo Installing WSL and %DISTRO%. This downloads a few hundred MB and can take several minutes.
rem --no-launch: current WSL registers the distribution with root as its default user and runs
rem its first-run setup (which asks for a Linux user name) only in an interactive shell, which
rem the launcher never opens.
call :wsl --install -d %DISTRO% --no-launch
set "INSTALL_CODE=%errorlevel%"
copy /y "%OUT%" "%OUT%.install" >nul
call :wslq -d %DISTRO% -e true
if %errorlevel% equ 0 goto installed
rem Older WSL installs Ubuntu as a Store app whose launcher registers it on first start;
rem "install --root" registers it without creating a user (Ubuntu-24.04: ubuntu2404.exe).
set "APP=%DISTRO:-=%"
set "APP=%APP:.=%"
where /q "%APP%.exe"
if %errorlevel% neq 0 goto install_check
>> "%TRACE%" echo ^> %APP%.exe install --root
echo Registering %DISTRO%.
"%APP%.exe" install --root >> "%TRACE%" 2>&1
call :wslq -d %DISTRO% -e true
if %errorlevel% equ 0 goto installed
:install_check
call :restart_needed
if %errorlevel% equ 0 goto need_restart
type "%OUT%.install" >> "%OUT%"
goto explain

:installed
echo %DISTRO% is set up.
goto ready

:explain
rem OUT holds wsl.exe's error. Known problems get a plain fix; anything else is shown as it is.
findstr /i /c:"0x80370102" /c:"HCS_E_HYPERV_NOT_INSTALLED" /c:"0x80370114" /c:"HCS_E_SERVICE_NOT_AVAILABLE" /c:"Virtual Machine Platform" /c:"virtualization" "%OUT%" >nul 2>&1
if %errorlevel% equ 0 goto virtualization
findstr /i /c:"0x8007019e" /c:"WSL_E_WSL_OPTIONAL_COMPONENT_REQUIRED" /c:"0x80070424" "%OUT%" >nul 2>&1
if %errorlevel% equ 0 goto components
findstr /i /c:"0x800701bc" /c:"wsl --update" /c:"wsl.exe --update" "%OUT%" >nul 2>&1
if %errorlevel% equ 0 goto update
findstr /i /c:"0x80070422" /c:"0x800706ba" /c:"0x800706be" /c:"0x8000ffff" /c:"0x800705b4" /c:"E_UNEXPECTED" /c:"WslService" /c:"LxssManager" "%OUT%" >nul 2>&1
if %errorlevel% equ 0 goto service
if not defined TRIED_INSTALL goto install
rem A WSL too old for "wsl --install --no-launch" rejects the option.
findstr /i /c:"--no-launch" "%OUT%" >nul 2>&1
if %errorlevel% equ 0 goto update
goto unknown

:virtualization
rem These errors mean either "virtualization is off in the firmware" or "the Virtual Machine
rem Platform is off or waits for a restart"; Windows' view of the processor tells them apart.
call :restart_pending
if %errorlevel% equ 0 goto need_restart
set "VIRT="
for /f %%v in ('powershell -NoProfile -Command "if ((Get-CimInstance Win32_ComputerSystem).HypervisorPresent) {'running'} elseif (@(Get-CimInstance Win32_Processor)[0].VirtualizationFirmwareEnabled) {'enabled'} else {'off'}"') do set "VIRT=%%v"
>> "%TRACE%" echo virtualization: %VIRT%
if not "%VIRT%"=="off" goto components
set "WHY=Virtualization is turned off in this PC's firmware."
echo.
echo Virtualization is turned off in this PC's firmware (BIOS/UEFI), and WSL 2 needs it.
echo To turn it on: restart the PC and open its firmware setup (usually F2, F10, Del or Esc
echo right after power-on), enable "Intel Virtualization Technology" (VT-x) or "SVM Mode"
echo (AMD), save, and run terrabuilder.cmd again. The PC maker's support site has the
echo steps for your model. On a virtual machine, turn on nested virtualization instead.
goto failed

:components
if defined TRIED_COMPONENTS goto unknown
set "TRIED_COMPONENTS=1"
echo.
echo WSL needs the Windows features "Virtual Machine Platform" and "Windows Subsystem for Linux",
echo which are not both turned on. Turning them on needs administrator rights and a restart.
set "ANSWER=y"
set /p "ANSWER=Turn them on now? [Y/n] "
if /i "%ANSWER%"=="yes" set "ANSWER=y"
if /i not "%ANSWER%"=="y" goto end
call :wsl --install --no-distribution
call :restart_pending
if %errorlevel% equ 0 goto need_restart
goto probe

:update
if defined UPDATED goto unknown
set "UPDATED=1"
rem An updated WSL may now install the distribution it couldn't before.
set "TRIED_INSTALL="
echo.
echo WSL on this PC needs an update before it can run %DISTRO%.
set "ANSWER=y"
set /p "ANSWER=Update WSL now (wsl --update)? [Y/n] "
if /i "%ANSWER%"=="yes" set "ANSWER=y"
if /i not "%ANSWER%"=="y" goto end
call :wsl --update
rem --web-download skips the Microsoft Store, for PCs where it is blocked.
if %errorlevel% neq 0 call :wsl --update --web-download
call :restart_pending
if %errorlevel% equ 0 goto need_restart
goto probe

:service
if defined TRIED_SERVICE goto update
set "TRIED_SERVICE=1"
echo The WSL service did not respond; restarting WSL and trying again.
call :wslq --shutdown
goto probe

:unknown
set "WHY=WSL reported an error terrabuilder doesn't know how to fix."
echo.
echo WSL reported an error terrabuilder doesn't know how to fix:
call :show
goto failed

:need_restart
rem RunOnce entries run once at the next sign-in; cmd /c keeps paths with spaces whole.
reg add "%RUNONCE%" /v terrabuilder-nx /t REG_SZ /d "cmd.exe /c \"\"%SELF%\"\"" /f >nul
rem Remembers this boot: the next run after a restart skips the questions already answered.
call :boot_time
reg add "%STATE%" /v RestartAskedAt /t REG_SZ /d "%BOOT%" /f >nul
echo.
echo Windows needs to restart to finish setting up WSL. terrabuilder opens again by itself
echo after you sign in.
set "ANSWER=y"
set /p "ANSWER=Restart now? [Y/n] "
if /i "%ANSWER%"=="yes" set "ANSWER=y"
if /i not "%ANSWER%"=="y" goto later
shutdown /r /t 5 /c "Restarting to finish setting up WSL for terrabuilder."
echo Restarting in 5 seconds.
goto end
:later
echo OK. terrabuilder opens again after you restart Windows and sign in.
goto end

:ready
rem Reached normally: a pending "continue after restart" is no longer needed.
reg delete "%RUNONCE%" /v terrabuilder-nx /f >nul 2>&1
reg delete "%STATE%" /f >nul 2>&1

rem Compiling tModLoader.dll or Terraria.exe with LLVM takes about 12 GiB (terrabuilder_pkg/cli.py,
rem LLVM_BASE_GIB); with less the build compiles it without LLVM and the game runs slower. WSL gives
rem its VM half of the PC's memory by default. Nine tenths of the target allows for what the kernel keeps.
set "WSL_MB="
set "SWAP_MB=0"
for /f "tokens=1,2" %%a in ('wsl.exe -d %DISTRO% -e awk "/MemTotal:/{m=$2} /SwapTotal:/{s=$2} END{print int(m/1024), int(s/1024)}" /proc/meminfo 2^>nul') do (
    set "WSL_MB=%%a"
    set "SWAP_MB=%%b"
)
if not defined WSL_MB goto tools
>> "%TRACE%" echo WSL memory %WSL_MB% MiB, swap %SWAP_MB% MiB
set /a NEED_MB=MIN_WSL_GB*1024*9/10
if %WSL_MB% geq %NEED_MB% goto tools
set "PC_MB=0"
for /f %%r in ('powershell -NoProfile -Command "[int]((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory/1MB)"') do set "PC_MB=%%r"
if %PC_MB% equ 0 goto tools
rem Windows keeps at least 4 GiB; 0.95 of that sum allows for memory the firmware reserves.
set /a WSL_GB=(WSL_MB+512)/1024, PC_GB=(PC_MB+512)/1024, PC_NEED_MB=(MIN_WSL_GB+4)*1024*95/100
set "TB_MEM="
set "TB_SWAP="
if %SWAP_MB% lss 7372 set "TB_SWAP=8GB"
if %PC_MB% geq %PC_NEED_MB% set "TB_MEM=%MIN_WSL_GB%GB"
echo.
if defined TB_MEM goto memory_raise
echo This PC has %PC_GB% GB of memory and WSL gets %WSL_GB% GB of it. Builds need %MIN_WSL_GB% GB
echo for the fastest version of the game; with less they still finish, but the game runs slower.
if not defined TB_SWAP goto tools
echo Swap space on disk keeps the build from running out of memory.
set "CHANGE=swap=8GB"
goto memory_ask
:memory_raise
echo WSL gets %WSL_GB% GB of this PC's %PC_GB% GB of memory. Builds need %MIN_WSL_GB% GB for the
echo fastest version of the game; with less they still finish, but the game runs slower.
set "CHANGE=memory=%TB_MEM%"
if defined TB_SWAP set "CHANGE=memory=%TB_MEM% and swap=8GB"
:memory_ask
echo terrabuilder can set %CHANGE% in %USERPROFILE%\.wslconfig (your other settings
echo stay) and restart WSL, which closes open Linux windows.
set "ANSWER=y"
set /p "ANSWER=Change it now? [Y/n] "
if /i "%ANSWER%"=="yes" set "ANSWER=y"
if /i not "%ANSWER%"=="y" goto tools
rem Sets the keys in [wsl2], replacing lines that set them already and keeping everything else.
powershell -NoProfile -Command "$f=Join-Path $env:USERPROFILE '.wslconfig'; $set=[ordered]@{}; if ($env:TB_MEM) {$set['memory']=$env:TB_MEM}; if ($env:TB_SWAP) {$set['swap']=$env:TB_SWAP}; $old=@(); if (Test-Path -LiteralPath $f) {$old=[IO.File]::ReadAllLines($f)}; $new=New-Object Collections.Generic.List[string]; $sect=''; $seen=$false; foreach ($l in $old) { if ($l -match '^\s*\[(.+)\]\s*$') { if ($sect -eq 'wsl2') { foreach ($k in @($set.Keys)) {$new.Add($k+'='+$set[$k])}; $set.Clear() }; $sect=$matches[1].Trim().ToLower(); if ($sect -eq 'wsl2') {$seen=$true} } elseif ($sect -eq 'wsl2' -and $l -match '^\s*(\w+)\s*=' -and $set.Contains($matches[1].ToLower())) { $k=$matches[1].ToLower(); $new.Add($k+'='+$set[$k]); $set.Remove($k); continue }; $new.Add($l) }; if ($set.Count) { if (-not $seen) {$new.Add('[wsl2]')}; foreach ($k in @($set.Keys)) {$new.Add($k+'='+$set[$k])} }; [IO.File]::WriteAllLines($f, $new)"
if %errorlevel% neq 0 goto memory_failed
>> "%TRACE%" echo set %CHANGE% in .wslconfig
call :wslq --shutdown
echo Done.
goto tools
:memory_failed
echo Changing .wslconfig failed, so the build runs with WSL's memory as it is.

:tools
echo Checking the Linux tools terrabuilder needs: Podman, git, rsync and Python
echo (installing them the first time takes a few minutes).
rem Podman only when neither Podman nor a Docker that works without sudo is there.
set "ENGINE=podman"
wsl.exe -d %DISTRO% -e sh -c "command -v podman || docker info" >nul 2>&1
if %errorlevel% equ 0 set "ENGINE="
set "WHY=Installing the Linux tools failed."
call :wsl -d %DISTRO% -u root -e sh -c "need=; for tool in git rsync python3 %ENGINE%; do command -v $tool >/dev/null || need=$need' '$tool; done; case $need in '') exit 0;; esac; echo Installing$need; export DEBIAN_FRONTEND=noninteractive; (apt-get update -qq && apt-get install -y -qq$need) >/tmp/terrabuilder-apt.log 2>&1 || { tail -n 20 /tmp/terrabuilder-apt.log; exit 1; }"
if %errorlevel% neq 0 goto failed

set "WHY=Downloading terrabuilder-nx failed."
call :wsl -d %DISTRO% --cd ~ -e sh -c "if [ -d terrabuilder-nx/.git ]; then git -C terrabuilder-nx pull -q --ff-only || echo Could not update terrabuilder-nx, so the copy you have is used.; else echo Downloading terrabuilder-nx; git clone -q --branch %TERRABUILDER_BRANCH% %TERRABUILDER_REPO% terrabuilder-nx; fi"
if %errorlevel% neq 0 goto failed

rem A report zip that is new after a failed build is the one the build saved: the file to send.
call :newest_report
set "BEFORE=%REPORT%"
wsl.exe -d %DISTRO% --cd ~ -e terrabuilder-nx/scripts/windows/launch.sh "%HERE%." %*
set "CODE=%errorlevel%"
if %CODE% equ 0 goto end
rem 130: the build was cancelled with Ctrl+C.
if %CODE% equ 130 goto end
set "RC=1"
call :newest_report
if defined REPORT if not "%REPORT%"=="%BEFORE%" goto build_failed
set "WHY=The build in %DISTRO% stopped with exit code %CODE%."
goto failed

:build_failed
set "SEND=%REPORT%"
goto send

:no_wsl
set "WHY=wsl.exe is missing."
echo This Windows has no WSL. terrabuilder needs Windows 10 version 2004 or later, or Windows 11.
goto failed

:too_old
set "WHY=Windows build %BUILD% is too old for WSL 2."
echo This Windows is too old for WSL 2. terrabuilder needs Windows 10 version 2004 or later,
echo or Windows 11: install the updates in Settings, Windows Update, then run this again.
goto failed

:failed
set "RC=1"
echo.
call :launcher_log

:send
echo.
echo terrabuilder stopped. If you need help, send this one file:
for %%f in ("%SEND%") do echo   %%~f
rem Show it in Explorer, ready to attach.
explorer.exe /select,"%SEND%"

:end
del "%OUT%" "%OUT%.install" "%TRACE%" >nul 2>&1
echo.
pause
exit /b %RC%


rem ---- subroutines --------------------------------------------------------------------------

:wsl
rem Runs wsl.exe with the arguments; its output is shown and kept in OUT and TRACE.
set "SHOW=1"
goto wsl_run
:wslq
rem The same without showing the output.
set "SHOW="
:wsl_run
>> "%TRACE%" echo ^> wsl.exe %*
wsl.exe %* > "%OUT%" 2>&1
set "CODE=%errorlevel%"
for %%f in ("%OUT%") do if %%~zf gtr 0 call :utf8
if defined SHOW call :show
type "%OUT%" >> "%TRACE%"
>> "%TRACE%" echo [exit code %CODE%]
exit /b %CODE%

:utf8
rem Older wsl.exe ignores WSL_UTF8 and writes UTF-16: convert OUT so findstr can search it.
powershell -NoProfile -Command "$b=[IO.File]::ReadAllBytes($env:OUT); if ($b.Length -gt 1 -and $b[1] -eq 0) {[IO.File]::WriteAllText($env:OUT, [Text.Encoding]::Unicode.GetString($b))}" >nul 2>&1
exit /b

:show
rem Shows OUT in UTF-8, so messages in other languages read right.
set "CP="
for /f "tokens=2 delims=:" %%c in ('chcp') do set "CP=%%c"
chcp 65001 >nul
type "%OUT%"
if defined CP chcp %CP:.=% >nul
exit /b

:restart_needed
rem "wsl --install" says so (3010 is "restart required"; current WSL skips the distribution and
rem exits with 0), or Windows has a restart pending.
if defined RESUMED exit /b 1
if "%INSTALL_CODE%"=="3010" exit /b 0
if "%INSTALL_CODE%"=="0" exit /b 0
findstr /i /c:"restart" /c:"reboot" "%OUT%.install" >nul 2>&1
if %errorlevel% equ 0 exit /b 0
:restart_pending
rem Right after the restart the launcher asked for, another one won't help: no loops.
if defined RESUMED exit /b 1
:reboot_flag
reg query "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending" >nul 2>&1
exit /b %errorlevel%

:boot_time
set "BOOT="
for /f %%t in ('powershell -NoProfile -Command "(Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToString('yyyyMMddHHmmss')"') do set "BOOT=%%t"
exit /b

:newest_report
set "REPORT="
for /f "delims=" %%f in ('dir /b /o:n "%HERE%Output\terrabuilder-report-*.zip" 2^>nul') do set "REPORT=%HERE%Output\%%f"
exit /b

:launcher_log
rem Output\logs\<time>-launcher.log: what the launcher ran and saw, and this PC's WSL.
set "STAMP="
for /f %%s in ('powershell -NoProfile -Command "Get-Date -Format yyyy-MM-dd_HHmmss"') do set "STAMP=%%s"
if not defined STAMP set "STAMP=%RANDOM%"
if not exist "%HERE%Output\logs" mkdir "%HERE%Output\logs"
set "LOG=%HERE%Output\logs\%STAMP%-launcher.log"
>> "%TRACE%" echo.
>> "%TRACE%" echo error: %WHY%
>> "%TRACE%" echo.
ver >> "%TRACE%"
reg query "HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion" /v DisplayVersion >> "%TRACE%" 2>&1
call :reboot_flag
>> "%TRACE%" echo restart pending: %errorlevel% (0: yes)
call :log_wsl --version
call :log_wsl --status
call :log_wsl -l -v
copy /y "%TRACE%" "%LOG%" >nul
set "SEND=%LOG%"
rem When Ubuntu runs and has terrabuilder, its report zip holds this log and the Linux side's view.
echo Saving a report for bug reports.
call :newest_report
set "BEFORE=%REPORT%"
call :wslq -d %DISTRO% --cd "%HERE%." -e sh -c "t=$HOME/terrabuilder-nx/terrabuilder; test -x $t && $t report --out Output"
call :newest_report
if defined REPORT if not "%REPORT%"=="%BEFORE%" set "SEND=%REPORT%"
exit /b

:log_wsl
>> "%TRACE%" echo.
>> "%TRACE%" echo ^> wsl.exe %*
wsl.exe %* > "%OUT%" 2>&1
call :utf8
type "%OUT%" >> "%TRACE%"
exit /b
