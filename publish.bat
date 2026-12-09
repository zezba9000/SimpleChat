@echo off
setlocal
set "root=%~dp0"
if not "%~2"=="" goto usage
if "%~1"=="" goto both
if /i "%~1"=="all" goto both
if /i "%~1"=="win-x64" goto x64
if /i "%~1"=="win-x86" goto x86
:usage
echo Usage: publish.bat [all ^| win-x64 ^| win-x86] 1>&2
exit /b 2

:both
call :publish win-x64
if errorlevel 1 exit /b %errorlevel%
:x86
call :publish win-x86
exit /b %errorlevel%

:x64
call :publish win-x64
exit /b %errorlevel%

:publish
dotnet publish "%root%SimpleChat\SimpleChat.csproj" -c Release -r %1 --self-contained true -p:PublishTrimmed=true -o "%root%artifacts\publish\%1"
exit /b %errorlevel%
