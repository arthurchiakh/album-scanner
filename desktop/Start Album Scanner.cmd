@echo off
cd /d "%~dp0.."
if exist "artifacts\AlbumScanner-win-x64-viewer\AlbumScanner.exe" (
    start "" "artifacts\AlbumScanner-win-x64-viewer\AlbumScanner.exe" "--data=%CD%\data"
    exit /b
)
if exist "artifacts\AlbumScanner-win-x64-review\AlbumScanner.exe" (
    start "" "artifacts\AlbumScanner-win-x64-review\AlbumScanner.exe" "--data=%CD%\data"
    exit /b
)
if exist "artifacts\AlbumScanner-win-x64-fast\AlbumScanner.exe" (
    start "" "artifacts\AlbumScanner-win-x64-fast\AlbumScanner.exe" "--data=%CD%\data"
    exit /b
)
if exist "artifacts\AlbumScanner-win-x64\AlbumScanner.exe" (
    start "" "artifacts\AlbumScanner-win-x64\AlbumScanner.exe" "--data=%CD%\data"
    exit /b
)
if exist "desktop\src\AlbumScanner.Desktop\bin\Release\net10.0-windows\AlbumScanner.exe" (
    start "" "desktop\src\AlbumScanner.Desktop\bin\Release\net10.0-windows\AlbumScanner.exe" "--data=%CD%\data"
    exit /b
)
echo Please run build.ps1 first.
pause
