@echo off
cd /d "%~dp0"
%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:x64 /optimize /unsafe /win32manifest:app.manifest /out:ScreenPen.exe *.cs
