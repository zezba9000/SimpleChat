@echo off
setlocal
set "root=%~dp0"
set "targets=win-x64 win-x86 win-arm64"
if not "%~2"=="" goto usage
if "%~1"=="" goto publish
if /i "%~1"=="all" goto publish
for %%R in (%targets%) do if /i "%~1"=="%%R" (
    set "targets=%%R"
    goto publish
)
:usage
echo Usage: publish.bat [all ^| win-x64 ^| win-x86 ^| win-arm64] 1>&2
exit /b 2

:publish
for %%R in (%targets%) do (
    dotnet publish "%root%SimpleChat\SimpleChat.csproj" -c Release -r %%R --self-contained true -p:PublishTrimmed=true -o "%root%artifacts\publish\%%R"
    if errorlevel 1 goto failed
)
exit /b 0

:failed
exit /b %errorlevel%
