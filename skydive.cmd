@echo off
setlocal
set "ROOT=%~dp0"
if exist "%USERPROFILE%\.dotnet-sdk-10.0.400\dotnet.exe" (
    set "DOTNET_ROOT=%USERPROFILE%\.dotnet-sdk-10.0.400"
    set "PATH=%USERPROFILE%\.dotnet-sdk-10.0.400;%PATH%"
)
set "EXE=%ROOT%windows-app\Skydive.App\bin\Release\net10.0-windows\Skydive.exe"
if not exist "%EXE%" set "EXE=%ROOT%windows-app\Skydive.App\bin\Debug\net10.0-windows\Skydive.exe"
if not exist "%EXE%" (
    echo Compilando Skydive para Windows...
    dotnet build "%ROOT%windows-app\Skydive.App\Skydive.App.csproj" -c Release
    set "EXE=%ROOT%windows-app\Skydive.App\bin\Release\net10.0-windows\Skydive.exe"
)
start "" "%EXE%"
