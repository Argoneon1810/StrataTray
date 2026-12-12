@echo off
rem SDK-free 4-DLL boundary gate (/noconfig) and behavior tests (including pure-POCO UI/ViewModels and non-UI App services).
setlocal
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
    echo [FAIL] csc.exe not found. Install or enable .NET Framework 4.
    exit /b 1
)

set "WORK=%TEMP%\StrataTray.test.%RANDOM%"
mkdir "%WORK%" || exit /b 1
set "IVT=%WORK%\InternalsVisibleTo.cs"
> "%IVT%" echo using System.Runtime.CompilerServices;
>> "%IVT%" echo [assembly: InternalsVisibleTo("Domain")]
>> "%IVT%" echo [assembly: InternalsVisibleTo("Infra")]
>> "%IVT%" echo [assembly: InternalsVisibleTo("UI")]

rem WebView2 is referenced by the UI gate and the tests only: the other layers must compile without it.
rem fetch.ps1 gets it (and the chat page) when third_party is empty.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0tools\build\fetch.ps1"
if errorlevel 1 goto :fail
set "WV2=%~dp0third_party\webview2"

echo [Gate 1/4] Shared.dll (/noconfig)
"%CSC%" /nologo /noconfig /target:library /codepage:65001 /out:"%WORK%\Shared.dll" ^
    /r:System.dll ^
    "%IVT%" "%~dp0src\Shared\*.cs"
if errorlevel 1 goto :fail

echo [Gate 2/4] Domain.dll (/noconfig)
"%CSC%" /nologo /noconfig /target:library /codepage:65001 /out:"%WORK%\Domain.dll" ^
    /r:"%WORK%\Shared.dll" /r:System.dll /r:System.Core.dll ^
    "%IVT%" "%~dp0src\Domain\*.cs" "%~dp0src\Domain\Chat\*.cs"
if errorlevel 1 goto :fail

echo [Gate 3/4] Infra.dll (/noconfig, no WinForms/Drawing)
"%CSC%" /nologo /noconfig /target:library /codepage:65001 /out:"%WORK%\Infra.dll" ^
    /r:"%WORK%\Shared.dll" /r:"%WORK%\Domain.dll" ^
    /r:System.dll /r:System.Core.dll /r:System.Web.Extensions.dll /r:System.Security.dll ^
    "%IVT%" "%~dp0src\Infra\*.cs" "%~dp0src\Infra\Chat\*.cs"
if errorlevel 1 goto :fail

echo [Gate 4/4] UI.dll (/noconfig, no Infra/App)
"%CSC%" /nologo /noconfig /target:library /codepage:65001 /out:"%WORK%\UI.dll" ^
    /r:"%WORK%\Shared.dll" /r:"%WORK%\Domain.dll" ^
    /r:System.dll /r:System.Core.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
    /r:"%WV2%\Microsoft.Web.WebView2.Core.dll" /r:"%WV2%\Microsoft.Web.WebView2.WinForms.dll" ^
    "%IVT%" "%~dp0src\UI\*.cs" "%~dp0src\UI\Chat\*.cs"
if errorlevel 1 goto :fail

echo [Tests] Compiling tests.exe
"%CSC%" /nologo /target:exe /codepage:65001 /out:"%WORK%\tests.exe" ^
    /r:System.Web.Extensions.dll /r:System.Security.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll ^
    "%~dp0src\Shared\*.cs" "%~dp0src\Domain\*.cs" "%~dp0src\Infra\*.cs" "%~dp0src\UI\*.cs" ^
    /r:"%WV2%\Microsoft.Web.WebView2.Core.dll" /r:"%WV2%\Microsoft.Web.WebView2.WinForms.dll" ^
    "%~dp0src\Domain\Chat\*.cs" "%~dp0src\Infra\Chat\*.cs" "%~dp0src\UI\Chat\*.cs" ^
    "%~dp0src\App\*.cs" "%~dp0tests\*.cs"
if errorlevel 1 goto :fail

echo [Tests] Running tests.exe
"%WORK%\tests.exe"
if errorlevel 1 goto :fail

rmdir /s /q "%WORK%" 2>nul
echo [PASS] All 4 boundary gates and tests passed.
exit /b 0

:fail
set "RC=%ERRORLEVEL%"
rmdir /s /q "%WORK%" 2>nul
echo [FAIL] test.cmd failed with exit code %RC%.
exit /b %RC%
