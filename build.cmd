@echo off
rem Builds ShitCleaner.exe with the C# compiler that ships with every Windows 10/11 (.NET Framework 4.x).
rem No SDK or downloads needed. Output: bin\ShitCleaner.exe (AnyCPU: x86, x64, ARM64).
setlocal
cd /d "%~dp0"
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo csc.exe not found - .NET Framework 4.x is missing.
  exit /b 1
)
if not exist bin mkdir bin
"%CSC%" /nologo /codepage:65001 /target:winexe /platform:anycpu /optimize+ /debug- ^
  /out:bin\ShitCleaner.exe /win32manifest:app.manifest /win32icon:app.ico /resource:app.ico,ShitCleaner.app.ico ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll /r:System.ServiceProcess.dll ^
  src\*.cs
if errorlevel 1 exit /b 1
echo Built: bin\ShitCleaner.exe
