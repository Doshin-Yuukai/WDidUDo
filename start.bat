@echo off
setlocal
set "ROOT=%~dp0"
set "DIST_EXE=%ROOT%dist\WDidUDo.exe"
set "BIN_EXE=%ROOT%src\WDidUDo\bin\Release\net10.0-windows\WDidUDo.exe"

where dotnet >nul 2>nul
if errorlevel 1 (
    if exist "%DIST_EXE%" (
        start "" /D "%ROOT%dist" "%DIST_EXE%"
        exit /b 0
    )
    if exist "%BIN_EXE%" (
        start "" /D "%ROOT%src\WDidUDo\bin\Release\net10.0-windows" "%BIN_EXE%"
        exit /b 0
    )
    echo .NET SDK not found and no prebuilt WDidUDo.exe found.
    pause
    exit /b 1
)

dotnet build "%ROOT%src\WDidUDo\WDidUDo.csproj" -c Release -nologo -v quiet
if errorlevel 1 (
    echo Build failed.
    pause
    exit /b 1
)

start "" /D "%ROOT%src\WDidUDo\bin\Release\net10.0-windows" "%BIN_EXE%"
exit /b 0
