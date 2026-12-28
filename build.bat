@echo off
setlocal EnableDelayedExpansion
title Build KSP Ray Tracer
rem ==========================================================================
rem  Builds the mod. The result goes to GameData\KSPRayTracer, in this folder.
rem    1. The shaders, with Unity 6000.7.0b11 (its window does not open).
rem    2. The two DLLs, with the .NET SDK 8 or newer. They come already built, so
rem       this step only runs if you give your KSP folder.
rem
rem  Usage:  build.bat   or   build.bat "D:\path\to\KSP"
rem  Another Unity:  set UNITY=D:\path\to\Unity.exe   before running it
rem ==========================================================================
set "ROOT=%~dp0"
set "KSP=%~1"
set "PROJECT=%ROOT%UnityProject6"
set "BUNDLE=%ROOT%GameData\KSPRayTracer\Shaders\raytracer.ksp"
set "LOGFILE=%PROJECT%\build.log"

if not defined UNITY for %%D in (C D E F G) do for %%P in ("%%D:\Program Files\Unity\Hub\Editor" "%%D:\Unity\Hub\Editor" "%%D:\Unity" "%%D:\Unity\Editor" "%%D:\UnityHub\Editor") do (
  if not defined UNITY if exist "%%~P\6000.7.0b11\Editor\Unity.exe" set "UNITY=%%~P\6000.7.0b11\Editor\Unity.exe"
)
if not defined UNITY (
  echo Unity 6000.7.0b11 was not found in the usual folders.
  echo In Unity Hub: Installs, gear icon of 6000.7.0b11, "Show in Explorer". Drag Unity.exe here and press Enter.
  set /p "UNITY=Unity.exe: "
  if defined UNITY set "UNITY=!UNITY:"=!"
)
if not exist "%UNITY%" (
  echo "%UNITY%" does not exist.
  goto failed
)
echo Unity: "%UNITY%"
echo Compiling shaders. The first time takes several minutes. Do not close this window...
if not exist "%ROOT%GameData\KSPRayTracer\Shaders" mkdir "%ROOT%GameData\KSPRayTracer\Shaders"
if exist "%BUNDLE%" move /Y "%BUNDLE%" "%PROJECT%\raytracer.previous" >nul
start "" /wait "%UNITY%" -batchmode -quit -projectPath "%PROJECT%" -executeMethod BuildRayTracerBundle.Build -logFile "%LOGFILE%"
if not exist "%BUNDLE%" (
  if exist "%PROJECT%\raytracer.previous" move /Y "%PROJECT%\raytracer.previous" "%BUNDLE%" >nul
  echo.
  echo *** raytracer.ksp was not created. Relevant lines of the log: ***
  findstr /C:"[KSPRayTracer]" /C:"Shader error" /C:"error CS" /C:"another Unity instance" /C:"license" "%LOGFILE%"
  echo.
  echo If Unity has this project open, close it and try again. The full log is "%LOGFILE%"
  goto failed
)
if exist "%PROJECT%\raytracer.previous" del "%PROJECT%\raytracer.previous"
findstr /C:"RayTracerGIRT.compute has errors" "%LOGFILE%" >nul 2>nul && echo WARNING: the RT cores variant had errors. See "%LOGFILE%"
echo Shaders ready.

if not defined KSP goto done
set "DOTNET=C:\Program Files\dotnet\dotnet.exe"
if not exist "%DOTNET%" (
  echo "%DOTNET%" not found. Install the x64 .NET SDK 8.0 or newer.
  goto failed
)
if not exist "%KSP%\KSP_x64_Data\Managed\UnityEngine.ManagedKernelModule.dll" (
  echo "%KSP%" is not a KSP Retooled folder.
  goto failed
)
"%DOTNET%" build "%ROOT%Source\KSPRayTracer\KSPRayTracer.csproj" -c Release "-p:KSPDir=%KSP%"
if errorlevel 1 goto failed
rem This one uses TUFX. Without TUFX in that KSP, the one already built stays.
if exist "%KSP%\GameData\TUFX\Plugins\TUFX.dll" (
  "%DOTNET%" build "%ROOT%Source\KSPRayTracerTUFX\KSPRayTracerTUFX.csproj" -c Release "-p:KSPDir=%KSP%"
  if errorlevel 1 goto failed
)

:done
echo.
echo Done. Copy GameData\KSPRayTracer to your KSP's GameData folder.
pause
exit /b 0

:failed
echo.
echo The build failed.
pause
exit /b 1
