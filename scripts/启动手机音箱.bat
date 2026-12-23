@echo off
setlocal
cd /d "%~dp0.."
set EXE=windows\PcSpeaker.exe
set DEV=

echo [1/5] 检查手机是否连接...
for /f "skip=1 tokens=1" %%d in ('adb devices') do if not "%%d"=="" set DEV=%%d
if "%DEV%"=="" (
  echo     未找到设备，请检查 USB 连接与 USB 调试。
  pause
  exit /b 1
)
echo     手机已连接：%DEV%

echo [2/5] 建立 ADB 隧道 127.0.0.1:7000 ...
adb -s %DEV% reverse --remove-all >nul 2>&1
adb -s %DEV% reverse tcp:7000 tcp:7000 >nul
adb -s %DEV% reverse --list

echo [3/5] 启动电脑端音源...
if not exist "%EXE%" (
  echo     找不到 %EXE%，请先运行 windows\build.ps1 编译。
  pause
  exit /b 1
)
netstat -ano | findstr ":7000" | findstr LISTENING >nul
if not errorlevel 1 goto haveexe
start "" "%EXE%"
ping -n 3 127.0.0.1 >nul
:haveexe
echo     音源已启动

echo [4/5] 拉起手机端 App ...
adb -s %DEV% shell am start -n com.doubao.pcspeaker/.MainActivity >nul

echo [5/5] 等待手机连接...
set N=0
:wait
ping -n 2 127.0.0.1 >nul
set /a N+=1
netstat -ano | findstr ":7000" | findstr ESTABLISHED >nul
if not errorlevel 1 goto ok
if %N% LSS 8 goto wait
echo     手机没连上，请确认 App 已打开，或重新插拔 USB。
goto end

:ok
echo     链路已连通，电脑声音正实时送到手机外放。

:end
echo.
echo 完成。要停就双击 scripts\停止手机音箱.bat
pause