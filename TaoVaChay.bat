@echo off
setlocal
cd /d "%~dp0"
title Tao DieuKhienPC.exe
echo ==================================================
echo    DIEU KHIEN PC TU DIEN THOAI - tao file chay
echo ==================================================
echo.

set "CSC="
if exist "%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not defined CSC if exist "%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not defined CSC if exist "%WINDIR%\Microsoft.NET\Framework64\v3.5\csc.exe" set "CSC=%WINDIR%\Microsoft.NET\Framework64\v3.5\csc.exe"
if not defined CSC if exist "%WINDIR%\Microsoft.NET\Framework\v3.5\csc.exe" set "CSC=%WINDIR%\Microsoft.NET\Framework\v3.5\csc.exe"
if not defined CSC goto nocsc

set "LIBOPT="
if "%CSC:v3.5=%"=="%CSC%" goto haslib
set "REFDIR=%ProgramFiles%\Reference Assemblies\Microsoft\Framework\v3.5"
if exist "%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\v3.5" set "REFDIR=%ProgramFiles(x86)%\Reference Assemblies\Microsoft\Framework\v3.5"
set LIBOPT=/lib:"%REFDIR%"
:haslib

set "ICONOPT="
if exist "DieuKhienPC.ico" set "ICONOPT=/win32icon:DieuKhienPC.ico"

tasklist /fi "imagename eq DieuKhienPC.exe" 2>nul | find /i "DieuKhienPC.exe" >nul
if not errorlevel 1 (
  echo Chuong trinh dang chay - dang dong ban cu de tao ban moi...
  taskkill /im DieuKhienPC.exe >nul 2>&1
  timeout /t 2 >nul
)

echo Dang tao DieuKhienPC.exe ...
set "REFS=/r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll"
"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /out:DieuKhienPC.exe %LIBOPT% %ICONOPT% %REFS% DieuKhienPC.cs
if not errorlevel 1 goto ok
if not defined ICONOPT goto fail
echo Thu tao lai khong kem bieu tuong...
"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /out:DieuKhienPC.exe %LIBOPT% %REFS% DieuKhienPC.cs
if errorlevel 1 goto fail
:ok

echo.
echo XONG! Da tao DieuKhienPC.exe - dang mo chuong trinh...
echo Lan sau chi can mo DieuKhienPC.exe
start "" "%~dp0DieuKhienPC.exe"
timeout /t 4 >nul
exit /b 0

:nocsc
echo Khong tim thay trinh bien dich csc.exe cua .NET Framework tren may nay.
echo Hay cai .NET Framework 4.8 cua Microsoft roi chay lai file nay.
pause
exit /b 1

:fail
echo.
echo LOI: chua tao duoc DieuKhienPC.exe. Hay chup man hinh nay gui lai de sua.
pause
exit /b 1
