@echo off
call "%~dp0factory.cmd" create %*
exit /b %errorlevel%
