@echo off
rem Rebuilds ClaudeNotify.exe and ClaudeTab.exe into ..\bin. Needs only the .NET Framework 4.x
rem compiler that ships with every Windows 10/11 PC; no SDK or Visual Studio required.
setlocal
set FW=C:\Windows\Microsoft.NET\Framework64\v4.0.30319
set WPF=%FW%\WPF
cd /d "%~dp0"
taskkill /f /im ClaudeNotify.exe >nul 2>&1
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /optimize /out:..\bin\ClaudeNotify.exe ^
  /r:"%WPF%\PresentationFramework.dll" /r:"%WPF%\PresentationCore.dll" /r:"%WPF%\WindowsBase.dll" ^
  /r:"%FW%\System.Xaml.dll" /r:"%FW%\System.Web.Extensions.dll" /r:"%FW%\System.Management.dll" ^
  /r:"%WPF%\UIAutomationClient.dll" /r:"%WPF%\UIAutomationTypes.dll" ^
  ClaudeNotify.cs ClaudeNotifyUI.cs ClaudeNotifyNav.cs || exit /b 1
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /optimize /out:..\bin\ClaudeTab.exe ClaudeTab.cs || exit /b 1
echo Build OK
