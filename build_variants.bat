@echo off
rem Build EasiCameraPredictor variants (30/60/120/160 ms prediction horizon).
rem The horizon is passed as a build parameter: /p:PredictDurationMs=NN.
rem A plain "dotnet build" (no parameter) defaults to 120 ms.
rem Output: bin\NN\EasiCameraPredictor.dll
rem The shared obj folder is wiped before each build: MSBuild incremental compilation
rem may not recompile when only build parameters change.
setlocal
cd /d "%~dp0"

if exist obj rmdir /s /q obj
if exist bin rmdir /s /q bin

for %%d in (30 60 120 160) do (
    echo === Building %%d ms variant ===
    dotnet build "EasiCameraPredictor.csproj" -c Release -v q -nologo /p:PredictDurationMs=%%d /p:OutputPath=bin\%%d
    if errorlevel 1 (
        echo BUILD FAILED for %%d ms
        exit /b 1
    )
    rmdir /s /q obj
)

echo.
echo All variants built:
echo   bin\30\EasiCameraPredictor.dll   ^(30 ms^)
echo   bin\60\EasiCameraPredictor.dll   ^(60 ms^)
echo   bin\120\EasiCameraPredictor.dll  ^(120 ms^)
echo   bin\160\EasiCameraPredictor.dll  ^(160 ms^)
endlocal

