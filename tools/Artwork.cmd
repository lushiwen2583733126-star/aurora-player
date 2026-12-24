@echo off
setlocal
cd /d "%~dp0.."
if not exist build mkdir build
"%windir%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /optimize+ /codepage:65001 /r:System.Drawing.dll /out:build\Artwork.exe tools\Artwork.cs || exit /b 1
build\Artwork.exe assets
