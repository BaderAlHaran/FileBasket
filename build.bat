@echo off
rem Builds FileBasket.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem No internet connection or downloads needed.
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo Could not find csc.exe - .NET Framework 4 is required.
  pause
  exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /out:FileBasket.exe /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll FileBasket.cs
if errorlevel 1 (
  echo.
  echo Build FAILED.
  pause
  exit /b 1
)
echo Built FileBasket.exe
