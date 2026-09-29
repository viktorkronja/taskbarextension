@echo off
rem Builds TaskbarExtensionShell.dll (the Explorer context-menu handler) with MSVC.
setlocal
set "HERE=%~dp0"
set "PATH=%ProgramFiles(x86)%\Microsoft Visual Studio\Installer;%PATH%"
for /f "usebackq delims=" %%i in (`vswhere.exe -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath`) do set "VS=%%i"
if not defined VS (
  echo error: MSVC C++ build tools not found. Install "Desktop development with C++" or the VS Build Tools.
  exit /b 1
)
call "%VS%\VC\Auxiliary\Build\vcvars64.bat" >nul || exit /b 1
if not exist "%HERE%obj" mkdir "%HERE%obj"
if not exist "%HERE%bin" mkdir "%HERE%bin"
pushd "%HERE%obj"
rc /nologo /fo ShellExt.res "%HERE%ShellExt.rc" || (popd & exit /b 1)
cl /nologo /O2 /MT /EHsc /W4 /permissive- /std:c++17 /DUNICODE /D_UNICODE /LD "%HERE%ShellExt.cpp" ShellExt.res ^
   /Fe"%HERE%bin\TaskbarExtensionShell.dll" /link /DEF:"%HERE%ShellExt.def" || (popd & exit /b 1)
popd
