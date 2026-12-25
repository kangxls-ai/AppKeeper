@echo off
pushd "%~dp0"
java -jar PigeonRelay.jar %*
set "relay_exit=%ERRORLEVEL%"
popd
exit /b %relay_exit%
