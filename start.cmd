@echo off
call "%~dp0factory.cmd" start %*
exit /b %errorlevel%
