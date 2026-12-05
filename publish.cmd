@echo off
rem Publish a self-contained, single-file Windows build. Default: win-x64.
rem   publish.cmd            -> win-x64
rem   publish.cmd win-arm64  -> the given runtime
setlocal
pushd "%~dp0"
set RID=%1
if "%RID%"=="" set RID=win-x64
dotnet publish src\FetchPkg.App\FetchPkg.App.csproj -c Release -r %RID% --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish\%RID%
if errorlevel 1 ( popd & exit /b %errorlevel% )
dotnet publish src\FetchPkg.Cli\FetchPkg.Cli.csproj -c Release -r %RID% --self-contained true ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true ^
  -p:EnableCompressionInSingleFile=true -p:DebugType=embedded -o publish\%RID%
set ERR=%errorlevel%
popd
exit /b %ERR%
