@echo off
setlocal
set "ROOT=%~dp0"
set "OUT_DIR=%ROOT%dist"
set "TMP_LITE=%ROOT%dist\_lite_tmp"

echo [1/4] Running automated test suite...
dotnet run --project "%ROOT%tests\WDidUDo.Tests\WDidUDo.Tests.csproj" -c Release
if errorlevel 1 (
    echo Tests failed. Aborting publish.
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

echo.
echo [2/4] Publishing low-memory standalone single-file WDidUDo.exe (Self-Contained, memory-mapped)...
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%"
dotnet publish "%ROOT%src\WDidUDo\WDidUDo.csproj" ^
    -c Release ^
    -r win-x64 ^
    --self-contained true ^
    -p:PublishSingleFile=true ^
    -p:IncludeNativeLibrariesForSelfExtract=true ^
    -p:EnableCompressionInSingleFile=false ^
    -p:DebugType=none ^
    -p:DebugSymbols=false ^
    -o "%OUT_DIR%"

if errorlevel 1 (
    echo Publish failed.
    if /i not "%~1"=="--no-pause" pause
    exit /b 1
)

echo.
echo [3/4] Publishing ultra-lightweight WDidUDo-Lite.exe (Framework-Dependent)...
dotnet publish "%ROOT%src\WDidUDo\WDidUDo.csproj" ^
    -c Release ^
    -r win-x64 ^
    --self-contained false ^
    -p:PublishSingleFile=true ^
    -p:DebugType=none ^
    -p:DebugSymbols=false ^
    -o "%TMP_LITE%"

if not errorlevel 1 (
    move /y "%TMP_LITE%\WDidUDo.exe" "%OUT_DIR%\WDidUDo-Lite.exe" >nul
)
if exist "%TMP_LITE%" rmdir /s /q "%TMP_LITE%"

echo.
echo [4/4] Compressing GitHub Release archive WDidUDo-win-x64.zip...
powershell -NoProfile -Command "Compress-Archive -Path '%OUT_DIR%\WDidUDo.exe' -DestinationPath '%OUT_DIR%\WDidUDo-win-x64.zip' -CompressionLevel Optimal -Force"

echo.
echo Done! Release artifacts generated in "%OUT_DIR%":
echo   - WDidUDo-Lite.exe     (Ultra-light single-file EXE for PCs with .NET 10 installed)
echo   - WDidUDo.exe          (Self-contained zero-dependency single-file EXE)
echo   - WDidUDo-win-x64.zip  (Compressed archive ready to upload to GitHub Releases)
exit /b 0
