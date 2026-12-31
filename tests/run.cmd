@echo off
setlocal
pushd "%~dp0.." || exit /b 1
set "FX=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FX%\csc.exe" set "FX=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319"
set "TEST=%TEMP%\LineTimerTests-%RANDOM%-%RANDOM%.exe"
"%FX%\csc.exe" /nologo /target:exe /define:LINE_TIMER_TESTS /main:LineTimer.MainScreen /codepage:65001 /langversion:5 /out:"%TEST%" /lib:"%FX%\WPF" /reference:PresentationFramework.dll,PresentationCore.dll,System.Xaml.dll,WindowsBase.dll,UIAutomationClient.dll,UIAutomationTypes.dll /resource:src\Main.xaml,Main.xaml src\*.cs tests\MonitorTests.cs
if errorlevel 1 (
    popd
    exit /b 1
)
"%TEST%"
set "RESULT=%errorlevel%"
del "%TEST%"
popd
exit /b %RESULT%
