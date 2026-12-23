@echo off
rem Rebuilds CableDrop.exe with the compiler that comes with Windows.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /optimize+ /target:winexe /out:..\CableDrop.exe /win32icon:icon.ico /resource:icon.ico,icon.ico /resource:page.html,page.html /r:System.Windows.Forms.dll /r:System.Drawing.dll CableDrop.cs FolderPicker.cs
