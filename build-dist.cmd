@echo off
rem 一次编出四个预测时长的 DLL：dist\30ms、dist\60ms、dist\120ms、dist\160ms
rem 用法：双击，或在命令行执行 build-dist.cmd
setlocal
cd /d "%~dp0"

for %%d in (30 60 120 160) do (
    echo === PredictDurationMs=%%d ===
    dotnet build "src\Cvte.Paint.InkPredictor.csproj" -c Release -v q -nologo /p:PredictDurationMs=%%d
    if errorlevel 1 goto :failed
    if not exist "dist\%%dms" mkdir "dist\%%dms"
    copy /y "src\bin\Release\Cvte.Paint.InkPredictor.dll" "dist\%%dms\" >nul
)

echo.
echo 完成：dist\30ms、dist\60ms、dist\120ms、dist\160ms
exit /b 0

:failed
echo.
echo 编译失败，已中止。
exit /b 1
