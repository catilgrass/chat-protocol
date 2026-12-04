@echo off
rem ---------------------------------------------------------------------------
rem  start.bat - double-click launcher with a small menu
rem
rem  For people who just want to test the protocol without remembering command
rem  lines. Every entry only runs chatproto.exe, so nothing can go wrong that the
rem  executable itself would not also report.
rem
rem  Messages are intentionally ASCII only: a .bat with non-ASCII text renders
rem  incorrectly on consoles whose code page differs from the file encoding.
rem ---------------------------------------------------------------------------

setlocal EnableExtensions
chcp 65001 >nul 2>&1

set "EXE=%~dp0chatproto.exe"
set "IDENTITY=%~dp0chatproto-identity.json"
set "DEFAULT_EP=tcp://127.0.0.1:7480"

if not exist "%EXE%" (
    echo [chatproto] chatproto.exe was not found next to this script.
    echo [chatproto] expected at: "%EXE%"
    echo.
    pause
    exit /b 1
)

:MENU
cls
echo ================================================================
echo    ChatProtocol v1  -  test client
echo ================================================================
echo.
echo    1   conformance    run the spec conformance vectors
echo    2   selftest       built-in server + client, tcp/ws/http
echo    3   serve          start the built-in test server
echo    4   connect        connect and chat (interactive)
echo    5   fuzz           send malformed frames to a server
echo    9   help           list every command and option
echo    0   exit
echo.
set "CH="
set /p "CH=Select a number and press Enter: "

if "%CH%"=="0" goto END
if "%CH%"=="1" goto CONF
if "%CH%"=="2" goto SELF
if "%CH%"=="3" goto SERVE
if "%CH%"=="4" goto CONNECT
if "%CH%"=="5" goto FUZZ
if "%CH%"=="9" goto HELP

echo.
echo   No selection - exiting.
pause >nul
goto END

rem ---------------------------------------------------------------------------

:CONF
cls
echo Running the conformance vectors (offline, embedded in the exe)...
echo.
"%EXE%" conformance
goto DONEPAUSE

:SELF
cls
echo Starting the built-in server on ephemeral ports and driving real clients
echo through every binding. This takes a few seconds.
echo.
"%EXE%" selftest
goto DONEPAUSE

:HELP
cls
"%EXE%" --help
goto DONEPAUSE

:SERVE
cls
echo The test server will listen on:
echo     tcp://127.0.0.1:7480
echo     ws://127.0.0.1:7481/chat
echo     http://127.0.0.1:7481/chat
echo.
echo Press Ctrl+C to stop the server.
echo.
"%EXE%" serve --tcp-port 7480 --http-port 7481 --echo --peer srv-local
goto DONEPAUSE

:CONNECT
cls
set "EP="
set /p "EP=Endpoint [%DEFAULT_EP%]: "
if "%EP%"=="" set "EP=%DEFAULT_EP%"

set "CONV="
set /p "CONV=Conversation [general]: "
if "%CONV%"=="" set "CONV=general"

echo.
echo Connecting to %EP% (conversation: %CONV%)
echo Type a message and press Enter. /help lists commands, /quit exits.
echo.
"%EXE%" connect "%EP%" -c "%CONV%" --identity "%IDENTITY%"
goto DONEPAUSE

:FUZZ
cls
set "TARGET="
set /p "TARGET=Target TCP endpoint [%DEFAULT_EP%]: "
if "%TARGET%"=="" set "TARGET=%DEFAULT_EP%"
echo.
"%EXE%" fuzz "%TARGET%"
goto DONEPAUSE

rem ---------------------------------------------------------------------------

:DONEPAUSE
echo.
echo ----------------------------------------------------------------
pause
goto MENU

:END
endlocal
exit /b 0
