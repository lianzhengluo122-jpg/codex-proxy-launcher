@echo off
setlocal
pushd "%~dp0" || exit /b 1
set "FX=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
set "ICON="
if exist "Launcher.ico" set "ICON=/win32icon:Launcher.ico"
"%FX%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /win32manifest:app.manifest %ICON% ^
 /out:..\CodexLauncher.exe /resource:Window.xaml,Window.xaml /resource:..\codex-proxy.example.yaml,Template.yaml /lib:"%FX%\WPF" ^
 /r:WindowsBase.dll,PresentationCore.dll,PresentationFramework.dll,System.Xaml.dll ^
 /r:System.IO.Compression.dll,System.IO.Compression.FileSystem.dll,System.Windows.Forms.dll,System.Drawing.dll ^
 Native.cs NodeConfig.cs Engine.cs Clients.cs Launcher.cs
set "STATUS=%ERRORLEVEL%"
popd
exit /b %STATUS%
