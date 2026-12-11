@echo off
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist "%CSC%" (
  echo Could not find the C# compiler that normally ships with Windows.
  pause
  exit /b 1
)
"%CSC%" /nologo /target:winexe /optimize+ /out:TaskbarCat.exe /resource:assets\cat_atlas.png,cat_atlas.png /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll TaskbarCat.cs
if errorlevel 1 (
  echo.
  echo Build failed. Copy the messages above and send them back to me.
  pause
  exit /b 1
)
echo Built TaskbarCat.exe - starting your cat.
start "" TaskbarCat.exe
timeout /t 3 >nul
