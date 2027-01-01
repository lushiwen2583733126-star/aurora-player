@echo off
setlocal EnableExtensions DisableDelayedExpansion
cd /d "%~dp0"
set "fx=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%fx%\csc.exe" (
  echo Microsoft .NET Framework 4.8 x64 is required.
  exit /b 1
)
set "bin=build\Aurora"
if not exist "%bin%\assets\shaders" mkdir "%bin%\assets\shaders"
if not exist "%bin%\licenses" mkdir "%bin%\licenses"
if not exist "%bin%\docs" mkdir "%bin%\docs"
set "refs=/r:System.Web.Extensions.dll /r:System.Net.Http.dll /r:System.IO.Compression.dll /r:System.Xaml.dll /r:System.Management.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll"
set "wpf=/r:"%fx%\WPF\PresentationCore.dll" /r:"%fx%\WPF\PresentationFramework.dll" /r:"%fx%\WPF\WindowsBase.dll""
set "ui=/resource:src\Main.xaml,Aurora.Main.xaml /resource:src\Theme.xaml,Aurora.Theme.xaml"
set "ui=%ui% /resource:src\ui\Home.xaml,Aurora.Home.xaml /resource:src\ui\Library.xaml,Aurora.Library.xaml"
set "ui=%ui% /resource:src\ui\Player.xaml,Aurora.Player.xaml /resource:src\ui\Settings.xaml,Aurora.Settings.xaml"
set "ui=%ui% /resource:src\ui\Dialogs.xaml,Aurora.Dialogs.xaml /resource:src\ui\Look.xaml,Aurora.Look.xaml"
set "common=/nologo /codepage:65001 /langversion:5 /warn:4 /warnaserror+ /optimize+ /platform:x64 /win32manifest:src\app.manifest %ui%"
"%fx%\csc.exe" %common% %refs% %wpf% /target:winexe /main:Aurora.Program /win32icon:assets\Aurora.ico /out:"%bin%\Aurora.exe" src\*.cs || exit /b 1
copy /y "src\Aurora.exe.config" "%bin%\" >nul || exit /b 1
for %%i in (assets\*.jpg assets\*.ico assets\*.lua assets\*.vpy) do copy /y "%%i" "%bin%\assets\" >nul || exit /b 1
for %%i in (assets\shaders\*.glsl) do copy /y /b "%%i" "%bin%\assets\shaders\" >nul || exit /b 1
for %%i in (licenses\*) do copy /y /b "%%i" "%bin%\licenses\" >nul || exit /b 1
for %%i in (LICENSE README.md NOTICE.md VALIDATION.md) do if exist "%%i" copy /y "%%i" "%bin%\" >nul || exit /b 1
if not exist "%bin%\tools\cat" mkdir "%bin%\tools\cat" || exit /b 1
copy /y /b "tools\cat\bridge.py" "%bin%\tools\cat\" >nul || exit /b 1
copy /y /b "tools\cat\protocol_launcher.py" "%bin%\tools\cat\" >nul || exit /b 1
for %%i in (docs\NETWORK.md docs\DailyControls.md docs\validation-0.4.2.json docs\validation-0.4.3.json docs\Aurora-0.4.3-home.jpg) do copy /y "%%i" "%bin%\docs\" >nul || exit /b 1
echo Built %bin%\Aurora.exe
if /i "%~1"=="test" (
  "%fx%\csc.exe" %common% %refs% %wpf% /target:exe /main:Aurora.Tests /out:"%bin%\Tests.exe" src\*.cs test\*.cs || exit /b 1
  "%bin%\Tests.exe" || exit /b 1
)
exit /b 0
