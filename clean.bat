@echo off
rem Removes build output and debug leftovers. Keeps dist\Politer.exe, snippets.ini, politer.ini and History.
setlocal
cd /d "%~dp0"

echo Cleaning build output...
for %%P in (src\Politer src\Politer.Core tests\Politer.Tests) do (
    if exist "%%P\bin" rd /s /q "%%P\bin"
    if exist "%%P\obj" rd /s /q "%%P\obj"
)
for /d /r %%D in (TestResults) do if exist "%%D" rd /s /q "%%D"
if exist ".vs" rd /s /q ".vs"

if exist dist (
    echo Cleaning debug files in dist...
    del /q "dist\*.pdb" 2>nul
    del /q "dist\politer.log" "dist\politer.log.*" 2>nul
)

echo Done.
endlocal
