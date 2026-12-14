@echo off
setlocal
set "APPDIR=%~dp0app"
if not exist "%APPDIR%" (
  echo 缺少 app 目录，请先运行 build.ps1 构建。
  pause
  exit /b 1
)
for /f "delims=" %%d in ('dir /b /ad /o-n "%APPDIR%" 2^>nul') do (
  if exist "%APPDIR%\%%d\DSH-Shell.exe" (
    start "" "%APPDIR%\%%d\DSH-Shell.exe"
    exit /b 0
  )
)
echo 未在 %APPDIR% 下找到 DSH-Shell.exe
pause
exit /b 1
