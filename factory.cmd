@echo off
setlocal
set "FACTORY_CLI="
rem Resolve an immutable build before starting dotnet. The resolver never runs models.
for /f "delims=" %%I in ('node "%~dp0factory\cli-bootstrap.mjs"') do set "FACTORY_CLI=%%I"
if not defined FACTORY_CLI (
    echo ERROR: Cannot prepare the factory CLI. See build/Node errors above. 1>&2
    exit /b 1
)
dotnet "%FACTORY_CLI%" %*
exit /b %errorlevel%
