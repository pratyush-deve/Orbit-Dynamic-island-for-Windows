@echo off
cd /d "%~dp0"
set "DOTNET_ROOT=%USERPROFILE%\.dotnet"
set "PATH=%USERPROFILE%\.dotnet;%PATH%"

if exist "%~dp0ORBIT-WPF\publish\Orbit.exe" (
    start "" "%~dp0ORBIT-WPF\publish\Orbit.exe"
) else if exist "%~dp0publish\Orbit.exe" (
    start "" "%~dp0publish\Orbit.exe"
) else if exist "%~dp0ORBIT-WPF\Orbit\bin\Release\net10.0-windows10.0.19041.0\win-x64\Orbit.exe" (
    start "" "%~dp0ORBIT-WPF\Orbit\bin\Release\net10.0-windows10.0.19041.0\win-x64\Orbit.exe"
) else if exist "%~dp0ORBIT-WPF\Orbit\bin\Release\net10.0-windows10.0.19041.0\Orbit.exe" (
    start "" "%~dp0ORBIT-WPF\Orbit\bin\Release\net10.0-windows10.0.19041.0\Orbit.exe"
) else if exist "%~dp0ORBIT-WPF\Orbit\bin\Debug\net10.0-windows10.0.19041.0\Orbit.exe" (
    start "" "%~dp0ORBIT-WPF\Orbit\bin\Debug\net10.0-windows10.0.19041.0\Orbit.exe"
) else if exist "%~dp0ORBIT-WPF\Orbit\bin\Release\net10.0-windows\Orbit.exe" (
    start "" "%~dp0ORBIT-WPF\Orbit\bin\Release\net10.0-windows\Orbit.exe"
) else (
    start "" "%~dp0ORBIT-WPF\publish\Orbit.exe"
)
