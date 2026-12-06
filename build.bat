@echo off
rem 编译 EasiCameraPredictor.dll（net48，AnyCPU 纯 IL）
set CSC=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set MAIN=C:\Program Files (x86)\Seewo\EasiCamera\EasiCamera_2.0.10.4023\Main
set WPF=C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF
set OUT=%~dp0EasiCameraPredictor.dll

"%CSC%" -nologo -target:library -optimize+ ^
  -out:"%OUT%" ^
  -r:"%WPF%\WindowsBase.dll" ^
  -r:"%WPF%\PresentationCore.dll" ^
  -r:"%WPF%\PresentationFramework.dll" ^
  -r:"%MAIN%\Cvte.Paint.Shell.dll" ^
  -r:"%MAIN%\Cvte.Paint.Framework.dll" ^
  -r:"%MAIN%\EasiCamera.Business.dll" ^
  "%~dp0LinearPredictor.cs" ^
  "%~dp0PredictorSoftPenDynamicInk.cs" ^
  "%~dp0PredictorCameraSoftPenMode.cs"

if %errorlevel%==0 (
  echo.
  echo OK: %OUT%
) else (
  echo.
  echo BUILD FAILED, errorlevel=%errorlevel%
)
pause
