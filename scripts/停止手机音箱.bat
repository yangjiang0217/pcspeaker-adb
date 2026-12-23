@echo off
setlocal
echo 停止手机当音箱…
taskkill /f /im PcSpeaker.exe >nul 2>&1
for /f "skip=1 tokens=1" %%d in ('adb devices') do if not "%%d"=="" adb -s %%d shell am force-stop com.doubao.pcspeaker
for /f "skip=1 tokens=1" %%d in ('adb devices') do if not "%%d"=="" adb -s %%d reverse --remove-all
echo 已停止。
ping -n 3 127.0.0.1 >nul