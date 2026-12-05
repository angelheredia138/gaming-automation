@echo off
rem Rebuilds GamingAutomation.exe from GamingAutomation.cs (uses the C# compiler built into Windows).
cd /d "%~dp0"
rem The app runs as admin (started by its scheduled task), so stop it through the task first.
schtasks /End /TN "GamingAutomation - Tray" >nul 2>&1
taskkill /IM GamingAutomation.exe /F >nul 2>&1
ping -n 3 127.0.0.1 >nul
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /optimize /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Web.Extensions.dll /r:System.Net.Http.dll /out:GamingAutomation.exe GamingAutomation.cs
