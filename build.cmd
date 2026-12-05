@echo off
setlocal
pushd "%~dp0"
dotnet restore FetchPkg.sln
if errorlevel 1 exit /b %errorlevel%
dotnet build FetchPkg.sln -c Release --no-restore
set ERR=%errorlevel%
popd
exit /b %ERR%
