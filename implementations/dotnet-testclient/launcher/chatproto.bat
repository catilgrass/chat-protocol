@echo off
rem ---------------------------------------------------------------------------
rem  chatproto.bat - thin command-line wrapper around chatproto.exe
rem
rem  Purpose: run chatproto from a folder other than the executable's location,
rem  and keep the window open when it is double-clicked instead of typed into.
rem
rem  Everything is forwarded verbatim, so every command works:
rem      chatproto.bat conformance
rem      chatproto.bat selftest
rem      chatproto.bat serve --tcp-port 7480 --http-port 7481 --echo
rem      chatproto.bat connect tcp://127.0.0.1:7480 -c general
rem      chatproto.bat --help
rem
rem  Exit code is preserved, so it is safe to use in scripts and pipelines.
rem ---------------------------------------------------------------------------

setlocal EnableExtensions

set "EXE=%~dp0chatproto.exe"

if not exist "%EXE%" (
    echo [chatproto] chatproto.exe was not found next to this script.
    echo [chatproto] expected at: "%EXE%"
    echo [chatproto] keep chatproto.bat in the same folder as chatproto.exe,
    echo [chatproto] or build the executable with:
    echo [chatproto]   pwsh build\publish-single-exe.ps1 -Offline
    echo.
    pause
    exit /b 1
)

if "%~1"=="" goto NOARGS

rem Forward all arguments. Nothing is echoed, so output stays clean for piping.
"%EXE%" %*
exit /b %ERRORLEVEL%

:NOARGS
rem Double-clicked with no arguments: print the command overview and keep the
rem window open so the text can actually be read.
"%EXE%"
set "CODE=%ERRORLEVEL%"
echo.
pause
exit /b %CODE%
