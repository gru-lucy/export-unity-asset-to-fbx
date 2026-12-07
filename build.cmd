@echo off
rem Builds bin\UnityModelTool.exe: a .NET Framework 4.8 WPF app that runs on any Windows 10/11 without installing anything.
rem Building needs the .NET SDK (5 or newer) for its C# compiler; the finished exe does not.
setlocal
cd /d "%~dp0"
set "FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319"
set "CSCDLL="
for /d %%d in ("%ProgramFiles%\dotnet\sdk\*") do if exist "%%d\Roslyn\bincore\csc.dll" set "CSCDLL=%%d\Roslyn\bincore\csc.dll"
if not defined CSCDLL (
  echo No C# compiler found: install the .NET SDK.
  exit /b 1
)
if not exist bin mkdir bin
dotnet "%CSCDLL%" -nologo -target:winexe -platform:anycpu -optimize+ -langversion:9 -nostdlib+ -noconfig ^
  -out:bin\UnityModelTool.exe ^
  -r:"%FW%\mscorlib.dll" -r:"%FW%\System.dll" -r:"%FW%\System.Core.dll" -r:"%FW%\System.Drawing.dll" ^
  -r:"%FW%\System.Windows.Forms.dll" -r:"%FW%\System.Xaml.dll" -r:"%FW%\System.IO.Compression.dll" ^
  -r:"%FW%\WPF\WindowsBase.dll" -r:"%FW%\WPF\PresentationCore.dll" -r:"%FW%\WPF\PresentationFramework.dll" ^
  src\*.cs
if errorlevel 1 exit /b 1
echo Built bin\UnityModelTool.exe
