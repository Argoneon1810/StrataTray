@echo off
rem Builds StrataTray.exe with the C# compiler that ships with Windows (.NET Framework 4). No SDK needed.
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo csc.exe not found. Install or enable .NET Framework 4.
    exit /b 1
)
set "OUT=%~1"
if "%OUT%"=="" set "OUT=%~dp0StrataTray.exe"
rem The chat page and the WebView2 parts go into the exe. fetch.ps1 gets them when third_party is empty;
rem embed.ps1 stops the build when a fetched file was edited.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\build\fetch.ps1"
if errorlevel 1 exit /b 1
set "RSP=%TEMP%\StrataTray.embed.%RANDOM%%RANDOM%.rsp"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\build\embed.ps1" -Out "%RSP%"
if errorlevel 1 exit /b 1
"%CSC%" /nologo /target:winexe /optimize+ /codepage:65001 /out:"%OUT%" ^
    /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
    /r:"%~dp0third_party\webview2\Microsoft.Web.WebView2.Core.dll" /r:"%~dp0third_party\webview2\Microsoft.Web.WebView2.WinForms.dll" ^
    @"%RSP%" /recurse:"%~dp0src\*.cs"
set "RC=%ERRORLEVEL%"
del "%RSP%" 2>nul
exit /b %RC%

