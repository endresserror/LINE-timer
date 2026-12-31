@echo off
setlocal
pushd "%~dp0.." || exit /b 1
set "FX=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
if not exist "%FX%\csc.exe" set "FX=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319"
"%FX%\csc.exe" /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 /langversion:5 /out:linetimer.exe /lib:"%FX%\WPF" /reference:PresentationFramework.dll,PresentationCore.dll,System.Xaml.dll,WindowsBase.dll,UIAutomationClient.dll,UIAutomationTypes.dll /resource:src\Main.xaml,Main.xaml src\*.cs
if errorlevel 1 (
    echo Build failed.
    popd
    exit /b 1
)
echo Built linetimer.exe
popd
